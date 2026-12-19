using System.Diagnostics;
using System.Runtime.CompilerServices;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.Domain.Effects;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace MotionStudio.Rendering;

/// <summary>
/// Direct3D 11 GPU composition renderer using Vortice.Windows.
/// Completely independent of Avalonia UI. Executes layer compositing (Image, Video, Solid,
/// Shape, Text) with 2D affine transforms, premultiplied alpha blending, Z-ordering, and
/// channel visualization on the GPU via HLSL SM 5.0 shaders, with a dedicated coalescing
/// background render thread so the UI thread is never blocked.
/// </summary>
public sealed class D3D11RenderEngine : IRenderEngine
{
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
    private static readonly ID3D11ShaderResourceView[] SingleNullSrv = [null!];
    private static readonly ID3D11ShaderResourceView[] DualNullSrvs = [null!, null!];

    private readonly object _gpuLock = new();
    private readonly object _queueLock = new();
    private readonly SemaphoreSlim _renderSignal = new(0, 1);
    private readonly CancellationTokenSource _workerCts = new();
    private readonly D3D11TextureCache _textureCache = new();
    private readonly D3D11OffscreenTarget _offscreenTarget = new();
    private readonly D3D11EffectPingPongPool _effectPool = new();
    private readonly D3D11SwapChainSurface _swapChainSurface = new();
    private readonly Task _renderWorkerTask;

    private D3D11DeviceResources? _deviceResources;
    private RenderSceneSnapshot? _pendingScene;
    private bool _initAttempted;
    private bool _isGpuAvailable;
    private string _adapterName = "Uninitialized";
    private string? _initError;
    private int _requestedWidth = 640;
    private int _requestedHeight = 360;
    private long _renderSequence;
    private double _lastRenderTimeMs;
    private bool _disposed;

    public string BackendName => _deviceResources is { IsHardwareAccelerated: false }
        ? "Direct3D 11 (WARP)"
        : "Direct3D 11 (Vortice)";

    public bool IsGpuAvailable
    {
        get { lock (_gpuLock) { return _isGpuAvailable && !_disposed; } }
    }

    public string AdapterName
    {
        get { lock (_gpuLock) { return _adapterName; } }
    }

    public string? InitializationError
    {
        get { lock (_gpuLock) { return _initError; } }
    }

    public event EventHandler<GpuRenderedFrame>? FrameRendered;

