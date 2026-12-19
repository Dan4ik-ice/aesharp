namespace MotionStudio.Core;

/// <summary>
/// Engine-agnostic provider for enumerating installed system fonts without coupling Core or UI
/// directly to native font-loading implementations.
/// </summary>
public interface ISystemFontProvider
{
    string DefaultFontFamily { get; }
    IReadOnlyList<string> GetInstalledFontFamilies();
    string ResolveFontFamilyOrFallback(string? requestedFamily);
}
