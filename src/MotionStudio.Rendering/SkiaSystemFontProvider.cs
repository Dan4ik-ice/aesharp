using MotionStudio.Core;
using MotionStudio.Domain;
using SkiaSharp;

namespace MotionStudio.Rendering;

/// <summary>
/// Enumerates installed operating-system font families via SkiaSharp's SKFontManager
/// with cached deduplication and deterministic fallback for missing fonts.
/// </summary>
public sealed class SkiaSystemFontProvider : ISystemFontProvider
{
    private static readonly string[] FallbackFamilies =
    [
        "Segoe UI",
        "Arial",
        "Calibri",
        "Consolas",
        "Georgia",
        "Impact",
        "Tahoma",
        "Times New Roman",
        "Verdana"
    ];

    private readonly Lazy<IReadOnlyList<string>> _installedFamilies;
    private readonly Lazy<HashSet<string>> _familyLookup;

    public string DefaultFontFamily => TextStyle.DefaultFontFamily;

    public SkiaSystemFontProvider()
    {
        _installedFamilies = new Lazy<IReadOnlyList<string>>(LoadInstalledFamilies);
        _familyLookup = new Lazy<HashSet<string>>(() =>
            new HashSet<string>(_installedFamilies.Value, StringComparer.OrdinalIgnoreCase));
    }

    public IReadOnlyList<string> GetInstalledFontFamilies() => _installedFamilies.Value;

    public string ResolveFontFamilyOrFallback(string? requestedFamily)
    {
        if (!string.IsNullOrWhiteSpace(requestedFamily))
        {
            var trimmed = requestedFamily.Trim();
            if (_familyLookup.Value.TryGetValue(trimmed, out var exact))
            {
                return exact;
            }
        }

        if (_familyLookup.Value.TryGetValue(DefaultFontFamily, out var defaultFound))
        {
            return defaultFound;
        }

        return _installedFamilies.Value.Count > 0 ? _installedFamilies.Value[0] : DefaultFontFamily;
    }

    private static IReadOnlyList<string> LoadInstalledFamilies()
    {
        try
        {
            var families = SKFontManager.Default.GetFontFamilies();
            if (families is { Length: > 0 })
            {
                var distinct = families
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .Select(f => f.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (distinct.Count > 0)
                {
                    return distinct;
                }
            }
        }
        catch
        {
            // Fall back gracefully in minimal headless environments
        }

        return FallbackFamilies;
    }
}
