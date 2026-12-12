using Avalonia;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MotionStudio.Domain;

namespace MotionStudio.UI.Models;

public sealed partial class ViewportLayerItem : ObservableObject
{
    public required Guid LayerId { get; init; }
    public required LayerType LayerType { get; init; }

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _displayText = string.Empty;

    [ObservableProperty]
    private string _labelColorHex = "#3D8BFF";

    [ObservableProperty]
    private double _canvasLeftPx;

    [ObservableProperty]
    private double _canvasTopPx;

    [ObservableProperty]
    private double _displayWidthPx;

    [ObservableProperty]
    private double _displayHeightPx;

    [ObservableProperty]
    private double _rotation;

    [ObservableProperty]
    private double _opacityNormalized = 1.0;

    [ObservableProperty]
    private bool _isLocked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewBitmap))]
    [NotifyPropertyChangedFor(nameof(ShowFallbackCard))]
    private Bitmap? _previewBitmap;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPreviewBitmap))]
    [NotifyPropertyChangedFor(nameof(ShowFallbackCard))]
    private bool _isMissingMedia;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSelectionBox))]
    private bool _isSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSelectionBox))]
    private bool _showCropOverlay;

    [ObservableProperty]
    private double _cropLeftPx;

    [ObservableProperty]
    private double _cropTopPx;

    [ObservableProperty]
    private double _cropWidthPx;

    [ObservableProperty]
    private double _cropHeightPx;

    [ObservableProperty]
    private double _cropRightMaskLeftPx;

    [ObservableProperty]
    private double _cropRightMaskWidthPx;

    [ObservableProperty]
    private double _cropBottomMaskTopPx;

    [ObservableProperty]
    private double _cropBottomMaskHeightPx;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCpuPreview))]
    private bool _isGpuRendered;

    public bool ShowSelectionBox => IsSelected && !ShowCropOverlay;

    public bool ShowCpuPreview => !IsGpuRendered;
    public bool IsTextLayer => LayerType == LayerType.Text;
    public bool IsShapeLayer => LayerType == LayerType.Shape;
    public bool HasPreviewBitmap => PreviewBitmap is not null && !IsMissingMedia;
    public bool ShowFallbackCard => !IsTextLayer && !HasPreviewBitmap;
    public double CornerRadiusPx => IsShapeLayer ? 8.0 : 2.0;
    public CornerRadius CardCornerRadius => new(CornerRadiusPx);
}
