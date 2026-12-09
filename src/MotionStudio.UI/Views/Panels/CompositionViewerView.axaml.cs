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

        ViewportHost.ViewportSizeChanged += (_, size) =>
        {
            if (DataContext is CompositionViewerViewModel vm)
            {
                vm.OnViewportSizeChanged(size);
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
    }
}