    public D3D11RenderEngine()
    {
        _renderWorkerTask = Task.Factory.StartNew(
            RunBackgroundRenderLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public bool EnsureInitialized()
    {
        lock (_gpuLock)
        {
            return EnsureInitializedLocked();
        }
    }

    public void Resize(int width, int height)
    {
        var w = Math.Clamp(width, 16, 4096);
        var h = Math.Clamp(height, 16, 4096);

        lock (_gpuLock)
        {
            _requestedWidth = w;
            _requestedHeight = h;

            if (_disposed || _deviceResources is null)
            {
                return;
            }

            _offscreenTarget.EnsureSize(_deviceResources.Device, w, h);
            if (_swapChainSurface.IsAttached)
            {
                _swapChainSurface.Resize(_deviceResources.Device, _deviceResources.Context, w, h);
            }
        }
    }

    public bool AttachSwapChain(nint hwnd, int width, int height)
    {
        lock (_gpuLock)
        {
            if (_disposed || !EnsureInitializedLocked() || _deviceResources is null)
            {
                return false;
            }

            return _swapChainSurface.TryAttach(
                _deviceResources.Device,
                _deviceResources.Factory,
                hwnd,
                width,
                height);
        }
    }

    public void DetachSwapChain()
    {
        lock (_gpuLock)
        {
            _swapChainSurface.Detach(_deviceResources?.Context);
        }
    }

    public void RequestRender(RenderSceneSnapshot scene)
    {
        if (_disposed)
        {
            return;
        }

        lock (_queueLock)
        {
            if (_disposed)
            {
                return;
            }

            _pendingScene = scene;
        }

        try
        {
            if (_renderSignal.CurrentCount == 0)
            {
                _renderSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already signaled
        }
        catch (ObjectDisposedException)
        {
            // Engine disposed concurrently
        }
    }

    public GpuRenderedFrame? RenderFrame(RenderSceneSnapshot scene)
    {
        GpuRenderedFrame? result;
        lock (_gpuLock)
        {
            result = RenderFrameLocked(scene, allowDeviceResetRetry: true, useReusableReadback: false);
        }

        if (result is not null && !_disposed)
        {
            FrameRendered?.Invoke(this, result);
        }

        return result;
    }

    public void EvictTexture(Guid keyId)
    {
        lock (_gpuLock)
        {
            _textureCache.Evict(keyId);
        }
    }

    public void ClearTextureCache()
    {
        lock (_gpuLock)
        {
            _textureCache.Clear();
        }
    }

    public GpuRenderDiagnostics GetDiagnostics()
    {
        lock (_gpuLock)
        {
            return new GpuRenderDiagnostics(
                IsInitialized: _deviceResources is not null && !_disposed,
                IsHardwareAccelerated: _deviceResources?.IsHardwareAccelerated ?? false,
                BackendName: BackendName,
                AdapterName: _adapterName,
                TargetWidth: _offscreenTarget.Width > 0 ? _offscreenTarget.Width : _requestedWidth,
                TargetHeight: _offscreenTarget.Height > 0 ? _offscreenTarget.Height : _requestedHeight,
                CachedTextureCount: _textureCache.Count,
                TotalFramesRendered: _renderSequence,
                LastRenderTimeMs: _lastRenderTimeMs,
                LastErrorMessage: _initError);
        }
    }

    private async Task RunBackgroundRenderLoopAsync()
    {
        var ct = _workerCts.Token;
        try
        {
            while (!ct.IsCancellationRequested && !_disposed)
            {
                await _renderSignal.WaitAsync(ct).ConfigureAwait(false);

                while (!ct.IsCancellationRequested && !_disposed)
                {
                    RenderSceneSnapshot? scene;
                    lock (_queueLock)
                    {
                        scene = _pendingScene;
                        _pendingScene = null;
                    }

                    if (scene is null)
                    {
                        break;
                    }

                    GpuRenderedFrame? rendered;
                    lock (_gpuLock)
                    {
                        rendered = RenderFrameLocked(scene, allowDeviceResetRetry: true, useReusableReadback: true);
                    }

                    if (rendered is not null && !_disposed && !ct.IsCancellationRequested)
                    {
                        FrameRendered?.Invoke(this, rendered);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on Dispose
        }
        catch (Exception ex)
        {
            lock (_gpuLock)
            {
                _initError = $"GPU background render worker faulted: {ex.Message}";
            }
        }
    }

    private bool EnsureInitializedLocked()
    {
        if (_disposed)
        {
            return false;
        }

        if (_deviceResources is not null)
        {
            return true;
        }

        if (_initAttempted && !_isGpuAvailable)
        {
            return false;
        }

        _initAttempted = true;
        if (D3D11DeviceResources.TryCreate(out var resources, out var error) && resources is not null)
        {
            _deviceResources = resources;
            _adapterName = resources.AdapterName;
            _isGpuAvailable = true;
            _initError = null;
            return true;
        }

        _isGpuAvailable = false;
        _adapterName = "Unavailable (Fallback)";
        _initError = error ?? "Direct3D 11 initialization failed.";
        return false;
    }

    private GpuRenderedFrame? RenderFrameLocked(
        RenderSceneSnapshot scene,
        bool allowDeviceResetRetry,
        bool useReusableReadback)
    {
        if (_disposed || !EnsureInitializedLocked() || _deviceResources is null)
        {
            return null;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var targetW = Math.Clamp(scene.TargetWidth > 0 ? scene.TargetWidth : _requestedWidth, 16, 4096);
            var targetH = Math.Clamp(scene.TargetHeight > 0 ? scene.TargetHeight : _requestedHeight, 16, 4096);
            _requestedWidth = targetW;
            _requestedHeight = targetH;

            if (!_offscreenTarget.EnsureSize(_deviceResources.Device, targetW, targetH) ||
                _offscreenTarget.RenderTargetView is null)
            {
                return null;
            }

            // 1. Render full composition scene on GPU into the offscreen D3D11 RenderTargetView
            ExecuteRenderPassLocked(_deviceResources, _offscreenTarget.RenderTargetView, scene, targetW, targetH);

            // 2. If a native Win32 HWND swap chain is attached, render and present directly to it as well
            if (_swapChainSurface.IsAttached)
            {
                if (_swapChainSurface.Resize(_deviceResources.Device, _deviceResources.Context, targetW, targetH) &&
                    _swapChainSurface.RenderTargetView is not null)
                {
                    ExecuteRenderPassLocked(_deviceResources, _swapChainSurface.RenderTargetView, scene, targetW, targetH);
                    _swapChainSurface.Present();
                }
            }

            // 3. Copy composited GPU frame to CPU readback buffer for Avalonia presentation / verification
            var pixels = _offscreenTarget.CopyToReadbackBuffer(_deviceResources.Context, useReusableReadback);
            sw.Stop();

            if (pixels is null)
            {
                return null;
            }

            _renderSequence++;
            _lastRenderTimeMs = sw.Elapsed.TotalMilliseconds;

            return new GpuRenderedFrame(
                Width: targetW,
                Height: targetH,
                StrideBytes: targetW * 4,
                BgraPixels: pixels,
                RenderSequence: _renderSequence,
                RenderTimeMs: _lastRenderTimeMs);
        }
        catch (SharpGen.Runtime.SharpGenException ex) when (
            allowDeviceResetRetry &&
            (ex.HResult == DxgiErrorDeviceRemoved || ex.HResult == DxgiErrorDeviceReset))
        {
            ResetDeviceAfterLostLocked(ex.Message);
            return RenderFrameLocked(scene, allowDeviceResetRetry: false, useReusableReadback: useReusableReadback);
        }
        catch (Exception ex)
        {
            _initError = $"GPU render pass error: {ex.Message}";
            return null;
        }
    }

    private void ExecuteRenderPassLocked(
        D3D11DeviceResources gpu,
        ID3D11RenderTargetView rtv,
        RenderSceneSnapshot scene,
        int targetW,
        int targetH)
    {
        var ctx = gpu.Context;

        ctx.OMSetRenderTargets(rtv);
        ctx.RSSetViewport(new Viewport(0, 0, targetW, targetH, 0.0f, 1.0f));
        ctx.RSSetState(gpu.NoCullRasterizerState);

        ctx.IASetInputLayout(gpu.QuadInputLayout);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.IASetVertexBuffer(0, gpu.QuadVertexBuffer, (uint)Unsafe.SizeOf<D3D11Shaders.QuadVertex>(), 0);
        ctx.IASetIndexBuffer(gpu.QuadIndexBuffer, Format.R16_UInt, 0);

        if (scene.TransparentBackground)
        {
            // Transparent alpha background for PNG Sequence RGBA exports
            ctx.ClearRenderTargetView(rtv, new Color4(0.0f, 0.0f, 0.0f, 0.0f));
        }
        else
        {
            ctx.ClearRenderTargetView(rtv, new Color4(0.086f, 0.094f, 0.114f, 1.0f));

            // Pass 1: GPU Background (transparency checkerboard or neutral studio matte)
            var bgConstants = new D3D11Shaders.BackgroundConstants
            {
                TargetWidth = targetW,
                TargetHeight = targetH,
                ShowCheckerboard = scene.ShowCheckerboard ? 1.0f : 0.0f,
                CheckerSizePx = 10.0f,
                ColorA_R = 0.145f,
                ColorA_G = 0.161f,
                ColorA_B = 0.184f,
                ColorA_A = 1.0f,
                ColorB_R = 0.094f,
                ColorB_G = 0.106f,
                ColorB_B = 0.122f,
                ColorB_A = 1.0f
            };
            WriteConstantBuffer(ctx, gpu.BackgroundConstantBuffer, bgConstants);

            ctx.OMSetBlendState(gpu.OpaqueBlendState);
            ctx.VSSetShader(gpu.BackgroundVertexShader);
            ctx.PSSetShader(gpu.BackgroundPixelShader);
            ctx.VSSetConstantBuffer(0, gpu.BackgroundConstantBuffer);
            ctx.PSSetConstantBuffer(0, gpu.BackgroundConstantBuffer);
            ctx.DrawIndexed(6, 0, 0);
        }

        // Pass 2: Composite all visible layers bottom-to-top with premultiplied alpha blending
        ctx.OMSetBlendState(gpu.PremultipliedAlphaBlendState);
        ctx.VSSetShader(gpu.LayerVertexShader);
        ctx.PSSetShader(gpu.LayerPixelShader);
        ctx.PSSetSampler(0, gpu.LinearClampSampler);

        var compW = Math.Max(1.0f, scene.CompositionWidth);
        var compH = Math.Max(1.0f, scene.CompositionHeight);

        foreach (var layer in scene.Layers)
        {
            if (layer.OpacityNormalized <= 0.0001 || layer.LayerType == LayerType.Audio)
            {
                continue;
            }

            // Adjustment / Effect Layer: runs its HLSL effect chain across the composited result of all layers below it
            if (layer.LayerType == LayerType.Effect)
            {
                if (layer.Effects is { Count: > 0 } &&
                    _effectPool.EnsureSize(gpu.Device, targetW, targetH) &&
                    _effectPool.Ping is not null &&
                    _effectPool.Pong is not null &&
                    _effectPool.Aux is not null)
                {
                    ExecuteAdjustmentLayerEffectChainLocked(
                        gpu,
                        rtv,
                        layer,
                        scene.Channel,
                        scene.FrameNumber,
                        compW,
                        targetW,
                        targetH);
                }
                continue;
            }

            ID3D11ShaderResourceView? srv = null;
            float layerMode = 0.0f; // 0 = Solid/Shape, 1 = Textured, 2 = Missing media
            var renderQuadWidth = (float)Math.Max(1.0, layer.BaseWidth);
            var renderQuadHeight = (float)Math.Max(1.0, layer.BaseHeight);

            if (layer.IsMissingMedia)
            {
                layerMode = 2.0f;
            }
            else if (layer.LayerType == LayerType.Text)
            {
                // Auto-measure exact full glyph + style bounds and symmetrically expand by outer Glow/Shadow
                // padding so text is NEVER clipped and glyphs stay at 1:1 font size.
                var layout = D3D11TextRasterizer.MeasureTextLayout(layer.TextContent ?? string.Empty, layer.TextStyle);
                var texW = layout.TextureWidth;
                var texH = layout.TextureHeight;
                srv = _textureCache.GetOrUpdateTextTexture(
                    gpu.Device,
                    ctx,
                    layer.LayerId,
                    layer.TextContent ?? string.Empty,
                    texW,
                    texH,
                    layer.FillColor,
                    layer.TextStyle);
                layerMode = srv is not null ? 1.0f : 0.0f;
                renderQuadWidth = texW;
                renderQuadHeight = texH;
            }
            else if (layer.LayerType is LayerType.Image or LayerType.Video)
            {
                if (layer.PixelFrame is not null)
                {
                    var key = layer.TextureKeyId ?? layer.LayerId;
                    srv = _textureCache.GetOrUploadPixelFrame(gpu.Device, ctx, key, layer.PixelFrame);
                    layerMode = srv is not null ? 1.0f : 0.0f;
                }
                else
                {
                    // Decoded frame not yet ready: render tinted solid card placeholder until first frame arrives
                    layerMode = 0.0f;
                }
            }
            else
            {
                // Solid or Shape layer
                layerMode = 0.0f;
            }

            var hasEffects = layer.Effects is { Count: > 0 } &&
                             _effectPool.EnsureSize(gpu.Device, targetW, targetH) &&
                             _effectPool.Ping is not null &&
                             _effectPool.Pong is not null &&
                             _effectPool.Aux is not null;

            var constants = new D3D11Shaders.LayerConstants
            {
                CompWidth = compW,
                CompHeight = compH,
                PositionX = (float)layer.PositionX,
                PositionY = (float)layer.PositionY,
                LayerWidth = renderQuadWidth,
                LayerHeight = renderQuadHeight,
                ScaleX = (float)(layer.ScaleX / 100.0),
                ScaleY = (float)(layer.ScaleY / 100.0),
                RotationRadians = (float)(layer.RotationDegrees * (Math.PI / 180.0)),
                AnchorOffsetX = (float)layer.AnchorPointX,
                AnchorOffsetY = (float)layer.AnchorPointY,
                // If running through the GPU effect chain, render isolated layer at full opacity into Ping,
                // then apply layer Opacity & ChannelMode during final presentation onto main RTV.
                Opacity = hasEffects ? 1.0f : (float)Math.Clamp(layer.OpacityNormalized, 0.0, 1.0),
                FillR = layer.FillColor.R,
                FillG = layer.FillColor.G,
                FillB = layer.FillColor.B,
                FillA = layer.FillColor.A,
                LayerMode = layerMode,
                CornerRadiusPx = (float)Math.Max(0.0, layer.CornerRadiusPx),
                ChannelMode = hasEffects ? 0.0f : (float)(int)scene.Channel,
                Reserved = 0.0f,
                CropLeft = (float)Math.Clamp(layer.CropLeft, 0.0, 0.99),
                CropTop = (float)Math.Clamp(layer.CropTop, 0.0, 0.99),
                CropRight = (float)Math.Clamp(layer.CropRight, 0.01, 1.0),
                CropBottom = (float)Math.Clamp(layer.CropBottom, 0.01, 1.0)
            };

            if (!hasEffects)
            {
                ctx.OMSetRenderTargets(rtv);
                ctx.OMSetBlendState(gpu.PremultipliedAlphaBlendState);
                ctx.VSSetShader(gpu.LayerVertexShader);
                ctx.PSSetShader(gpu.LayerPixelShader);
                ctx.PSSetSampler(0, gpu.LinearClampSampler);

                WriteConstantBuffer(ctx, gpu.LayerConstantBuffer, constants);
                ctx.VSSetConstantBuffer(0, gpu.LayerConstantBuffer);
                ctx.PSSetConstantBuffer(0, gpu.LayerConstantBuffer);
                if (srv is not null)
                {
                    ctx.PSSetShaderResource(0, srv);
                }
                else
                {
                    ctx.PSSetShaderResources(0, SingleNullSrv);
                }
                ctx.DrawIndexed(6, 0, 0);
            }
            else
            {
                ExecuteLayerWithEffectChainLocked(
                    gpu,
                    rtv,
                    layer,
                    in constants,
                    srv,
                    scene.Channel,
                    scene.FrameNumber,
                    compW,
                    targetW,
                    targetH);
            }
        }

        // Unbind SRVs and RTV cleanly after pass
        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>());
    }

    private void ExecuteLayerWithEffectChainLocked(
        D3D11DeviceResources gpu,
        ID3D11RenderTargetView mainRtv,
        RenderLayerCommand layer,
        in D3D11Shaders.LayerConstants layerConstants,
        ID3D11ShaderResourceView? layerSrv,
        RenderColorChannel channel,
        long frameNumber,
        float compWidth,
        int targetW,
        int targetH)
    {
        var ctx = gpu.Context;
        var current = _effectPool.Ping!;
        var scratch = _effectPool.Pong!;
        var aux = _effectPool.Aux!;

        // 1. Render isolated transformed layer into 'current' cleared to transparent (0,0,0,0)
        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.OMSetRenderTargets(current.Rtv);
        ctx.ClearRenderTargetView(current.Rtv, new Color4(0f, 0f, 0f, 0f));
        ctx.OMSetBlendState(gpu.PremultipliedAlphaBlendState);
        ctx.VSSetShader(gpu.LayerVertexShader);
        ctx.PSSetShader(gpu.LayerPixelShader);
        ctx.PSSetSampler(0, gpu.LinearClampSampler);

        WriteConstantBuffer(ctx, gpu.LayerConstantBuffer, layerConstants);
        ctx.VSSetConstantBuffer(0, gpu.LayerConstantBuffer);
        ctx.PSSetConstantBuffer(0, gpu.LayerConstantBuffer);
        if (layerSrv is not null)
        {
            ctx.PSSetShaderResource(0, layerSrv);
        }
        else
        {
            ctx.PSSetShaderResources(0, SingleNullSrv);
        }
        ctx.DrawIndexed(6, 0, 0);

        // 2. Execute each GPU effect in order using fullscreen quad passes
        var texelW = 1.0f / Math.Max(1, targetW);
        var texelH = 1.0f / Math.Max(1, targetH);
        current = RunEffectChainPassesLocked(
            gpu,
            layer.Effects!,
            current,
            scratch,
            aux,
            frameNumber,
            compWidth,
            targetW,
            targetH);

        // 3. Present final processed layer ('current') onto main composition RTV with premultiplied alpha blending
        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.OMSetRenderTargets(mainRtv);
        ctx.OMSetBlendState(gpu.PremultipliedAlphaBlendState);
        ctx.VSSetShader(gpu.BackgroundVertexShader);
        ctx.PSSetShader(gpu.FinalEffectPresentPixelShader);
        ctx.PSSetSampler(0, gpu.LinearClampSampler);

        var presentConstants = new D3D11EffectShaders.EffectConstants
        {
            TexelWidth = texelW,
            TexelHeight = texelH,
            Opacity = (float)Math.Clamp(layer.OpacityNormalized, 0.0, 1.0),
            ChannelMode = (float)(int)channel
        };
        WriteConstantBuffer(ctx, gpu.EffectConstantBuffer, presentConstants);
        ctx.PSSetConstantBuffer(0, gpu.EffectConstantBuffer);
        ctx.PSSetShaderResource(0, current.Srv);
        ctx.DrawIndexed(6, 0, 0);

        // Restore default layer pipeline state for subsequent layers
        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.VSSetShader(gpu.LayerVertexShader);
        ctx.PSSetShader(gpu.LayerPixelShader);
    }

    private void ExecuteAdjustmentLayerEffectChainLocked(
        D3D11DeviceResources gpu,
        ID3D11RenderTargetView mainRtv,
        RenderLayerCommand layer,
        RenderColorChannel channel,
        long frameNumber,
        float compWidth,
        int targetW,
        int targetH)
    {
        var ctx = gpu.Context;
        var current = _effectPool.Ping!;
        var scratch = _effectPool.Pong!;
        var aux = _effectPool.Aux!;

        // 1. Copy the composited scene rendered below this Effect Layer into 'current'
        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>());
        using (var mainResource = mainRtv.Resource)
        {
            ctx.CopyResource(current.Texture, mainResource);
        }

        // 2. Run the Effect Layer's HLSL effect chain across the composited buffer
        current = RunEffectChainPassesLocked(
            gpu,
            layer.Effects!,
            current,
            scratch,
            aux,
            frameNumber,
            compWidth,
            targetW,
            targetH);

        // 3. Present processed composited result back onto mainRtv
        var texelW = 1.0f / Math.Max(1, targetW);
        var texelH = 1.0f / Math.Max(1, targetH);
        var opacity = (float)Math.Clamp(layer.OpacityNormalized, 0.0, 1.0);

        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.OMSetRenderTargets(mainRtv);
        // Full opacity replaces underlying pixels cleanly (no ghosting on blur/shake/glitch);
        // partial opacity blends the effected result smoothly over the underlying composition.
        ctx.OMSetBlendState(opacity >= 0.999f ? gpu.OpaqueBlendState : gpu.PremultipliedAlphaBlendState);
        ctx.VSSetShader(gpu.BackgroundVertexShader);
        ctx.PSSetShader(gpu.FinalEffectPresentPixelShader);
        ctx.PSSetSampler(0, gpu.LinearClampSampler);

        var presentConstants = new D3D11EffectShaders.EffectConstants
        {
            TexelWidth = texelW,
            TexelHeight = texelH,
            Opacity = opacity,
            ChannelMode = (float)(int)channel
        };
        WriteConstantBuffer(ctx, gpu.EffectConstantBuffer, presentConstants);
        ctx.PSSetConstantBuffer(0, gpu.EffectConstantBuffer);
        ctx.PSSetShaderResource(0, current.Srv);
        ctx.DrawIndexed(6, 0, 0);

        // Restore default layer pipeline state for any layers rendered ABOVE this Effect Layer
        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.OMSetBlendState(gpu.PremultipliedAlphaBlendState);
        ctx.VSSetShader(gpu.LayerVertexShader);
        ctx.PSSetShader(gpu.LayerPixelShader);
    }

    private D3D11EffectPingPongPool.GpuEffectSurface RunEffectChainPassesLocked(
        D3D11DeviceResources gpu,
        IReadOnlyList<RenderEffectCommand> effects,
        D3D11EffectPingPongPool.GpuEffectSurface current,
        D3D11EffectPingPongPool.GpuEffectSurface scratch,
        D3D11EffectPingPongPool.GpuEffectSurface aux,
        long frameNumber,
        float compWidth,
        int targetW,
        int targetH)
    {
        var ctx = gpu.Context;
        ctx.OMSetBlendState(gpu.OpaqueBlendState);
        ctx.VSSetShader(gpu.BackgroundVertexShader);
        ctx.PSSetSampler(0, gpu.LinearClampSampler);

        var texelW = 1.0f / Math.Max(1, targetW);
        var texelH = 1.0f / Math.Max(1, targetH);
        var pixelScale = targetW / Math.Max(1.0f, compWidth);

        foreach (var fx in effects)
        {
            if (fx is null || string.IsNullOrWhiteSpace(fx.EffectTypeId))
            {
                continue;
            }

            var passAnchor = current;
            try
            {
                switch (fx.EffectTypeId.Trim().ToLowerInvariant())
                {
                    case BuiltInEffectTypes.GaussianBlur:
                {
                    var radius = (float)Math.Max(0.0, fx.GetNumber("radius", 16.0)) * pixelScale;
                    var horiz = (float)Math.Clamp(fx.GetNumber("horizontal", 100.0) / 100.0, 0.0, 1.0);
                    var vert = (float)Math.Clamp(fx.GetNumber("vertical", 100.0) / 100.0, 0.0, 1.0);
                    var quality = (float)Math.Clamp(Math.Round(fx.GetNumber("quality", 1.0)), 0.0, 2.0);

                    if (radius > 0.05f && horiz > 0.001f)
                    {
                        RunFullscreenEffectPass(
                            ctx, gpu, gpu.SeparableBlurPixelShader, scratch.Rtv, current.Srv, null,
                            new D3D11EffectShaders.EffectConstants
                            {
                                TexelWidth = texelW,
                                TexelHeight = texelH,
                                DirectionX = 1.0f,
                                DirectionY = 0.0f,
                                Param0X = radius * horiz,
                                Quality = quality
                            });
                        (current, scratch) = (scratch, current);
                    }

                    if (radius > 0.05f && vert > 0.001f)
                    {
                        RunFullscreenEffectPass(
                            ctx, gpu, gpu.SeparableBlurPixelShader, scratch.Rtv, current.Srv, null,
                            new D3D11EffectShaders.EffectConstants
                            {
                                TexelWidth = texelW,
                                TexelHeight = texelH,
                                DirectionX = 0.0f,
                                DirectionY = 1.0f,
                                Param0X = radius * vert,
                                Quality = quality
                            });
                        (current, scratch) = (scratch, current);
                    }
                    break;
                }

                case BuiltInEffectTypes.Glow:
                {
                    var intensity = (float)Math.Max(0.0, fx.GetNumber("intensity", 120.0) / 100.0);
                    var threshold = (float)Math.Clamp(fx.GetNumber("threshold", 45.0) / 100.0, 0.0, 0.99);
                    var radius = (float)Math.Max(0.0, fx.GetNumber("radius", 28.0)) * pixelScale;
                    var blendMode = (float)Math.Clamp(Math.Round(fx.GetNumber("blend_mode", 0.0)), 0.0, 2.0);
                    var glowCol = fx.GetColor("color", new RenderColorRgba(0.4f, 0.7f, 1.0f, 1.0f));

                    if (intensity <= 0.001f)
                    {
                        break;
                    }

                    // Extract bright pixels -> aux
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.GlowExtractPixelShader, aux.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = threshold
                        });

                    // Blur bright pass horizontally (aux -> scratch) and vertically (scratch -> aux)
                    if (radius > 0.25f)
                    {
                        RunFullscreenEffectPass(
                            ctx, gpu, gpu.SeparableBlurPixelShader, scratch.Rtv, aux.Srv, null,
                            new D3D11EffectShaders.EffectConstants
                            {
                                TexelWidth = texelW,
                                TexelHeight = texelH,
                                DirectionX = 1.0f,
                                DirectionY = 0.0f,
                                Param0X = radius,
                                Quality = 1.0f
                            });
                        RunFullscreenEffectPass(
                            ctx, gpu, gpu.SeparableBlurPixelShader, aux.Rtv, scratch.Srv, null,
                            new D3D11EffectShaders.EffectConstants
                            {
                                TexelWidth = texelW,
                                TexelHeight = texelH,
                                DirectionX = 0.0f,
                                DirectionY = 1.0f,
                                Param0X = radius,
                                Quality = 1.0f
                            });
                    }

                    // Composite original (current) + blurred bloom (aux) -> scratch
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.GlowCompositePixelShader, scratch.Rtv, current.Srv, aux.Srv,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = intensity,
                            ColorR = glowCol.R,
                            ColorG = glowCol.G,
                            ColorB = glowCol.B,
                            ColorA = 1.0f,
                            SubMode = blendMode
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.DropShadow:
                {
                    var opacity = (float)Math.Clamp(fx.GetNumber("opacity", 75.0) / 100.0, 0.0, 1.0);
                    var angleDeg = fx.GetNumber("angle", 135.0);
                    var distancePx = (float)Math.Max(0.0, fx.GetNumber("distance", 18.0)) * pixelScale;
                    var softnessPx = (float)Math.Max(0.0, fx.GetNumber("softness", 16.0)) * pixelScale;
                    var shadowCol = fx.GetColor("color", new RenderColorRgba(0f, 0f, 0f, 1f));

                    if (opacity <= 0.001f)
                    {
                        break;
                    }

                    var angleRad = angleDeg * (Math.PI / 180.0);
                    var offsetUvX = (float)(Math.Sin(angleRad) * distancePx * texelW);
                    var offsetUvY = (float)(-Math.Cos(angleRad) * distancePx * texelH);

                    // Extract offset shadow silhouette -> aux
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.DropShadowExtractPixelShader, aux.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            DirectionX = offsetUvX,
                            DirectionY = offsetUvY,
                            ColorR = shadowCol.R,
                            ColorG = shadowCol.G,
                            ColorB = shadowCol.B,
                            ColorA = opacity
                        });

                    // Soften shadow (aux -> scratch -> aux)
                    if (softnessPx > 0.25f)
                    {
                        RunFullscreenEffectPass(
                            ctx, gpu, gpu.SeparableBlurPixelShader, scratch.Rtv, aux.Srv, null,
                            new D3D11EffectShaders.EffectConstants
                            {
                                TexelWidth = texelW,
                                TexelHeight = texelH,
                                DirectionX = 1.0f,
                                DirectionY = 0.0f,
                                Param0X = softnessPx,
                                Quality = 1.0f
                            });
                        RunFullscreenEffectPass(
                            ctx, gpu, gpu.SeparableBlurPixelShader, aux.Rtv, scratch.Srv, null,
                            new D3D11EffectShaders.EffectConstants
                            {
                                TexelWidth = texelW,
                                TexelHeight = texelH,
                                DirectionX = 0.0f,
                                DirectionY = 1.0f,
                                Param0X = softnessPx,
                                Quality = 1.0f
                            });
                    }

                    // Composite foreground (current) OVER shadow (aux) -> scratch
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.DropShadowCompositePixelShader, scratch.Rtv, current.Srv, aux.Srv,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.ColorCorrection:
                {
                    var brightness = (float)Math.Clamp(fx.GetNumber("brightness", 0.0) / 100.0, -1.0, 1.0);
                    var contrast = (float)Math.Clamp(fx.GetNumber("contrast", 0.0) / 100.0, -1.0, 1.0);
                    var saturation = (float)Math.Clamp(fx.GetNumber("saturation", 0.0) / 100.0, -1.0, 1.0);
                    var hueRad = (float)(fx.GetNumber("hue", 0.0) * (Math.PI / 180.0));
                    var gamma = (float)Math.Clamp(fx.GetNumber("gamma", 1.0), 0.1, 4.0);
                    var temperature = (float)Math.Clamp(fx.GetNumber("temperature", 0.0) / 100.0, -1.0, 1.0);
                    var tint = (float)Math.Clamp(fx.GetNumber("tint", 0.0) / 100.0, -1.0, 1.0);

                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.ColorCorrectionPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = brightness,
                            Param0Y = contrast,
                            Param0Z = saturation,
                            Param0W = hueRad,
                            Param1X = gamma,
                            Param1Y = temperature,
                            Param1Z = tint
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.Grayscale:
                {
                    var amount = (float)Math.Clamp(fx.GetNumber("amount", 100.0) / 100.0, 0.0, 1.0);
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.BasicEffectPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = amount,
                            SubMode = 0.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.Invert:
                {
                    var amount = (float)Math.Clamp(fx.GetNumber("amount", 100.0) / 100.0, 0.0, 1.0);
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.BasicEffectPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = amount,
                            SubMode = 1.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.Vignette:
                {
                    var amount = (float)Math.Clamp(fx.GetNumber("amount", 55.0) / 100.0, 0.0, 1.0);
                    var midpoint = (float)Math.Clamp(fx.GetNumber("midpoint", 50.0) / 100.0, 0.0, 1.0);
                    var feather = (float)Math.Clamp(fx.GetNumber("feather", 45.0) / 100.0, 0.01, 1.0);
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.BasicEffectPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = amount,
                            Param0Y = midpoint,
                            Param0Z = feather,
                            SubMode = 2.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.Sharpen:
                {
                    var amount = (float)Math.Max(0.0, fx.GetNumber("amount", 80.0) / 100.0);
                    var radius = (float)Math.Max(0.5, fx.GetNumber("radius", 1.5)) * Math.Max(0.5f, pixelScale);
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.BasicEffectPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = amount,
                            Param0Y = radius,
                            SubMode = 3.0f
                        });
                        (current, scratch) = (scratch, current);
                        break;
                    }

                case BuiltInEffectTypes.ChromaticAberration:
                {
                    var intensity = (float)Math.Max(0.0, fx.GetNumber("intensity", 12.0)) * pixelScale;
                    var angleRad = fx.GetNumber("angle", 0.0) * (Math.PI / 180.0);
                    var redOffset = (float)Math.Clamp(fx.GetNumber("red_offset", 100.0) / 100.0, -2.0, 2.0);
                    var blueOffset = (float)Math.Clamp(fx.GetNumber("blue_offset", -100.0) / 100.0, -2.0, 2.0);
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.StylizeDistortPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            DirectionX = (float)Math.Cos(angleRad),
                            DirectionY = (float)Math.Sin(angleRad),
                            Param0X = intensity,
                            Param0Y = redOffset,
                            Param0Z = blueOffset,
                            SubMode = 0.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.Glitch:
                {
                    var intensity = (float)Math.Clamp(fx.GetNumber("intensity", 45.0) / 100.0, 0.0, 1.0);
                    var blockSize = (float)Math.Max(4.0, fx.GetNumber("block_size", 24.0)) * Math.Max(0.25f, pixelScale);
                    var rgbShift = (float)Math.Max(0.0, fx.GetNumber("rgb_shift", 14.0)) * pixelScale;
                    var scanlines = (float)Math.Clamp(fx.GetNumber("scanline_strength", 30.0) / 100.0, 0.0, 1.0);
                    var speed = (float)Math.Max(0.0, fx.GetNumber("speed", 12.0));
                    var timeSeed = ((frameNumber + 1L) / 30.0f) * Math.Max(0.25f, speed * 0.25f) + speed * 0.13f;
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.StylizeDistortPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = intensity,
                            Param0Y = blockSize,
                            Param0Z = rgbShift,
                            Param0W = scanlines,
                            Param1X = timeSeed,
                            SubMode = 1.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.Pixelate:
                {
                    var blockSize = (float)Math.Max(1.0, fx.GetNumber("block_size", 12.0)) * Math.Max(0.25f, pixelScale);
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.StylizeDistortPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = blockSize,
                            SubMode = 2.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.CameraShake:
                {
                    var ampX = (float)Math.Max(0.0, fx.GetNumber("amplitude_x", 20.0)) * pixelScale;
                    var ampY = (float)Math.Max(0.0, fx.GetNumber("amplitude_y", 14.0)) * pixelScale;
                    var freq = (float)Math.Max(0.0, fx.GetNumber("frequency", 15.0));
                    var rotRad = (float)(Math.Clamp(fx.GetNumber("rotation_shake", 2.5), 0.0, 45.0) * (Math.PI / 180.0));
                    var timeSec = (frameNumber + 1L) / 30.0f;
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.StylizeDistortPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = ampX,
                            Param0Y = ampY,
                            Param0Z = freq,
                            Param0W = rotRad,
                            Param1X = timeSec,
                            SubMode = 3.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.DirectionalBlur:
                {
                    var angleRad = fx.GetNumber("angle", 0.0) * (Math.PI / 180.0);
                    var strength = (float)Math.Max(0.0, fx.GetNumber("strength", 24.0)) * pixelScale;
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.MotionRetroPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            DirectionX = (float)Math.Cos(angleRad),
                            DirectionY = (float)Math.Sin(angleRad),
                            Param0X = strength,
                            SubMode = 0.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.RadialBlur:
                {
                    var strength = (float)Math.Clamp(fx.GetNumber("strength", 25.0) / 100.0, 0.0, 1.0);
                    var centerX = (float)Math.Clamp(fx.GetNumber("center_x", 50.0) / 100.0, 0.0, 1.0);
                    var centerY = (float)Math.Clamp(fx.GetNumber("center_y", 50.0) / 100.0, 0.0, 1.0);
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.MotionRetroPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = strength,
                            Param0Y = centerX,
                            Param0Z = centerY,
                            SubMode = 1.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.VhsRetro:
                {
                    var scanlines = (float)Math.Clamp(fx.GetNumber("scanlines", 45.0) / 100.0, 0.0, 1.0);
                    var noise = (float)Math.Clamp(fx.GetNumber("noise", 25.0) / 100.0, 0.0, 1.0);
                    var colorBleed = (float)Math.Clamp(fx.GetNumber("color_bleed", 40.0) / 100.0, 0.0, 1.0);
                    var jitter = (float)Math.Clamp(fx.GetNumber("tracking_jitter", 20.0) / 100.0, 0.0, 1.0);
                    var timeSeed = (frameNumber + 1L) / 30.0f;
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.MotionRetroPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = scanlines,
                            Param0Y = noise,
                            Param0Z = colorBleed,
                            Param0W = jitter,
                            Param1X = timeSeed,
                            SubMode = 2.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }

                case BuiltInEffectTypes.FilmGrain:
                {
                    var amount = (float)Math.Clamp(fx.GetNumber("amount", 28.0) / 100.0, 0.0, 1.0);
                    var size = (float)Math.Clamp(fx.GetNumber("size", 1.5), 0.5, 8.0);
                    var animated = fx.GetNumber("animated", 1.0) >= 0.5;
                    var frameSeed = animated ? (float)((frameNumber % 10000L) + 1L) : 1.0f;
                    RunFullscreenEffectPass(
                        ctx, gpu, gpu.MotionRetroPixelShader, scratch.Rtv, current.Srv, null,
                        new D3D11EffectShaders.EffectConstants
                        {
                            TexelWidth = texelW,
                            TexelHeight = texelH,
                            Param0X = amount,
                            Param0Y = size,
                            Param0Z = animated ? 1.0f : 0.0f,
                            Param1X = frameSeed,
                            SubMode = 3.0f
                        });
                    (current, scratch) = (scratch, current);
                    break;
                }
                }
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (
                ex.HResult == DxgiErrorDeviceRemoved || ex.HResult == DxgiErrorDeviceReset)
            {
                throw;
            }
            catch
            {
                // Fault-tolerant fallback: unbind SRVs and preserve the valid pre-pass surface for this layer
                ctx.PSSetShaderResources(0, DualNullSrvs);
                current = passAnchor;
                scratch = ReferenceEquals(current, _effectPool.Ping) ? _effectPool.Pong! : _effectPool.Ping!;
            }
        }

        return current;
    }

    private static void RunFullscreenEffectPass(
        ID3D11DeviceContext ctx,
        D3D11DeviceResources gpu,
        ID3D11PixelShader pixelShader,
        ID3D11RenderTargetView targetRtv,
        ID3D11ShaderResourceView inputSrv0,
        ID3D11ShaderResourceView? inputSrv1,
        in D3D11EffectShaders.EffectConstants constants)
    {
        // Always unbind SRVs before binding RTV to avoid D3D11 read/write resource hazards
        ctx.PSSetShaderResources(0, DualNullSrvs);
        ctx.OMSetRenderTargets(targetRtv);
        ctx.PSSetShader(pixelShader);
        WriteConstantBuffer(ctx, gpu.EffectConstantBuffer, constants);
        ctx.PSSetConstantBuffer(0, gpu.EffectConstantBuffer);
        ctx.PSSetShaderResource(0, inputSrv0);
        if (inputSrv1 is not null)
        {
            ctx.PSSetShaderResource(1, inputSrv1);
        }
        ctx.DrawIndexed(6, 0, 0);
    }

    private static unsafe void WriteConstantBuffer<T>(ID3D11DeviceContext context, ID3D11Buffer buffer, in T value)
        where T : unmanaged
    {
        var mapped = context.Map(buffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            Unsafe.Write((void*)mapped.DataPointer, value);
        }
        finally
        {
            context.Unmap(buffer, 0);
        }
    }

    private void ResetDeviceAfterLostLocked(string reason)
    {
        var attachedHwnd = _swapChainSurface.WindowHandle;
        var swapW = _swapChainSurface.Width;
        var swapH = _swapChainSurface.Height;

        _swapChainSurface.Detach(_deviceResources?.Context);
        _effectPool.Dispose();
        _offscreenTarget.Dispose();
        _textureCache.Clear();
        _deviceResources?.Dispose();
        _deviceResources = null;
        _initAttempted = false;
        _isGpuAvailable = false;
        _initError = $"Direct3D device reset: {reason}";

        if (EnsureInitializedLocked() && _deviceResources is not null && attachedHwnd != IntPtr.Zero)
        {
            _swapChainSurface.TryAttach(_deviceResources.Device, _deviceResources.Factory, attachedHwnd, swapW, swapH);
        }
    }

    public void Dispose()
    {
        lock (_queueLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _pendingScene = null;
        }

        try
        {
            _workerCts.Cancel();
        }
        catch { }

        try
        {
            _renderWorkerTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch { }

        lock (_gpuLock)
        {
            _swapChainSurface.Detach(_deviceResources?.Context);
            _swapChainSurface.Dispose();
            _effectPool.Dispose();
            _offscreenTarget.Dispose();
            _textureCache.Dispose();
            if (_deviceResources is not null)
            {
                try
                {
                    _deviceResources.Context.ClearState();
                    _deviceResources.Context.Flush();
                }
                catch { }

                _deviceResources.Dispose();
                _deviceResources = null;
            }
            _isGpuAvailable = false;
        }

        _renderSignal.Dispose();
        _workerCts.Dispose();
    }
}
