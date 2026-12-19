using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public sealed record TextStylePresetItem(
    string Id,
    string Name,
    string Subtitle,
    string SampleText,
    string PreviewTextColorHex,
    string PreviewBgColorHex,
    string PreviewBorderColorHex,
    TextStyle Style);

/// <summary>
/// ViewModel for the 4th Left Tool Rail "Text" panel:
/// quick "+ Add Text" creation at playhead, installed system font picker with live search,
/// typography controls, non-destructive Text Effects (Stroke, Shadow, Glow, Background Pill,
/// Gradient Fill), and clickable ready-to-use Text Style Presets.
/// </summary>
public sealed partial class TextPanelViewModel : ObservableObject, IDisposable
{
    private readonly IProjectSessionService _session;
    private readonly IPlaybackService _playback;
    private readonly IStudioStatusService _statusService;
    private readonly ISystemFontProvider _fontProvider;
    private readonly IReadOnlyList<string> _allFontFamilies;

    private bool _isSyncing;
    private bool _disposed;

    public IReadOnlyList<string> ColorSwatches { get; } =
    [
        "#FFFFFF", "#E2E8F0", "#15171A", "#000000",
        "#4389D8", "#3BB273", "#E5A93B", "#E05D5D"
    ];

    public IReadOnlyList<TextStylePresetItem> StylePresets { get; } =
    [
        new TextStylePresetItem(
            Id: "clean_title",
            Name: "Clean Title",
            Subtitle: "Modern bold sans",
            SampleText: "Clean Title",
            PreviewTextColorHex: "#FFFFFF",
            PreviewBgColorHex: "#202328",
            PreviewBorderColorHex: "#343940",
            Style: new TextStyle
            {
                FontFamily = "Segoe UI",
                FontSize = 64.0,
                IsBold = true,
                IsItalic = false,
                Alignment = TextHorizontalAlignment.Center,
                LetterSpacing = 1.0,
                LineHeight = 1.15,
                TextColorHex = "#FFFFFF",
                ShadowEnabled = true,
                ShadowColorHex = "#000000",
                ShadowOpacity = 45.0,
                ShadowBlurRadius = 6.0,
                ShadowOffsetX = 0.0,
                ShadowOffsetY = 3.0
            }),

        new TextStylePresetItem(
            Id: "bold_outline",
            Name: "Bold Outline",
            Subtitle: "Crisp heavy stroke",
            SampleText: "BOLD IMPACT",
            PreviewTextColorHex: "#FFFFFF",
            PreviewBgColorHex: "#202328",
            PreviewBorderColorHex: "#525A66",
            Style: new TextStyle
            {
                FontFamily = "Impact",
                FontSize = 72.0,
                IsBold = true,
                IsItalic = false,
                Alignment = TextHorizontalAlignment.Center,
                LetterSpacing = 1.5,
                LineHeight = 1.1,
                TextColorHex = "#FFFFFF",
                StrokeEnabled = true,
                StrokeColorHex = "#000000",
                StrokeThickness = 6.0,
                ShadowEnabled = true,
                ShadowColorHex = "#000000",
                ShadowOpacity = 65.0,
                ShadowBlurRadius = 4.0,
                ShadowOffsetX = 3.0,
                ShadowOffsetY = 4.0
            }),

        new TextStylePresetItem(
            Id: "caption_box",
            Name: "Caption Box",
            Subtitle: "Subtitle pill plate",
            SampleText: "Subtitle Caption",
            PreviewTextColorHex: "#F1F5F9",
            PreviewBgColorHex: "#15171A",
            PreviewBorderColorHex: "#4389D8",
            Style: new TextStyle
            {
                FontFamily = "Segoe UI",
                FontSize = 44.0,
                IsBold = true,
                IsItalic = false,
                Alignment = TextHorizontalAlignment.Center,
                LetterSpacing = 0.0,
                LineHeight = 1.2,
                TextColorHex = "#F1F5F9",
                ShadowEnabled = false,
                BackgroundEnabled = true,
                BackgroundColorHex = "#15171A",
                BackgroundOpacity = 88.0,
                BackgroundPaddingX = 28.0,
                BackgroundPaddingY = 14.0,
                BackgroundCornerRadius = 12.0
            }),

        new TextStylePresetItem(
            Id: "soft_glow",
            Name: "Soft Glow",
            Subtitle: "Optical studio bloom",
            SampleText: "Soft Glow",
            PreviewTextColorHex: "#D8E9FF",
            PreviewBgColorHex: "#1C2430",
            PreviewBorderColorHex: "#4389D8",
            Style: new TextStyle
            {
                FontFamily = "Segoe UI",
                FontSize = 62.0,
                IsBold = true,
                IsItalic = false,
                Alignment = TextHorizontalAlignment.Center,
                LetterSpacing = 2.0,
                LineHeight = 1.15,
                TextColorHex = "#FFFFFF",
                ShadowEnabled = true,
                ShadowColorHex = "#000000",
                ShadowOpacity = 35.0,
                ShadowBlurRadius = 4.0,
                ShadowOffsetX = 0.0,
                ShadowOffsetY = 2.0,
                GlowEnabled = true,
                GlowColorHex = "#4389D8",
                GlowRadius = 18.0,
                GlowIntensity = 125.0
            }),

        new TextStylePresetItem(
            Id: "cinematic",
            Name: "Cinematic",
            Subtitle: "Wide-tracked serif",
            SampleText: "CINEMATIC",
            PreviewTextColorHex: "#F5EEDB",
            PreviewBgColorHex: "#202328",
            PreviewBorderColorHex: "#474D57",
            Style: new TextStyle
            {
                FontFamily = "Georgia",
                FontSize = 50.0,
                IsBold = false,
                IsItalic = false,
                Alignment = TextHorizontalAlignment.Center,
                LetterSpacing = 10.0,
                LineHeight = 1.25,
                TextColorHex = "#F5EEDB",
                ShadowEnabled = true,
                ShadowColorHex = "#000000",
                ShadowOpacity = 72.0,
                ShadowBlurRadius = 10.0,
                ShadowOffsetX = 0.0,
                ShadowOffsetY = 4.0
            }),

        new TextStylePresetItem(
            Id: "retro_impact",
            Name: "Retro Impact",
            Subtitle: "Warm gradient + stroke",
            SampleText: "RETRO WAVE",
            PreviewTextColorHex: "#FDE68A",
            PreviewBgColorHex: "#262024",
            PreviewBorderColorHex: "#C99A49",
            Style: new TextStyle
            {
                FontFamily = "Impact",
                FontSize = 68.0,
                IsBold = true,
                IsItalic = true,
                Alignment = TextHorizontalAlignment.Center,
                LetterSpacing = 2.0,
                LineHeight = 1.1,
                TextColorHex = "#FDE68A",
                GradientEnabled = true,
                GradientStartColorHex = "#FDE68A",
                GradientEndColorHex = "#EA580C",
                GradientAngle = 90.0,
                StrokeEnabled = true,
                StrokeColorHex = "#1F1B24",
                StrokeThickness = 5.0,
                ShadowEnabled = true,
                ShadowColorHex = "#000000",
                ShadowOpacity = 85.0,
                ShadowBlurRadius = 2.0,
                ShadowOffsetX = 4.0,
                ShadowOffsetY = 5.0
            })
    ];

