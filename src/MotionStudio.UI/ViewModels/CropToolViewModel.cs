using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MotionStudio.Core;
using MotionStudio.Domain;
using MotionStudio.UI.Services;

namespace MotionStudio.UI.ViewModels;

public enum CropHandleKind
{
    Move = 0,
    Left = 1,
    Right = 2,
    Top = 3,
    Bottom = 4,
    TopLeft = 5,
    TopRight = 6,
    BottomLeft = 7,
    BottomRight = 8
}

public sealed partial class CropToolViewModel : ObservableObject
{
    private readonly IProjectSessionService _session;
    private readonly IStudioStatusService _statusService;
    private bool _isSyncing;
    private bool _isToolsTabOpen;
    private Guid? _activeLayerId;

    [ObservableProperty]
    private bool _isCropModeActive;

    [ObservableProperty]
    private CropAspectPreset _selectedPreset = CropAspectPreset.Original;

    [ObservableProperty]
    private CropRect _draftCrop = CropRect.Full;

    [ObservableProperty]
    private decimal? _leftPercent = 0m;

    [ObservableProperty]
    private decimal? _topPercent = 0m;

    [ObservableProperty]
    private decimal? _rightPercent = 100m;

    [ObservableProperty]
    private decimal? _bottomPercent = 100m;

    public event EventHandler? CropOverlayChanged;

    public Layer? SelectedLayer => _session.SelectedLayer;
    public bool HasSelectedLayer => SelectedLayer is not null;
    public bool IsCropSupportedLayer => SelectedLayer?.LayerType is LayerType.Image or LayerType.Video;
    public bool IsLayerLocked => SelectedLayer?.IsLocked ?? false;
    public bool CanEditCrop => IsCropSupportedLayer && !IsLayerLocked;
    public bool ShowUnsupportedMessage => !IsCropSupportedLayer;
    public bool ShowCropOverlayOnViewer => IsCropModeActive && CanEditCrop;

    public string SelectedLayerName => SelectedLayer?.Name ?? "No Layer Selected";
    public string SelectedLayerTypeLabel => SelectedLayer?.LayerType.ToString() ?? "None";

    public bool IsOriginalSelected => SelectedPreset == CropAspectPreset.Original;
    public bool IsFreeSelected => SelectedPreset == CropAspectPreset.Free;
    public bool IsSquareSelected => SelectedPreset == CropAspectPreset.Square1x1;
    public bool Is16x9Selected => SelectedPreset == CropAspectPreset.Landscape16x9;
    public bool Is9x16Selected => SelectedPreset == CropAspectPreset.Portrait9x16;
    public bool Is4x3Selected => SelectedPreset == CropAspectPreset.Classic4x3;
    public bool Is16x10Selected => SelectedPreset == CropAspectPreset.Wide16x10;

    public bool HasUnappliedChanges => SelectedLayer is not null &&
        (!Equals(SelectedLayer.Crop, DraftCrop) || SelectedLayer.CropAspectPreset != SelectedPreset);

    public bool HasActiveCrop => DraftCrop.IsCropped || (SelectedLayer?.Crop.IsCropped ?? false);

    public string SourceDimensionsLabel
    {
        get
        {
            var (w, h) = GetSelectedLayerSourceDimensions();
            return $"{Math.Round(w):0} × {Math.Round(h):0} px";
        }
    }

    public string CroppedDimensionsLabel
    {
        get
        {
            var (w, h) = GetSelectedLayerSourceDimensions();
            var cw = Math.Max(1, Math.Round(w * DraftCrop.Width));
            var ch = Math.Max(1, Math.Round(h * DraftCrop.Height));
            return $"{cw:0} × {ch:0} px";
        }
    }

