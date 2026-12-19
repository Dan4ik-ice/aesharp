using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MotionStudio.Rendering;

/// <summary>
/// Manages an offscreen Direct3D 11 BGRA8888 render target texture, RTV, staging readback texture,
/// and double-buffered CPU readback byte arrays. Reallocates ONLY when target dimensions change.
/// </summary>
internal sealed unsafe class D3D11OffscreenTarget : IDisposable
{
    private const int ReadbackRingCount = 3;

    private ID3D11Texture2D? _renderTargetTexture;
    private ID3D11RenderTargetView? _renderTargetView;
    private ID3D11Texture2D? _stagingTexture;
    private readonly byte[]?[] _reusableReadbackRing = new byte[ReadbackRingCount][];
    private int _readbackRingIndex;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public ID3D11RenderTargetView? RenderTargetView => _renderTargetView;
    public ID3D11Texture2D? RenderTargetTexture => _renderTargetTexture;

    public bool EnsureSize(ID3D11Device device, int width, int height)
    {
        var w = Math.Clamp(width, 16, 4096);
        var h = Math.Clamp(height, 16, 4096);

        if (_renderTargetView is not null && Width == w && Height == h)
        {
            return true;
        }

        ReleaseGpuResources();

        try
        {
            var rtDesc = new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };
            _renderTargetTexture = device.CreateTexture2D(rtDesc);
            _renderTargetView = device.CreateRenderTargetView(_renderTargetTexture);

            var stagingDesc = new Texture2DDescription
            {
                Width = (uint)w,
                Height = (uint)h,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
                MiscFlags = ResourceOptionFlags.None
            };
            _stagingTexture = device.CreateTexture2D(stagingDesc);

            Width = w;
            Height = h;
            return true;
        }
        catch
        {
            ReleaseGpuResources();
            return false;
        }
    }

    public byte[]? CopyToReadbackBuffer(ID3D11DeviceContext context, bool useReusableRing = false)
    {
        if (_renderTargetTexture is null || _stagingTexture is null || Width <= 0 || Height <= 0)
        {
            return null;
        }

        context.CopyResource(_stagingTexture, _renderTargetTexture);
        var mapped = context.Map(_stagingTexture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var requiredBytes = Width * Height * 4;
            byte[] target;
            if (useReusableRing)
            {
                var slot = _readbackRingIndex;
                _readbackRingIndex = (_readbackRingIndex + 1) % ReadbackRingCount;
                var cached = _reusableReadbackRing[slot];
                if (cached is null || cached.Length != requiredBytes)
                {
                    cached = new byte[requiredBytes];
                    _reusableReadbackRing[slot] = cached;
                }
                target = cached;
            }
            else
            {
                target = new byte[requiredBytes];
            }

            var dstRowBytes = Width * 4;
            var srcRowPitch = (int)mapped.RowPitch;

            fixed (byte* dstBase = target)
            {
                byte* srcBase = (byte*)mapped.DataPointer;
                if (srcRowPitch == dstRowBytes)
                {
                    Buffer.MemoryCopy(srcBase, dstBase, target.Length, (long)dstRowBytes * Height);
                }
                else
                {
                    for (int y = 0; y < Height; y++)
                    {
                        Buffer.MemoryCopy(
                            srcBase + ((long)y * srcRowPitch),
                            dstBase + ((long)y * dstRowBytes),
                            dstRowBytes,
                            dstRowBytes);
                    }
                }
            }

            return target;
        }
        finally
        {
            context.Unmap(_stagingTexture, 0);
        }
    }

    private void ReleaseGpuResources()
    {
        _renderTargetView?.Dispose();
        _renderTargetView = null;
        _renderTargetTexture?.Dispose();
        _renderTargetTexture = null;
        _stagingTexture?.Dispose();
        _stagingTexture = null;
        Array.Clear(_reusableReadbackRing);
        _readbackRingIndex = 0;
        Width = 0;
        Height = 0;
    }

    public void Dispose()
    {
        ReleaseGpuResources();
    }
}

/// <summary>
/// Manages a real DXGI swap chain (IDXGISwapChain1) bound to a native Win32 HWND
/// together with its backbuffer ID3D11RenderTargetView, safe buffer resizing, and Present().
/// </summary>
internal sealed class D3D11SwapChainSurface : IDisposable
{
    private IDXGISwapChain1? _swapChain;
    private ID3D11RenderTargetView? _backBufferRtv;

    public nint WindowHandle { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public ID3D11RenderTargetView? RenderTargetView => _backBufferRtv;
    public bool IsAttached => _swapChain is not null && _backBufferRtv is not null;

    public bool TryAttach(ID3D11Device device, IDXGIFactory2 factory, nint hwnd, int width, int height)
    {
        Detach(null);

        if (hwnd == IntPtr.Zero)
        {
            return false;
        }

        var w = Math.Clamp(width, 16, 4096);
        var h = Math.Clamp(height, 16, 4096);

        foreach (var swapEffect in new[] { SwapEffect.FlipDiscard, SwapEffect.Discard })
        {
            IDXGISwapChain1? candidate = null;
            try
            {
                var desc = new SwapChainDescription1
                {
                    Width = (uint)w,
                    Height = (uint)h,
                    Format = Format.B8G8R8A8_UNorm,
                    Stereo = false,
                    SampleDescription = new SampleDescription(1, 0),
                    BufferUsage = Usage.RenderTargetOutput,
                    BufferCount = 2,
                    Scaling = Scaling.Stretch,
                    SwapEffect = swapEffect,
                    AlphaMode = AlphaMode.Ignore,
                    Flags = SwapChainFlags.None
                };

                candidate = factory.CreateSwapChainForHwnd(device, hwnd, desc);
                using var backBuffer = candidate.GetBuffer<ID3D11Texture2D>(0);
                var rtv = device.CreateRenderTargetView(backBuffer);

                _swapChain = candidate;
                _backBufferRtv = rtv;
                WindowHandle = hwnd;
                Width = w;
                Height = h;
                return true;
            }
            catch
            {
                candidate?.Dispose();
            }
        }

        return false;
    }

    public bool Resize(ID3D11Device device, ID3D11DeviceContext context, int width, int height)
    {
        if (_swapChain is null)
        {
            return false;
        }

        var w = Math.Clamp(width, 16, 4096);
        var h = Math.Clamp(height, 16, 4096);
        if (Width == w && Height == h && _backBufferRtv is not null)
        {
            return true;
        }

        try
        {
            context.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>());
            _backBufferRtv?.Dispose();
            _backBufferRtv = null;

            _swapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
            using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            _backBufferRtv = device.CreateRenderTargetView(backBuffer);
            Width = w;
            Height = h;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Present()
    {
        _swapChain?.Present(0, PresentFlags.None);
    }

    public void Detach(ID3D11DeviceContext? context)
    {
        try
        {
            context?.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>());
        }
        catch { }

        _backBufferRtv?.Dispose();
        _backBufferRtv = null;
        _swapChain?.Dispose();
        _swapChain = null;
        WindowHandle = IntPtr.Zero;
        Width = 0;
        Height = 0;
    }

    public void Dispose()
    {
        Detach(null);
    }
}