    public ObservableCollection<string> FilteredFontFamilies { get; } = [];

    [ObservableProperty]
    private string _fontSearchQuery = string.Empty;

    [ObservableProperty]
    private string _textContent = string.Empty;

    [ObservableProperty]
    private string _selectedFontFamily = TextStyle.DefaultFontFamily;

    [ObservableProperty]
    private double _fontSize = 56.0;

    [ObservableProperty]
    private bool _isBold = true;

    [ObservableProperty]
    private bool _isItalic;

    [ObservableProperty]
    private TextHorizontalAlignment _alignment = TextHorizontalAlignment.Center;

    [ObservableProperty]
    private double _letterSpacing;

    [ObservableProperty]
    private double _lineHeight = 1.2;

    [ObservableProperty]
    private string _textColorHex = "#FFFFFF";

    // Stroke
    [ObservableProperty]
    private bool _strokeEnabled;

    [ObservableProperty]
    private string _strokeColorHex = "#000000";

    [ObservableProperty]
    private double _strokeThickness = 4.0;

    // Shadow
    [ObservableProperty]
    private bool _shadowEnabled = true;

    [ObservableProperty]
    private string _shadowColorHex = "#000000";

    [ObservableProperty]
    private double _shadowOpacity = 60.0;

    [ObservableProperty]
    private double _shadowBlurRadius = 4.0;