    public string ActivePresetDisplayName => SelectedPreset switch
    {
        CropAspectPreset.Original => "Original",
        CropAspectPreset.Free => "Free",
        CropAspectPreset.Square1x1 => "1:1 (4:4)",
        CropAspectPreset.Landscape16x9 => "16:9",
        CropAspectPreset.Portrait9x16 => "9:16",
        CropAspectPreset.Classic4x3 => "4:3",
        CropAspectPreset.Wide16x10 => "16:10",
        _ => "Original"
    };

    public CropToolViewModel(IProjectSessionService session, IStudioStatusService statusService)
    {
        _session = session;
        _statusService = statusService;

        _session.SelectedLayerChanged += (_, _) => UiThread.Run(() => SyncFromSelectedLayer(resetOverlayIfLayerChanged: true));
        _session.LayersChanged += (_, _) => UiThread.Run(() => SyncFromSelectedLayer(resetOverlayIfLayerChanged: false));
        _session.ActiveCompositionChanged += (_, _) => UiThread.Run(() =>
        {
            IsCropModeActive = false;
            SyncFromSelectedLayer(resetOverlayIfLayerChanged: true);
        });
        _session.ProjectStateChanged += (_, _) => UiThread.Run(() =>
        {
            IsCropModeActive = false;
            SyncFromSelectedLayer(resetOverlayIfLayerChanged: true);
        });

        SyncFromSelectedLayer(resetOverlayIfLayerChanged: true);
    }

    public (double Width, double Height) GetSelectedLayerSourceDimensions()
    {
        var layer = SelectedLayer;
        if (layer is null)
        {
            return (1920.0, 1080.0);
        }

        if (layer.MediaAssetId.HasValue)
        {
            var asset = _session.CurrentProject.FindMediaAsset(layer.MediaAssetId.Value);
            if (asset is { Width: > 0, Height: > 0 })
            {
                return (asset.Width.Value, asset.Height.Value);
            }
        }

        var comp = _session.ActiveComposition;
        return comp is { Width: > 0, Height: > 0 }
            ? (comp.Width, comp.Height)
            : (1920.0, 1080.0);
    }

    public void OnToolsTabActivated(bool isActive)
    {
        _isToolsTabOpen = isActive;
        if (isActive && CanEditCrop)
        {
            SyncFromSelectedLayer(resetOverlayIfLayerChanged: false);
            IsCropModeActive = true;
        }
        else if (!isActive && IsCropModeActive)
        {
            IsCropModeActive = false;
        }
    }

