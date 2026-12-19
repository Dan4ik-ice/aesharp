using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using MotionStudio.Domain;

namespace MotionStudio.UI.Models;

public sealed partial class ViewportLayerItem : ObservableObject
{
    public required Guid LayerId { get; init; }
    public required LayerType LayerType { get; init; }
    public Guid TextureKeyId { get; set; }

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _displayText = string.Empty;

    [ObservableProperty]
    private string _labelColorHex = "#3D8BFF";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleCanvasLeftPx))]
    private double _canvasLeftPx;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleCanvasTopPx))]
    private double _canvasTopPx;

    [ObservableProperty]
    private double _displayWidthPx;

    [ObservableProperty]
    private double _displayHeightPx;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleCanvasLeftPx))]
    private double _selectionLeftPx;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleCanvasTopPx))]
    private double _selectionTopPx;

    [ObservableProperty]
    private double _selectionWidthPx;

    [ObservableProperty]
    private double _selectionHeightPx;

    [ObservableProperty]
    private Geometry? _visibleCropClip;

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

    public double VisibleCanvasLeftPx => CanvasLeftPx + SelectionLeftPx;
    public double VisibleCanvasTopPx => CanvasTopPx + SelectionTopPx;

    public bool ShowCpuPreview => !IsGpuRendered;
    public bool IsTextLayer => LayerType == LayerType.Text;
    public bool IsShapeLayer => LayerType == LayerType.Shape;
    public bool HasPreviewBitmap => PreviewBitmap is not null && !IsMissingMedia;
    public bool ShowFallbackCard => !IsTextLayer && !HasPreviewBitmap;
    public double CornerRadiusPx => IsShapeLayer ? 8.0 : 2.0;
    public CornerRadius CardCornerRadius => new(CornerRadiusPx);

    /// <summary>
    /// Hit-tests a surface-space point against the layer's visible (cropped and rotated) bounds.
    /// </summary>
    public bool HitTestVisibleBounds(Point surfacePoint)
    {
        if (DisplayWidthPx <= 0.0 || DisplayHeightPx <= 0.0 || SelectionWidthPx <= 0.0 || SelectionHeightPx <= 0.0)
        {
            return false;
        }

        // Pivot of RotateTransform is the center of the uncropped DisplayWidthPx x DisplayHeightPx box.
        var pivotX = CanvasLeftPx + (DisplayWidthPx * 0.5);
        var pivotY = CanvasTopPx + (DisplayHeightPx * 0.5);
        var dx = surfacePoint.X - pivotX;
        var dy = surfacePoint.Y - pivotY;

        if (Math.Abs(Rotation) > 0.0001)
        {
            var rad = -(Rotation * Math.PI / 180.0);
            var c = Math.Cos(rad);
            var s = Math.Sin(rad);
            var rx = dx * c - dy * s;
            var ry = dx * s + dy * c;
            dx = rx;
            dy = ry;
        }

        var localX = dx + (DisplayWidthPx * 0.5);
        var localY = dy + (DisplayHeightPx * 0.5);

        return localX >= SelectionLeftPx &&
               localX <= SelectionLeftPx + SelectionWidthPx &&
               localY >= SelectionTopPx &&
               localY <= SelectionTopPx + SelectionHeightPx;
    }
}