    [ObservableProperty]
    private double _shadowOffsetX = 2.0;

    [ObservableProperty]
    private double _shadowOffsetY = 2.0;

    // Glow
    [ObservableProperty]
    private bool _glowEnabled;

    [ObservableProperty]
    private string _glowColorHex = "#4389D8";

    [ObservableProperty]
    private double _glowRadius = 14.0;

    [ObservableProperty]
    private double _glowIntensity = 85.0;

    // Background Box / Caption Pill
    [ObservableProperty]
    private bool _backgroundEnabled;

    [ObservableProperty]
    private string _backgroundColorHex = "#15171A";

    [ObservableProperty]
    private double _backgroundOpacity = 82.0;

    [ObservableProperty]
    private double _backgroundPaddingX = 24.0;

    [ObservableProperty]
    private double _backgroundPaddingY = 12.0;

    [ObservableProperty]
    private double _backgroundCornerRadius = 12.0;

    // Gradient Fill
    [ObservableProperty]
    private bool _gradientEnabled;

    [ObservableProperty]
    private string _gradientStartColorHex = "#FFFFFF";

    [ObservableProperty]
    private string _gradientEndColorHex = "#4389D8";

    [ObservableProperty]
    private double _gradientAngle = 90.0;

    public Layer? SelectedTextLayer => _session.SelectedLayer is { LayerType: LayerType.Text } textLayer ? textLayer : null;
    public bool HasSelectedTextLayer => SelectedTextLayer is not null;
    public bool ShowNoTextSelectedHint => !HasSelectedTextLayer;
    public bool IsSelectedLayerLocked => SelectedTextLayer?.IsLocked ?? false;
    public bool CanEditSelectedText => HasSelectedTextLayer && !IsSelectedLayerLocked;
    public string SelectedLayerTitle => SelectedTextLayer is null
        ? "No Text Layer Selected"
        : (SelectedTextLayer.IsLocked ? $"{SelectedTextLayer.Name} · Locked" : SelectedTextLayer.Name);

    public bool IsAlignLeft => Alignment == TextHorizontalAlignment.Left;
    public bool IsAlignCenter => Alignment == TextHorizontalAlignment.Center;
    public bool IsAlignRight => Alignment == TextHorizontalAlignment.Right;

    public string FontSizeLabel => $"{FontSize:0} px";
    public string LetterSpacingLabel => $"{LetterSpacing:0.#} px";
    public string LineHeightLabel => $"{LineHeight:0.00}×";
    public string StrokeThicknessLabel => $"{StrokeThickness:0.#} px";
    public string ShadowOpacityLabel => $"{ShadowOpacity:0}%";
    public string ShadowBlurLabel => $"{ShadowBlurRadius:0.#} px";
    public string ShadowOffsetXLabel => $"{ShadowOffsetX:0} px";
    public string ShadowOffsetYLabel => $"{ShadowOffsetY:0} px";
    public string GlowRadiusLabel => $"{GlowRadius:0.#} px";
    public string GlowIntensityLabel => $"{GlowIntensity:0}%";
    public string BackgroundOpacityLabel => $"{BackgroundOpacity:0}%";
    public string BackgroundPaddingXLabel => $"{BackgroundPaddingX:0} px";
    public string BackgroundPaddingYLabel => $"{BackgroundPaddingY:0} px";
    public string BackgroundCornerRadiusLabel => $"{BackgroundCornerRadius:0} px";
    public string GradientAngleLabel => $"{GradientAngle:0}°";
    public string FontCountLabel => $"{FilteredFontFamilies.Count} fonts";

