using System.Runtime.CompilerServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace MotionStudio.Rendering;

/// <summary>
/// Owns core Direct3D 11 device, immediate context, DXGI factory, compiled HLSL shaders,
/// reusable geometry buffers, constant buffers, blend/sampler/rasterizer states, and disposal.
/// </summary>
internal sealed class D3D11DeviceResources : IDisposable
{
    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }
    public IDXGIFactory2 Factory { get; }
    public string AdapterName { get; }
    public bool IsHardwareAccelerated { get; }

    public ID3D11VertexShader BackgroundVertexShader { get; }
    public ID3D11PixelShader BackgroundPixelShader { get; }
    public ID3D11VertexShader LayerVertexShader { get; }
    public ID3D11PixelShader LayerPixelShader { get; }
    public ID3D11PixelShader SeparableBlurPixelShader { get; }
    public ID3D11PixelShader GlowExtractPixelShader { get; }
    public ID3D11PixelShader GlowCompositePixelShader { get; }
    public ID3D11PixelShader DropShadowExtractPixelShader { get; }
    public ID3D11PixelShader DropShadowCompositePixelShader { get; }
    public ID3D11PixelShader ColorCorrectionPixelShader { get; }
    public ID3D11PixelShader BasicEffectPixelShader { get; }
    public ID3D11PixelShader StylizeDistortPixelShader { get; }
    public ID3D11PixelShader MotionRetroPixelShader { get; }
    public ID3D11PixelShader FinalEffectPresentPixelShader { get; }
    public ID3D11InputLayout QuadInputLayout { get; }
    public ID3D11Buffer QuadVertexBuffer { get; }
    public ID3D11Buffer QuadIndexBuffer { get; }
    public ID3D11Buffer BackgroundConstantBuffer { get; }
    public ID3D11Buffer LayerConstantBuffer { get; }
    public ID3D11Buffer EffectConstantBuffer { get; }
    public ID3D11BlendState PremultipliedAlphaBlendState { get; }
    public ID3D11BlendState OpaqueBlendState { get; }
    public ID3D11SamplerState LinearClampSampler { get; }
    public ID3D11RasterizerState NoCullRasterizerState { get; }

    private bool _disposed;

    private D3D11DeviceResources(
        ID3D11Device device,
        ID3D11DeviceContext context,
        IDXGIFactory2 factory,
        string adapterName,
        bool isHardwareAccelerated)
    {
        Device = device;
        Context = context;
        Factory = factory;
        AdapterName = adapterName;
        IsHardwareAccelerated = isHardwareAccelerated;

        // Compile HLSL SM 5.0 shaders once
        var bgVsBytecode = CompileShader(D3D11Shaders.BackgroundHlsl, "VsMain", "vs_5_0");
        var bgPsBytecode = CompileShader(D3D11Shaders.BackgroundHlsl, "PsMain", "ps_5_0");
        var layerVsBytecode = CompileShader(D3D11Shaders.LayerHlsl, "VsMain", "vs_5_0");
        var layerPsBytecode = CompileShader(D3D11Shaders.LayerHlsl, "PsMain", "ps_5_0");

        BackgroundVertexShader = device.CreateVertexShader(bgVsBytecode);
        BackgroundPixelShader = device.CreatePixelShader(bgPsBytecode);
        LayerVertexShader = device.CreateVertexShader(layerVsBytecode);
        LayerPixelShader = device.CreatePixelShader(layerPsBytecode);

        SeparableBlurPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsSeparableBlur", "ps_5_0"));
        GlowExtractPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsGlowExtract", "ps_5_0"));
        GlowCompositePixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsGlowComposite", "ps_5_0"));
        DropShadowExtractPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsDropShadowExtract", "ps_5_0"));
        DropShadowCompositePixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsDropShadowComposite", "ps_5_0"));
        ColorCorrectionPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsColorCorrection", "ps_5_0"));
        BasicEffectPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsBasicEffect", "ps_5_0"));
        StylizeDistortPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsStylizeDistortEffect", "ps_5_0"));
        MotionRetroPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsMotionRetroEffect", "ps_5_0"));
        FinalEffectPresentPixelShader = device.CreatePixelShader(CompileShader(D3D11EffectShaders.HlslSource, "PsFinalEffectPresent", "ps_5_0"));

        var inputElements = new[]
        {
            new InputElementDescription("POSITION", 0, Format.R32G32_Float, 0, 0, InputClassification.PerVertexData, 0),
            new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 8, 0, InputClassification.PerVertexData, 0)
        };
        QuadInputLayout = device.CreateInputLayout(inputElements, layerVsBytecode);

        // Unit quad centered at (0,0), top-left (-0.5,-0.5) uv(0,0) to bottom-right (+0.5,+0.5) uv(1,1)
        var vertices = new D3D11Shaders.QuadVertex[]
        {
            new(-0.5f, -0.5f, 0.0f, 0.0f),
            new( 0.5f, -0.5f, 1.0f, 0.0f),
            new( 0.5f,  0.5f, 1.0f, 1.0f),
            new(-0.5f,  0.5f, 0.0f, 1.0f)
        };
        QuadVertexBuffer = device.CreateBuffer(vertices, BindFlags.VertexBuffer, ResourceUsage.Immutable);

        var indices = new ushort[] { 0, 1, 2, 0, 2, 3 };
        QuadIndexBuffer = device.CreateBuffer(indices, BindFlags.IndexBuffer, ResourceUsage.Immutable);

        BackgroundConstantBuffer = device.CreateBuffer(
            new BufferDescription(
                (uint)Unsafe.SizeOf<D3D11Shaders.BackgroundConstants>(),
                BindFlags.ConstantBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write));

        LayerConstantBuffer = device.CreateBuffer(
            new BufferDescription(
                (uint)Unsafe.SizeOf<D3D11Shaders.LayerConstants>(),
                BindFlags.ConstantBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write));

        EffectConstantBuffer = device.CreateBuffer(
            new BufferDescription(
                (uint)Unsafe.SizeOf<D3D11EffectShaders.EffectConstants>(),
                BindFlags.ConstantBuffer,
                ResourceUsage.Dynamic,
                CpuAccessFlags.Write));

        // Premultiplied alpha blending (matches BGRA8888 Premul textures & shader output)
        var premulBlendDesc = new BlendDescription
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false
        };
        premulBlendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.InverseSourceAlpha,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.InverseSourceAlpha,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        PremultipliedAlphaBlendState = device.CreateBlendState(premulBlendDesc);

        var opaqueBlendDesc = new BlendDescription
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false
        };
        opaqueBlendDesc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = false,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        OpaqueBlendState = device.CreateBlendState(opaqueBlendDesc);

        var samplerDesc = new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            MaxAnisotropy = 1,
            ComparisonFunc = ComparisonFunction.Never,
            MinLOD = 0,
            MaxLOD = float.MaxValue
        };
        LinearClampSampler = device.CreateSamplerState(samplerDesc);

        var rastDesc = new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None, // Allows negative ScaleX/ScaleY mirroring without culling
            FrontCounterClockwise = false,
            DepthClipEnable = false,
            ScissorEnable = false,
            MultisampleEnable = false,
            AntialiasedLineEnable = false
        };
        NoCullRasterizerState = device.CreateRasterizerState(rastDesc);
    }

    public static bool TryCreate(out D3D11DeviceResources? resources, out string? errorMessage)
    {
        resources = null;
        errorMessage = null;

        if (!OperatingSystem.IsWindows())
        {
            errorMessage = "Direct3D 11 GPU rendering is supported on Windows platforms.";
            return false;
        }

        var featureLevels = new[]
        {
            FeatureLevel.Level_11_1,
            FeatureLevel.Level_11_0,
            FeatureLevel.Level_10_1,
            FeatureLevel.Level_10_0
        };

        var creationFlags = DeviceCreationFlags.BgraSupport;

        // 1. Prefer real Hardware GPU adapter; 2. Gracefully fall back to WARP software rasterizer
        foreach (var driverType in new[] { DriverType.Hardware, DriverType.Warp })
        {
            ID3D11Device? device = null;
            ID3D11DeviceContext? context = null;
            IDXGIFactory2? factory = null;

            try
            {
                var hr = D3D11.D3D11CreateDevice(
                    null,
                    driverType,
                    creationFlags,
                    featureLevels,
                    out device,
                    out _,
                    out context);

                if (hr.Failure || device is null || context is null)
                {
                    device?.Dispose();
                    context?.Dispose();
                    continue;
                }

                string adapterName = driverType == DriverType.Warp ? "Microsoft Basic Render Driver (WARP)" : "Direct3D 11 Hardware GPU";
                using (var dxgiDevice = device.QueryInterface<IDXGIDevice>())
                using (var adapter = dxgiDevice.GetAdapter())
                {
                    if (!string.IsNullOrWhiteSpace(adapter.Description.Description))
                    {
                        adapterName = adapter.Description.Description.Trim('\0', ' ');
                    }

                    factory = adapter.GetParent<IDXGIFactory2>();
                }

                if (factory is null)
                {
                    factory = DXGI.CreateDXGIFactory1<IDXGIFactory2>();
                }

                resources = new D3D11DeviceResources(
                    device,
                    context,
                    factory,
                    adapterName,
                    isHardwareAccelerated: driverType == DriverType.Hardware);
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                factory?.Dispose();
                context?.Dispose();
                device?.Dispose();
            }
        }

        errorMessage ??= "Failed to initialize Direct3D 11 hardware or WARP device.";
        return false;
    }

    private static byte[] CompileShader(string hlslSource, string entryPoint, string profile)
    {
        var result = Compiler.Compile(
            hlslSource,
            entryPoint,
            "MotionStudio.hlsl",
            profile,
            out var bytecode,
            out var errorBlob);

        using (errorBlob)
        {
            if (result.Failure || bytecode is null)
            {
                var err = errorBlob is not null ? errorBlob.AsString() : result.ToString();
                throw new InvalidOperationException($"HLSL compilation failed ({entryPoint}/{profile}): {err}");
            }

            using (bytecode)
            {
                return bytecode.AsBytes().ToArray();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        NoCullRasterizerState.Dispose();
        LinearClampSampler.Dispose();
        OpaqueBlendState.Dispose();
        PremultipliedAlphaBlendState.Dispose();
        EffectConstantBuffer.Dispose();
        LayerConstantBuffer.Dispose();
        BackgroundConstantBuffer.Dispose();
        QuadIndexBuffer.Dispose();
        QuadVertexBuffer.Dispose();
        QuadInputLayout.Dispose();
        FinalEffectPresentPixelShader.Dispose();
        MotionRetroPixelShader.Dispose();
        StylizeDistortPixelShader.Dispose();
        BasicEffectPixelShader.Dispose();
        ColorCorrectionPixelShader.Dispose();
        DropShadowCompositePixelShader.Dispose();
        DropShadowExtractPixelShader.Dispose();
        GlowCompositePixelShader.Dispose();
        GlowExtractPixelShader.Dispose();
        SeparableBlurPixelShader.Dispose();
        LayerPixelShader.Dispose();
        LayerVertexShader.Dispose();
        BackgroundPixelShader.Dispose();
        BackgroundVertexShader.Dispose();
        Factory.Dispose();
        Context.Dispose();
        Device.Dispose();
    }
}
