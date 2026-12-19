using Avalonia.Controls;
using MotionStudio.UI.ViewModels;

namespace MotionStudio.UI.Views.Panels;

public partial class CompositionViewerView : UserControl
{
    public CompositionViewerView()
    {
        InitializeComponent();

        ViewportHost.CanAcceptProjectItemId = itemId =>
            DataContext is CompositionViewerViewModel vm && vm.CanDropProjectItemById(itemId);

        ViewportHost.ContainerSizeChanged += (_, size) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.OnContainerSizeChanged(size);
            }
        };

        ViewportHost.ViewportSizeChanged += (_, size) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.OnViewportSizeChanged(size);
            }
        };

        ViewportHost.ZoomStepRequested += (_, delta) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                if (delta > 0)
                {
                    vm.ZoomInCommand.Execute(null);
                }
                else
                {
                    vm.ZoomOutCommand.Execute(null);
                }
            }
        };

        ViewportHost.ZoomAtPointRequested += (_, args) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.ZoomAtContainerPoint(args.ScaleDelta, args.ContainerCursorPoint, args.ContainerSize, args.SnapToQuarterStep);
            }
        };

        ViewportHost.PanDeltaRequested += (_, args) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                if (args.ViaSpaceHold)
                {
                    vm.DidPanDuringSpaceHold = true;
                }

                vm.PanBy(args.Delta.X, args.Delta.Y, args.ContainerSize);
            }
        };

        ViewportHost.ProjectItemDropped += (_, args) =>
        {
            try
            {
                if (DataContext is not CompositionViewerViewModel vm)
                {
                    return;
                }

                if (args.Item is not null)
                {
                    vm.DropProjectItemAtSurfacePoint(args.Item, args.SurfaceLocalPoint, args.SurfaceSize);
                }
                else if (args.ItemId.HasValue)
                {
                    vm.DropProjectItemByIdAtSurfacePoint(args.ItemId.Value, args.SurfaceLocalPoint, args.SurfaceSize);
                }
            }
            catch (Exception ex)
            {
                MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("ViewportDrop", "Exception adding dropped project item to composition.", ex);
            }
        };

        ViewportHost.ExternalFilesDropped += async (_, args) =>
        {
            try
            {
                if (DataContext is CompositionViewerViewModel vm)
                {
                    await vm.DropFilesAtSurfacePointAsync(args.FilePaths, args.SurfaceLocalPoint, args.SurfaceSize);
                }
            }
            catch (Exception ex)
            {
                MotionStudio.Media.MediaDiagnosticsLogger.Shared.LogError("ViewportDrop", "Unhandled exception during viewport file drop.", ex);
            }
        };

        ViewportHost.ViewportLayerSelected += (_, layerId) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.SelectViewportLayer(layerId);
            }
        };

        ViewportHost.ViewportLayerDragStarted += (_, layerId) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.BeginLayerDrag(layerId);
            }
        };

        ViewportHost.ViewportLayerDragUpdated += (_, args) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.UpdateLayerDrag(args.TotalSurfaceDelta, args.SurfaceSize);
            }
        };

        ViewportHost.ViewportLayerDragCompleted += (_, args) =>
        {
            if (DataContext is not CompositionViewerViewModel vm)
            {
                return;
            }

            if (args.Cancelled)
            {
                vm.CancelLayerDrag();
            }
            else
            {
                vm.EndLayerDrag();
            }
        };

        ViewportHost.ViewportLayerScaleStarted += (_, args) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.BeginLayerScale(args.LayerId, args.SurfacePoint, args.SurfaceSize);
            }
        };

        ViewportHost.ViewportLayerScaleUpdated += (_, args) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.UpdateLayerScale(args.SurfacePoint, args.SurfaceSize);
            }
        };

        ViewportHost.ViewportLayerScaleCompleted += (_, args) =>
        {
            if (DataContext is not CompositionViewerViewModel vm)
            {
                return;
            }

            if (args.Cancelled)
            {
                vm.CancelLayerScale();
            }
            else
            {
                vm.EndLayerScale();
            }
        };

        ViewportHost.ViewportCropDragStarted += (_, args) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.BeginCropHandleDrag(args.LayerId, args.Handle, args.SurfacePoint);
            }
        };

        ViewportHost.ViewportCropDragUpdated += (_, surfacePoint) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.UpdateCropHandleDrag(surfacePoint);
            }
        };

        ViewportHost.ViewportCropDragCompleted += (_, _) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.EndCropHandleDrag();
            }
        };
    }
}
