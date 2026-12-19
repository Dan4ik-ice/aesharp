using MotionStudio.Domain;

namespace MotionStudio.Core;

public enum RenderColorChannel
{
    Rgb = 0,
    Alpha = 1,
    Red = 2,
    Green = 3,
    Blue = 4
}

public readonly record struct RenderColorRgba(float R, float G, float B, float A)
{
    public static RenderColorRgba FromHex(string? hex, float alpha = 1.0f)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return new RenderColorRgba(0.24f, 0.55f, 1.0f, alpha);
        }

        var span = hex.AsSpan().Trim();
        if (span.StartsWith("#"))
        {
            span = span[1..];
        }

        try
        {
            if (span.Length == 6)
            {
                var r = Convert.ToByte(span[0..2].ToString(), 16) / 255f;
                var g = Convert.ToByte(span[2..4].ToString(), 16) / 255f;
                var b = Convert.ToByte(span[4..6].ToString(), 16) / 255f;
                return new RenderColorRgba(r, g, b, alpha);
            }

            if (span.Length == 8)
            {
                var a = Convert.ToByte(span[0..2].ToString(), 16) / 255f;
                var r = Convert.ToByte(span[2..4].ToString(), 16) / 255f;
                var g = Convert.ToByte(span[4..6].ToString(), 16) / 255f;
                var b = Convert.ToByte(span[6..8].ToString(), 16) / 255f;
                return new RenderColorRgba(r, g, b, a * alpha);
            }
        }
        catch
        {
            // Fallback to default studio accent color on malformed hex strings
        }

        return new RenderColorRgba(0.24f, 0.55f, 1.0f, alpha);
    }
}

/// <summary>
/// Immutable evaluated GPU effect command inside a layer's non-destructive effect stack.
/// </summary>
public sealed record RenderEffectCommand(
    string EffectTypeId,
    IReadOnlyDictionary<string, double> NumericParameters,
    IReadOnlyDictionary<string, RenderColorRgba> ColorParameters)
{
    public double GetNumber(string key, double fallback = 0.0)
        => NumericParameters is not null && NumericParameters.TryGetValue(key, out var val) && double.IsFinite(val)
            ? val
            : fallback;

    public RenderColorRgba GetColor(string key, RenderColorRgba fallback)
        => ColorParameters is not null && ColorParameters.TryGetValue(key, out var col)
            ? col
            : fallback;
}

/// <summary>
/// Immutable evaluated description of one visible layer ready for GPU compositing.
/// Independent of Avalonia and DirectX types.
/// </summary>
public sealed record RenderLayerCommand(
    Guid LayerId,
    LayerType LayerType,
    double PositionX,
    double PositionY,
    double ScaleX,
    double ScaleY,
    double RotationDegrees,
    double AnchorPointX,
    double AnchorPointY,
    double OpacityNormalized,
    double BaseWidth,
    double BaseHeight,
    RenderColorRgba FillColor,
    string? TextContent = null,
    DecodedFrameData? PixelFrame = null,
    Guid? TextureKeyId = null,
    bool IsMissingMedia = false,
    double CornerRadiusPx = 0.0,
    IReadOnlyList<RenderEffectCommand>? Effects = null,
    double CropLeft = 0.0,
    double CropTop = 0.0,
    double CropRight = 1.0,
    double CropBottom = 1.0,
    TextStyle? TextStyle = null);

/// <summary>
/// Complete immutable snapshot of a composition frame submitted to the GPU renderer.
/// Layers are ordered bottom-to-top (first item drawn first, last item drawn on top).
/// </summary>
public sealed record RenderSceneSnapshot(
    int CompositionWidth,
    int CompositionHeight,
    int TargetWidth,
    int TargetHeight,
    bool ShowCheckerboard,
    RenderColorChannel Channel,
    IReadOnlyList<RenderLayerCommand> Layers,
    long FrameNumber = 0,
    bool TransparentBackground = false);

/// <summary>
/// GPU-rendered composition frame ready for viewport display or inspection.
/// Pixels are premultiplied BGRA8888 (B, G, R, A byte order).
/// </summary>
public sealed record GpuRenderedFrame(
    int Width,
    int Height,
    int StrideBytes,
    byte[] BgraPixels,
    long RenderSequence,
    double RenderTimeMs);

public sealed record GpuRenderDiagnostics(
    bool IsInitialized,
    bool IsHardwareAccelerated,
    string BackendName,
    string AdapterName,
    int TargetWidth,
    int TargetHeight,
    int CachedTextureCount,
    long TotalFramesRendered,
    double LastRenderTimeMs,
    string? LastErrorMessage);

/// <summary>
/// Engine-agnostic contract for the GPU composition rendering backend.
/// Keeps Domain, Application, and UI decoupled from DirectX/Vortice types.
/// </summary>
public interface IRenderEngine : IDisposable
{
    string BackendName { get; }
    bool IsGpuAvailable { get; }
    string AdapterName { get; }
    string? InitializationError { get; }

    event EventHandler<GpuRenderedFrame>? FrameRendered;

    /// <summary>
    /// Initializes GPU device, context, shaders, and pipeline state (idempotent).
    /// Returns false without throwing if GPU initialization is unavailable.
    /// </summary>
    bool EnsureInitialized();

    /// <summary>
    /// Resizes the active GPU render target / swap chain backbuffer safely.
    /// </summary>
    void Resize(int width, int height);

    /// <summary>
    /// Attaches or detaches a native Win32 HWND swap chain for direct hardware presentation.
    /// </summary>
    bool AttachSwapChain(nint hwnd, int width, int height);
    void DetachSwapChain();

    /// <summary>
    /// Submits a scene snapshot for non-blocking background GPU rendering.
    /// Coalesces rapid submissions so only the latest scene is rendered.
    /// </summary>
    void RequestRender(RenderSceneSnapshot scene);

    /// <summary>
    /// Renders a scene synchronously on the GPU and returns the composited BGRA frame
    /// (also presents to an attached swap chain if present). Useful for deterministic tests and export.
    /// </summary>
    GpuRenderedFrame? RenderFrame(RenderSceneSnapshot scene);

    /// <summary>
    /// Evicts cached GPU textures for removed layers or media assets.
    /// </summary>
    void EvictTexture(Guid keyId);
    void ClearTextureCache();

    GpuRenderDiagnostics GetDiagnostics();
}