    public TextPanelViewModel(
        IProjectSessionService session,
        IPlaybackService playback,
        IStudioStatusService statusService,
        ISystemFontProvider? fontProvider = null)
    {
        _session = session;
        _playback = playback;
        _statusService = statusService;
        _fontProvider = fontProvider ?? new FallbackSystemFontProvider();
        _allFontFamilies = _fontProvider.GetInstalledFontFamilies();

        RebuildFilteredFonts();

        _session.SelectedLayerChanged += OnSessionTextStateChanged;
        _session.LayersChanged += OnSessionTextStateChanged;
        _session.ActiveCompositionChanged += OnSessionTextStateChanged;
        _session.ProjectStateChanged += OnSessionTextStateChanged;

        SyncFromSelectedLayer();
    }

    private void OnSessionTextStateChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
        {
            UiThread.Run(() =>
            {
                if (!_disposed)
                {
                    SyncFromSelectedLayer();
                }
            });
        }
    }

    private void SyncFromSelectedLayer()
    {
        _isSyncing = true;
        try
        {
            var layer = SelectedTextLayer;
            var style = layer?.TextStyle ?? TextStyle.Default;
            var resolvedFont = _fontProvider.ResolveFontFamilyOrFallback(style.FontFamily);

            TextContent = layer?.TextContent ?? string.Empty;
            SelectedFontFamily = resolvedFont;
            EnsureFontInFilteredList(resolvedFont);

            FontSize = style.FontSize;
            IsBold = style.IsBold;
            IsItalic = style.IsItalic;
            Alignment = style.Alignment;
            LetterSpacing = style.LetterSpacing;
            LineHeight = style.LineHeight;
            TextColorHex = style.TextColorHex;

            StrokeEnabled = style.StrokeEnabled;
            StrokeColorHex = style.StrokeColorHex;
            StrokeThickness = style.StrokeThickness;

            ShadowEnabled = style.ShadowEnabled;
            ShadowColorHex = style.ShadowColorHex;
            ShadowOpacity = style.ShadowOpacity;
            ShadowBlurRadius = style.ShadowBlurRadius;
            ShadowOffsetX = style.ShadowOffsetX;
            ShadowOffsetY = style.ShadowOffsetY;

            GlowEnabled = style.GlowEnabled;
            GlowColorHex = style.GlowColorHex;
            GlowRadius = style.GlowRadius;
            GlowIntensity = style.GlowIntensity;

            BackgroundEnabled = style.BackgroundEnabled;
            BackgroundColorHex = style.BackgroundColorHex;
            BackgroundOpacity = style.BackgroundOpacity;
            BackgroundPaddingX = style.BackgroundPaddingX;
            BackgroundPaddingY = style.BackgroundPaddingY;
            BackgroundCornerRadius = style.BackgroundCornerRadius;

            GradientEnabled = style.GradientEnabled;
            GradientStartColorHex = style.GradientStartColorHex;
            GradientEndColorHex = style.GradientEndColorHex;
            GradientAngle = style.GradientAngle;

            NotifyHeaderAndReadouts();
        }
        finally
        {
            _isSyncing = false;
        }
    }

    private void NotifyHeaderAndReadouts()
    {
        OnPropertyChanged(nameof(SelectedTextLayer));
        OnPropertyChanged(nameof(HasSelectedTextLayer));
        OnPropertyChanged(nameof(ShowNoTextSelectedHint));
        OnPropertyChanged(nameof(IsSelectedLayerLocked));
        OnPropertyChanged(nameof(CanEditSelectedText));
        OnPropertyChanged(nameof(SelectedLayerTitle));
        OnPropertyChanged(nameof(IsAlignLeft));
        OnPropertyChanged(nameof(IsAlignCenter));
        OnPropertyChanged(nameof(IsAlignRight));
        OnPropertyChanged(nameof(FontSizeLabel));
        OnPropertyChanged(nameof(LetterSpacingLabel));
        OnPropertyChanged(nameof(LineHeightLabel));
        OnPropertyChanged(nameof(StrokeThicknessLabel));
        OnPropertyChanged(nameof(ShadowOpacityLabel));
        OnPropertyChanged(nameof(ShadowBlurLabel));
        OnPropertyChanged(nameof(ShadowOffsetXLabel));
        OnPropertyChanged(nameof(ShadowOffsetYLabel));
        OnPropertyChanged(nameof(GlowRadiusLabel));
        OnPropertyChanged(nameof(GlowIntensityLabel));
        OnPropertyChanged(nameof(BackgroundOpacityLabel));
        OnPropertyChanged(nameof(BackgroundPaddingXLabel));
        OnPropertyChanged(nameof(BackgroundPaddingYLabel));
        OnPropertyChanged(nameof(BackgroundCornerRadiusLabel));
        OnPropertyChanged(nameof(GradientAngleLabel));
        OnPropertyChanged(nameof(FontCountLabel));
    }

    private void PushCurrentStyleToSession(string? description = null)
    {
        if (_isSyncing || SelectedTextLayer is not { IsLocked: false } layer)
        {
            return;
        }

        var nextStyle = new TextStyle
        {
            FontFamily = string.IsNullOrWhiteSpace(SelectedFontFamily)
                ? _fontProvider.DefaultFontFamily
                : SelectedFontFamily,
            FontSize = FontSize,
            IsBold = IsBold,
            IsItalic = IsItalic,
            Alignment = Alignment,
            LetterSpacing = LetterSpacing,
            LineHeight = LineHeight,
            TextColorHex = TextStyle.NormalizeHex(TextColorHex, layer.TextStyle.TextColorHex),

            StrokeEnabled = StrokeEnabled,
            StrokeColorHex = TextStyle.NormalizeHex(StrokeColorHex, layer.TextStyle.StrokeColorHex),
            StrokeThickness = StrokeThickness,

            ShadowEnabled = ShadowEnabled,
            ShadowColorHex = TextStyle.NormalizeHex(ShadowColorHex, layer.TextStyle.ShadowColorHex),
            ShadowOpacity = ShadowOpacity,
            ShadowBlurRadius = ShadowBlurRadius,
            ShadowOffsetX = ShadowOffsetX,
            ShadowOffsetY = ShadowOffsetY,

            GlowEnabled = GlowEnabled,
            GlowColorHex = TextStyle.NormalizeHex(GlowColorHex, layer.TextStyle.GlowColorHex),
            GlowRadius = GlowRadius,
            GlowIntensity = GlowIntensity,

            BackgroundEnabled = BackgroundEnabled,
            BackgroundColorHex = TextStyle.NormalizeHex(BackgroundColorHex, layer.TextStyle.BackgroundColorHex),
            BackgroundOpacity = BackgroundOpacity,
            BackgroundPaddingX = BackgroundPaddingX,
            BackgroundPaddingY = BackgroundPaddingY,
            BackgroundCornerRadius = BackgroundCornerRadius,

            GradientEnabled = GradientEnabled,
            GradientStartColorHex = TextStyle.NormalizeHex(GradientStartColorHex, layer.TextStyle.GradientStartColorHex),
            GradientEndColorHex = TextStyle.NormalizeHex(GradientEndColorHex, layer.TextStyle.GradientEndColorHex),
            GradientAngle = GradientAngle
        }.Validate();

        _session.UpdateLayerTextStyle(layer.LayerId, nextStyle, description);
    }

    private void RebuildFilteredFonts()
    {
        var query = FontSearchQuery.Trim();
        FilteredFontFamilies.Clear();

        for (var i = 0; i < _allFontFamilies.Count; i++)
        {
            var fam = _allFontFamilies[i];
            if (string.IsNullOrEmpty(query) || fam.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredFontFamilies.Add(fam);
            }
        }

        if (!string.IsNullOrWhiteSpace(SelectedFontFamily))
        {
            EnsureFontInFilteredList(SelectedFontFamily);
        }

        OnPropertyChanged(nameof(FontCountLabel));
    }

    private void EnsureFontInFilteredList(string fontFamily)
    {
        if (string.IsNullOrWhiteSpace(fontFamily))
        {
            return;
        }

        for (var i = 0; i < FilteredFontFamilies.Count; i++)
        {
            if (string.Equals(FilteredFontFamilies[i], fontFamily, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        FilteredFontFamilies.Insert(0, fontFamily);
    }

    partial void OnFontSearchQueryChanged(string value) => RebuildFilteredFonts();

    partial void OnTextContentChanged(string value)
    {
        if (_isSyncing || SelectedTextLayer is not { IsLocked: false } layer)
        {
            return;
        }

        _session.SetLayerText(layer.LayerId, value ?? string.Empty);
    }

    partial void OnSelectedFontFamilyChanged(string value) => PushCurrentStyleToSession("Change Font Family");
    partial void OnFontSizeChanged(double value) { OnPropertyChanged(nameof(FontSizeLabel)); PushCurrentStyleToSession("Change Font Size"); }
    partial void OnIsBoldChanged(bool value) => PushCurrentStyleToSession("Toggle Bold");
    partial void OnIsItalicChanged(bool value) => PushCurrentStyleToSession("Toggle Italic");
    partial void OnAlignmentChanged(TextHorizontalAlignment value)
    {
        OnPropertyChanged(nameof(IsAlignLeft));
        OnPropertyChanged(nameof(IsAlignCenter));
        OnPropertyChanged(nameof(IsAlignRight));
        PushCurrentStyleToSession("Change Text Alignment");
    }
    partial void OnLetterSpacingChanged(double value) { OnPropertyChanged(nameof(LetterSpacingLabel)); PushCurrentStyleToSession("Change Letter Spacing"); }
    partial void OnLineHeightChanged(double value) { OnPropertyChanged(nameof(LineHeightLabel)); PushCurrentStyleToSession("Change Line Height"); }
    partial void OnTextColorHexChanged(string value) { if (IsCompleteHex(value)) PushCurrentStyleToSession("Change Text Color"); }

    partial void OnStrokeEnabledChanged(bool value) => PushCurrentStyleToSession("Toggle Text Stroke");
    partial void OnStrokeColorHexChanged(string value) { if (IsCompleteHex(value)) PushCurrentStyleToSession("Change Stroke Color"); }
    partial void OnStrokeThicknessChanged(double value) { OnPropertyChanged(nameof(StrokeThicknessLabel)); PushCurrentStyleToSession("Change Stroke Thickness"); }

    partial void OnShadowEnabledChanged(bool value) => PushCurrentStyleToSession("Toggle Text Shadow");
    partial void OnShadowColorHexChanged(string value) { if (IsCompleteHex(value)) PushCurrentStyleToSession("Change Shadow Color"); }
    partial void OnShadowOpacityChanged(double value) { OnPropertyChanged(nameof(ShadowOpacityLabel)); PushCurrentStyleToSession("Change Shadow Opacity"); }
    partial void OnShadowBlurRadiusChanged(double value) { OnPropertyChanged(nameof(ShadowBlurLabel)); PushCurrentStyleToSession("Change Shadow Blur"); }
    partial void OnShadowOffsetXChanged(double value) { OnPropertyChanged(nameof(ShadowOffsetXLabel)); PushCurrentStyleToSession("Change Shadow Offset X"); }
    partial void OnShadowOffsetYChanged(double value) { OnPropertyChanged(nameof(ShadowOffsetYLabel)); PushCurrentStyleToSession("Change Shadow Offset Y"); }

    partial void OnGlowEnabledChanged(bool value) => PushCurrentStyleToSession("Toggle Text Glow");
    partial void OnGlowColorHexChanged(string value) { if (IsCompleteHex(value)) PushCurrentStyleToSession("Change Glow Color"); }
    partial void OnGlowRadiusChanged(double value) { OnPropertyChanged(nameof(GlowRadiusLabel)); PushCurrentStyleToSession("Change Glow Radius"); }
    partial void OnGlowIntensityChanged(double value) { OnPropertyChanged(nameof(GlowIntensityLabel)); PushCurrentStyleToSession("Change Glow Intensity"); }

    partial void OnBackgroundEnabledChanged(bool value) => PushCurrentStyleToSession("Toggle Text Background");
    partial void OnBackgroundColorHexChanged(string value) { if (IsCompleteHex(value)) PushCurrentStyleToSession("Change Background Color"); }
    partial void OnBackgroundOpacityChanged(double value) { OnPropertyChanged(nameof(BackgroundOpacityLabel)); PushCurrentStyleToSession("Change Background Opacity"); }
    partial void OnBackgroundPaddingXChanged(double value) { OnPropertyChanged(nameof(BackgroundPaddingXLabel)); PushCurrentStyleToSession("Change Background Padding X"); }
    partial void OnBackgroundPaddingYChanged(double value) { OnPropertyChanged(nameof(BackgroundPaddingYLabel)); PushCurrentStyleToSession("Change Background Padding Y"); }
    partial void OnBackgroundCornerRadiusChanged(double value) { OnPropertyChanged(nameof(BackgroundCornerRadiusLabel)); PushCurrentStyleToSession("Change Background Radius"); }

    partial void OnGradientEnabledChanged(bool value) => PushCurrentStyleToSession("Toggle Text Gradient");
    partial void OnGradientStartColorHexChanged(string value) { if (IsCompleteHex(value)) PushCurrentStyleToSession("Change Gradient Start Color"); }
    partial void OnGradientEndColorHexChanged(string value) { if (IsCompleteHex(value)) PushCurrentStyleToSession("Change Gradient End Color"); }
    partial void OnGradientAngleChanged(double value) { OnPropertyChanged(nameof(GradientAngleLabel)); PushCurrentStyleToSession("Change Gradient Angle"); }

    [RelayCommand]
    private void AddText()
    {
        if (_session.ActiveComposition is null)
        {
            return;
        }

        var startTime = TimeSpan.FromSeconds(Math.Max(0.0, _playback.CurrentTimeSeconds));
        var resolvedStyle = TextStyle.Default with
        {
            FontFamily = _fontProvider.ResolveFontFamilyOrFallback(TextStyle.DefaultFontFamily)
        };
        var created = _session.AddTextLayer("MotCut", resolvedStyle, startTime);
        _statusService.SetStatus($"Added Text layer '{created.Name}' at {_playback.Timecode}");
    }

    [RelayCommand]
    private void ApplyPreset(TextStylePresetItem? preset)
    {
        if (preset is null || _session.ActiveComposition is null)
        {
            return;
        }

        var resolvedStyle = preset.Style with
        {
            FontFamily = _fontProvider.ResolveFontFamilyOrFallback(preset.Style.FontFamily)
        };

        if (SelectedTextLayer is { } existing)
        {
            if (existing.IsLocked)
            {
                _statusService.SetStatus($"Cannot apply '{preset.Name}': '{existing.Name}' is locked");
                return;
            }

            _session.UpdateLayerTextStyle(existing.LayerId, resolvedStyle, $"Apply Text Preset ({preset.Name})");
            _statusService.SetStatus($"Applied text preset '{preset.Name}' to '{existing.Name}'");
            return;
        }

        var startTime = TimeSpan.FromSeconds(Math.Max(0.0, _playback.CurrentTimeSeconds));
        var created = _session.AddTextLayer(preset.SampleText, resolvedStyle, startTime, preset.Name);
        _statusService.SetStatus($"Created '{created.Name}' with preset '{preset.Name}' at {_playback.Timecode}");
    }

    [RelayCommand]
    private void SetAlignment(TextHorizontalAlignment align)
    {
        if (!CanEditSelectedText)
        {
            return;
        }

        Alignment = align;
    }

    [RelayCommand]
    private void ToggleBold()
    {
        if (CanEditSelectedText)
        {
            IsBold = !IsBold;
        }
    }

    [RelayCommand]
    private void ToggleItalic()
    {
        if (CanEditSelectedText)
        {
            IsItalic = !IsItalic;
        }
    }

    [RelayCommand]
    private void PickTextColor(string? hex)
    {
        if (CanEditSelectedText && !string.IsNullOrWhiteSpace(hex))
        {
            TextColorHex = hex;
        }
    }

    [RelayCommand]
    private void PickStrokeColor(string? hex)
    {
        if (CanEditSelectedText && !string.IsNullOrWhiteSpace(hex))
        {
            StrokeColorHex = hex;
        }
    }

    [RelayCommand]
    private void PickShadowColor(string? hex)
    {
        if (CanEditSelectedText && !string.IsNullOrWhiteSpace(hex))
        {
            ShadowColorHex = hex;
        }
    }

    [RelayCommand]
    private void PickGlowColor(string? hex)
    {
        if (CanEditSelectedText && !string.IsNullOrWhiteSpace(hex))
        {
            GlowColorHex = hex;
        }
    }

    [RelayCommand]
    private void PickBackgroundColor(string? hex)
    {
        if (CanEditSelectedText && !string.IsNullOrWhiteSpace(hex))
        {
            BackgroundColorHex = hex;
        }
    }

    [RelayCommand]
    private void PickGradientStartColor(string? hex)
    {
        if (CanEditSelectedText && !string.IsNullOrWhiteSpace(hex))
        {
            GradientStartColorHex = hex;
        }
    }

    [RelayCommand]
    private void PickGradientEndColor(string? hex)
    {
        if (CanEditSelectedText && !string.IsNullOrWhiteSpace(hex))
        {
            GradientEndColorHex = hex;
        }
    }

    [RelayCommand]
    private void ResetStyle()
    {
        if (SelectedTextLayer is not { IsLocked: false } layer)
        {
            return;
        }

        var defaultStyle = TextStyle.Default with
        {
            FontFamily = _fontProvider.ResolveFontFamilyOrFallback(TextStyle.DefaultFontFamily)
        };
        _session.UpdateLayerTextStyle(layer.LayerId, defaultStyle, $"Reset Text Style ({layer.Name})");
        _statusService.SetStatus($"Reset text style on '{layer.Name}'");
    }

    private static bool IsCompleteHex(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        var raw = trimmed.StartsWith('#') ? trimmed[1..] : trimmed;
        if (raw.Length is not (6 or 8))
        {
            return false;
        }

        for (var i = 0; i < raw.Length; i++)
        {
            if (!Uri.IsHexDigit(raw[i]))
            {
                return false;
            }
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.SelectedLayerChanged -= OnSessionTextStateChanged;
        _session.LayersChanged -= OnSessionTextStateChanged;
        _session.ActiveCompositionChanged -= OnSessionTextStateChanged;
        _session.ProjectStateChanged -= OnSessionTextStateChanged;
    }

    private sealed class FallbackSystemFontProvider : ISystemFontProvider
    {
        private static readonly string[] Defaults = ["Segoe UI", "Arial", "Calibri", "Consolas", "Georgia", "Impact", "Verdana"];
        public string DefaultFontFamily => TextStyle.DefaultFontFamily;
        public IReadOnlyList<string> GetInstalledFontFamilies() => Defaults;
        public string ResolveFontFamilyOrFallback(string? requestedFamily)
            => !string.IsNullOrWhiteSpace(requestedFamily) && Defaults.Contains(requestedFamily.Trim(), StringComparer.OrdinalIgnoreCase)
                ? Defaults.First(f => string.Equals(f, requestedFamily.Trim(), StringComparison.OrdinalIgnoreCase))
                : DefaultFontFamily;
    }
}