    partial void OnIsCropModeActiveChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCropOverlayOnViewer));
        CropOverlayChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedPresetChanged(CropAspectPreset value)
    {
        NotifyPresetFlags();
        OnPropertyChanged(nameof(HasUnappliedChanges));
        CropOverlayChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnDraftCropChanged(CropRect value)
    {
        SyncPercentFieldsFromDraft();
        OnPropertyChanged(nameof(CroppedDimensionsLabel));
        OnPropertyChanged(nameof(HasUnappliedChanges));
        OnPropertyChanged(nameof(HasActiveCrop));
        CropOverlayChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnLeftPercentChanged(decimal? value) => ApplyPercentInput(left: value);
    partial void OnTopPercentChanged(decimal? value) => ApplyPercentInput(top: value);
    partial void OnRightPercentChanged(decimal? value) => ApplyPercentInput(right: value);
    partial void OnBottomPercentChanged(decimal? value) => ApplyPercentInput(bottom: value);

    private void ApplyPercentInput(decimal? left = null, decimal? top = null, decimal? right = null, decimal? bottom = null)
    {
        if (_isSyncing || !CanEditCrop)
        {
            return;
        }

        var l = left.HasValue ? (double)left.Value / 100.0 : DraftCrop.Left;
        var t = top.HasValue ? (double)top.Value / 100.0 : DraftCrop.Top;
        var r = right.HasValue ? (double)right.Value / 100.0 : DraftCrop.Right;
        var b = bottom.HasValue ? (double)bottom.Value / 100.0 : DraftCrop.Bottom;

        if (r - l < CropRect.MinNormalizedSpan)
        {
            if (left.HasValue) l = Math.Max(0.0, r - CropRect.MinNormalizedSpan);
            else r = Math.Min(1.0, l + CropRect.MinNormalizedSpan);
        }

        if (b - t < CropRect.MinNormalizedSpan)
        {
            if (top.HasValue) t = Math.Max(0.0, b - CropRect.MinNormalizedSpan);
            else b = Math.Min(1.0, t + CropRect.MinNormalizedSpan);
        }

        SelectedPreset = CropAspectPreset.Free;
        DraftCrop = new CropRect(l, t, r, b).Validate();
        IsCropModeActive = true;
    }

    [RelayCommand]
    private void SelectPreset(CropAspectPreset preset)
    {
        if (!CanEditCrop)
        {
            return;
        }

        SelectedPreset = preset;

        if (preset == CropAspectPreset.Free)
        {
            IsCropModeActive = true;
            _statusService.SetStatus("Crop mode: Free aspect ratio");
            return;
        }

        var (srcW, srcH) = GetSelectedLayerSourceDimensions();
        var calculated = CropRect.CalculateForPreset(preset, srcW, srcH);
        DraftCrop = calculated;
        IsCropModeActive = true;
        _statusService.SetStatus($"Crop preset selected: {ActivePresetDisplayName} ({CroppedDimensionsLabel})");
    }

    [RelayCommand]
    private void ToggleCropMode()
    {
        if (!CanEditCrop)
        {
            return;
        }

        IsCropModeActive = !IsCropModeActive;
        _statusService.SetStatus(IsCropModeActive
            ? $"Interactive crop overlay enabled for {SelectedLayerName}"
            : "Exited crop overlay");
    }

    [RelayCommand]
    private void ApplyCrop()
    {
        var layer = SelectedLayer;
        if (layer is null || !CanEditCrop)
        {
            return;
        }

        var committed = DraftCrop.Validate();
        _session.UpdateLayerCrop(layer.LayerId, committed, SelectedPreset);
        IsCropModeActive = false;
        OnPropertyChanged(nameof(HasUnappliedChanges));
        OnPropertyChanged(nameof(HasActiveCrop));
        CropOverlayChanged?.Invoke(this, EventArgs.Empty);
        _statusService.SetStatus(committed.IsCropped
            ? $"Applied {ActivePresetDisplayName} crop to {layer.Name} ({CroppedDimensionsLabel})"
            : $"Applied Original (full frame) to {layer.Name}");
    }

    [RelayCommand]
    private void ResetCrop()
    {
        var layer = SelectedLayer;
        if (layer is null || !CanEditCrop)
        {
            return;
        }

        SelectedPreset = CropAspectPreset.Original;
        DraftCrop = CropRect.Full;
        _session.ResetLayerCrop(layer.LayerId);
        OnPropertyChanged(nameof(HasUnappliedChanges));
        OnPropertyChanged(nameof(HasActiveCrop));
        CropOverlayChanged?.Invoke(this, EventArgs.Empty);
        _statusService.SetStatus($"Reset crop for {layer.Name}");
    }

    [RelayCommand]
    private void CancelCropEdit()
    {
        IsCropModeActive = false;
        SyncFromSelectedLayer(resetOverlayIfLayerChanged: false);
        _statusService.SetStatus("Cancelled crop edits");
    }

    public void UpdateDraftFromInteractiveDrag(CropHandleKind handle, CropRect startCrop, double deltaNormX, double deltaNormY)
    {
        if (!CanEditCrop)
        {
            return;
        }

        var l = startCrop.Left;
        var t = startCrop.Top;
        var r = startCrop.Right;
        var b = startCrop.Bottom;
        var minSpan = CropRect.MinNormalizedSpan;

        if (handle == CropHandleKind.Move)
        {
            var w = r - l;
            var h = b - t;
            var nextL = Math.Clamp(l + deltaNormX, 0.0, 1.0 - w);
            var nextT = Math.Clamp(t + deltaNormY, 0.0, 1.0 - h);
            DraftCrop = new CropRect(nextL, nextT, nextL + w, nextT + h).Validate();
            return;
        }

        if (SelectedPreset == CropAspectPreset.Original)
        {
            SelectedPreset = CropAspectPreset.Free;
        }

        var lockedAspect = CropRect.GetTargetAspectRatio(SelectedPreset);
        if (!lockedAspect.HasValue)
        {
            // Free mode: move the dragged edge(s) independently while keeping opposite edges from crossing.
            switch (handle)
            {
                case CropHandleKind.Left:
                    l = Math.Clamp(startCrop.Left + deltaNormX, 0.0, startCrop.Right - minSpan);
                    break;
                case CropHandleKind.Right:
                    r = Math.Clamp(startCrop.Right + deltaNormX, startCrop.Left + minSpan, 1.0);
                    break;
                case CropHandleKind.Top:
                    t = Math.Clamp(startCrop.Top + deltaNormY, 0.0, startCrop.Bottom - minSpan);
                    break;
                case CropHandleKind.Bottom:
                    b = Math.Clamp(startCrop.Bottom + deltaNormY, startCrop.Top + minSpan, 1.0);
                    break;
                case CropHandleKind.TopLeft:
                    l = Math.Clamp(startCrop.Left + deltaNormX, 0.0, startCrop.Right - minSpan);
                    t = Math.Clamp(startCrop.Top + deltaNormY, 0.0, startCrop.Bottom - minSpan);
                    break;
                case CropHandleKind.TopRight:
                    r = Math.Clamp(startCrop.Right + deltaNormX, startCrop.Left + minSpan, 1.0);
                    t = Math.Clamp(startCrop.Top + deltaNormY, 0.0, startCrop.Bottom - minSpan);
                    break;
                case CropHandleKind.BottomLeft:
                    l = Math.Clamp(startCrop.Left + deltaNormX, 0.0, startCrop.Right - minSpan);
                    b = Math.Clamp(startCrop.Bottom + deltaNormY, startCrop.Top + minSpan, 1.0);
                    break;
                case CropHandleKind.BottomRight:
                    r = Math.Clamp(startCrop.Right + deltaNormX, startCrop.Left + minSpan, 1.0);
                    b = Math.Clamp(startCrop.Bottom + deltaNormY, startCrop.Top + minSpan, 1.0);
                    break;
            }

            DraftCrop = new CropRect(l, t, r, b).Validate();
            return;
        }

        // Fixed Aspect Ratio preset mode:
        // Normalized ratio: (normW / normH) = lockedAspect / srcAspect
        var (srcW, srcH) = GetSelectedLayerSourceDimensions();
        var srcAspect = srcW / Math.Max(1.0, srcH);
        var normAspect = Math.Max(0.01, lockedAspect.Value / Math.Max(0.01, srcAspect));

        var minW = Math.Max(minSpan, minSpan * normAspect);
        var minH = Math.Max(minSpan, minSpan / normAspect);
        var maxGlobalW = Math.Min(1.0, 1.0 * normAspect);
        var maxGlobalH = Math.Min(1.0, 1.0 / normAspect);

        switch (handle)
        {
            case CropHandleKind.Left:
            case CropHandleKind.Right:
            {
                var desiredW = handle == CropHandleKind.Left
                    ? startCrop.Right - (startCrop.Left + deltaNormX)
                    : (startCrop.Right + deltaNormX) - startCrop.Left;

                var maxHorizW = handle == CropHandleKind.Left ? startCrop.Right : (1.0 - startCrop.Left);
                var maxW = Math.Max(minW, Math.Min(maxHorizW, maxGlobalW));
                var w = Math.Clamp(desiredW, minW, maxW);
                var h = w / normAspect;

                if (handle == CropHandleKind.Left)
                {
                    l = Math.Max(0.0, startCrop.Right - w);
                    r = startCrop.Right;
                }
                else
                {
                    l = startCrop.Left;
                    r = Math.Min(1.0, startCrop.Left + w);
                }

                // Adjust vertical edges proportionally around center, shifting cleanly within [0..1] if touching a border.
                var midY = (startCrop.Top + startCrop.Bottom) * 0.5;
                var nextT = midY - (h * 0.5);
                var nextB = midY + (h * 0.5);
                if (nextT < 0.0)
                {
                    nextT = 0.0;
                    nextB = Math.Min(1.0, h);
                }
                else if (nextB > 1.0)
                {
                    nextB = 1.0;
                    nextT = Math.Max(0.0, 1.0 - h);
                }

                t = nextT;
                b = nextB;
                break;
            }

            case CropHandleKind.Top:
            case CropHandleKind.Bottom:
            {
                var desiredH = handle == CropHandleKind.Top
                    ? startCrop.Bottom - (startCrop.Top + deltaNormY)
                    : (startCrop.Bottom + deltaNormY) - startCrop.Top;

                var maxVertH = handle == CropHandleKind.Top ? startCrop.Bottom : (1.0 - startCrop.Top);
                var maxH = Math.Max(minH, Math.Min(maxVertH, maxGlobalH));
                var h = Math.Clamp(desiredH, minH, maxH);
                var w = h * normAspect;

                if (handle == CropHandleKind.Top)
                {
                    t = Math.Max(0.0, startCrop.Bottom - h);
                    b = startCrop.Bottom;
                }
                else
                {
                    t = startCrop.Top;
                    b = Math.Min(1.0, startCrop.Top + h);
                }

                // Adjust horizontal edges proportionally around center, shifting cleanly within [0..1] if touching a border.
                var midX = (startCrop.Left + startCrop.Right) * 0.5;
                var nextL = midX - (w * 0.5);
                var nextR = midX + (w * 0.5);
                if (nextL < 0.0)
                {
                    nextL = 0.0;
                    nextR = Math.Min(1.0, w);
                }
                else if (nextR > 1.0)
                {
                    nextR = 1.0;
                    nextL = Math.Max(0.0, 1.0 - w);
                }

                l = nextL;
                r = nextR;
                break;
            }

            case CropHandleKind.TopLeft:
            case CropHandleKind.TopRight:
            case CropHandleKind.BottomLeft:
            case CropHandleKind.BottomRight:
            {
                var isLeft = handle is CropHandleKind.TopLeft or CropHandleKind.BottomLeft;
                var isTop = handle is CropHandleKind.TopLeft or CropHandleKind.TopRight;

                var candWFromX = isLeft
                    ? startCrop.Right - (startCrop.Left + deltaNormX)
                    : (startCrop.Right + deltaNormX) - startCrop.Left;
                var candHFromY = isTop
                    ? startCrop.Bottom - (startCrop.Top + deltaNormY)
                    : (startCrop.Bottom + deltaNormY) - startCrop.Top;

                var desiredW = Math.Abs(deltaNormX) >= Math.Abs(deltaNormY) * normAspect
                    ? candWFromX
                    : candHFromY * normAspect;

                var maxHorizW = isLeft ? startCrop.Right : (1.0 - startCrop.Left);
                var maxVertH = isTop ? startCrop.Bottom : (1.0 - startCrop.Top);
                var maxW = Math.Max(minW, Math.Min(maxHorizW, maxVertH * normAspect));

                var w = Math.Clamp(desiredW, minW, maxW);
                var h = w / normAspect;

                if (isLeft)
                {
                    l = Math.Max(0.0, startCrop.Right - w);
                    r = startCrop.Right;
                }
                else
                {
                    l = startCrop.Left;
                    r = Math.Min(1.0, startCrop.Left + w);
                }

                if (isTop)
                {
                    t = Math.Max(0.0, startCrop.Bottom - h);
                    b = startCrop.Bottom;
                }
                else
                {
                    t = startCrop.Top;
                    b = Math.Min(1.0, startCrop.Top + h);
                }

                break;
            }
        }

        DraftCrop = new CropRect(l, t, r, b).Validate();
    }

    private void SyncFromSelectedLayer(bool resetOverlayIfLayerChanged)
    {
        var layer = SelectedLayer;
        var layerChanged = _activeLayerId != layer?.LayerId;
        if (resetOverlayIfLayerChanged || layer is null)
        {
            _activeLayerId = layer?.LayerId;
        }

        if (!CanEditCrop)
        {
            IsCropModeActive = false;
        }
        else if (resetOverlayIfLayerChanged && layerChanged && !_isToolsTabOpen)
        {
            IsCropModeActive = false;
        }

        _isSyncing = true;
        try
        {
            if (layer is not null && layer.LayerType is LayerType.Image or LayerType.Video)
            {
                SelectedPreset = layer.CropAspectPreset;
                DraftCrop = layer.Crop with { };
            }
            else
            {
                SelectedPreset = CropAspectPreset.Original;
                DraftCrop = CropRect.Full;
            }
            SyncPercentFieldsFromDraft();
        }
        finally
        {
            _isSyncing = false;
        }

        OnPropertyChanged(nameof(SelectedLayer));
        OnPropertyChanged(nameof(HasSelectedLayer));
        OnPropertyChanged(nameof(IsCropSupportedLayer));
        OnPropertyChanged(nameof(IsLayerLocked));
        OnPropertyChanged(nameof(CanEditCrop));
        OnPropertyChanged(nameof(ShowUnsupportedMessage));
        OnPropertyChanged(nameof(ShowCropOverlayOnViewer));
        OnPropertyChanged(nameof(SelectedLayerName));
        OnPropertyChanged(nameof(SelectedLayerTypeLabel));
        OnPropertyChanged(nameof(SourceDimensionsLabel));
        OnPropertyChanged(nameof(CroppedDimensionsLabel));
        OnPropertyChanged(nameof(HasUnappliedChanges));
        OnPropertyChanged(nameof(HasActiveCrop));
        NotifyPresetFlags();
        CropOverlayChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SyncPercentFieldsFromDraft()
    {
        _isSyncing = true;
        try
        {
            LeftPercent = Math.Round((decimal)(DraftCrop.Left * 100.0), 1);
            TopPercent = Math.Round((decimal)(DraftCrop.Top * 100.0), 1);
            RightPercent = Math.Round((decimal)(DraftCrop.Right * 100.0), 1);
            BottomPercent = Math.Round((decimal)(DraftCrop.Bottom * 100.0), 1);
        }
        finally
        {
            _isSyncing = false;
        }
    }

    [RelayCommand]
    private void AddShapeLayer()
    {
        if (_session.ActiveComposition is null)
        {
            return;
        }

        var layer = _session.AddLayer(LayerType.Shape);
        _statusService.SetStatus($"Added Shape layer: {layer.Name}");
    }

    [RelayCommand]
    private void AddSolidLayer()
    {
        if (_session.ActiveComposition is null)
        {
            return;
        }

        var layer = _session.AddLayer(LayerType.Solid);
        _statusService.SetStatus($"Added Solid layer: {layer.Name}");
    }

    private void NotifyPresetFlags()
    {
        OnPropertyChanged(nameof(IsOriginalSelected));
        OnPropertyChanged(nameof(IsFreeSelected));
        OnPropertyChanged(nameof(IsSquareSelected));
        OnPropertyChanged(nameof(Is16x9Selected));
        OnPropertyChanged(nameof(Is9x16Selected));
        OnPropertyChanged(nameof(Is4x3Selected));
        OnPropertyChanged(nameof(Is16x10Selected));
        OnPropertyChanged(nameof(ActivePresetDisplayName));
    }
}
