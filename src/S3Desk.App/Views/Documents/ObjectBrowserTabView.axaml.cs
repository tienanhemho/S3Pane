using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Documents;

public partial class ObjectBrowserTabView : UserControl
{
    public ObjectBrowserTabView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(PointerPressedEvent, OnAnyInteraction, handledEventsToo: true);
        GotFocus += OnAnyInteraction;
    }

    private void OnAnyInteraction(object? sender, EventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm)
        {
            vm.NotifyFocused();
        }
    }

    private void OnTabKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ObjectBrowserTabViewModel vm)
        {
            return;
        }

        if (e.Source is TextBox)
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            switch (e.Key)
            {
                case Key.D1:
                    vm.SetDetailsView();
                    e.Handled = true;
                    return;
                case Key.D2:
                    vm.SetMediumGridView();
                    e.Handled = true;
                    return;
                case Key.D3:
                    vm.SetLargeGridView();
                    e.Handled = true;
                    return;
                case Key.D4:
                    vm.SetGalleryView();
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.Space && vm.QuickLookSelectedCommand.CanExecute(null))
        {
            vm.QuickLookSelectedCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && vm.SelectedRow is { } row)
        {
            _ = vm.ActivateRowAsync(row);
            e.Handled = true;
        }
        else if (e.Key == Key.F2 && vm.HasSelection)
        {
            vm.RenameSelectedCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Back && vm.CanNavigateUp)
        {
            vm.NavigateUpCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && vm.HasSelection)
        {
            vm.DeleteSelectedCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnUriKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is ObjectBrowserTabViewModel vm)
        {
            vm.NavigateToUriCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is ObjectBrowserTabViewModel vm && !string.IsNullOrWhiteSpace(vm.FilterText))
        {
            vm.SearchServerPrefixCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not ObjectBrowserTabViewModel vm || vm.SelectedRow is not { } row)
        {
            return;
        }

        // Ignore double-taps on column headers, scrollbars, buttons, splitters, or empty whitespace
        if (e.Source is Visual visual)
        {
            if (visual is Button or ScrollBar or Thumb ||
                visual.FindAncestorOfType<Button>() is not null ||
                visual.FindAncestorOfType<ScrollBar>() is not null ||
                visual.FindAncestorOfType<TreeDataGridColumnHeader>() is not null)
            {
                return;
            }

            var isDataItem =
                visual.FindAncestorOfType<TreeDataGridRow>() is not null ||
                visual.FindAncestorOfType<ListBoxItem>() is not null;
            if (!isDataItem)
            {
                return;
            }
        }

        _ = vm.ActivateRowAsync(row);
        e.Handled = true;
    }

    // Virtualized Row-Grouped Grid: O(visible) container lifecycle hooks
    private void OnVirtualizedGridSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm && e.NewSize.Width > 0)
        {
            vm.UpdateGridViewportWidth(e.NewSize.Width);
        }
    }

    private void OnGridRowContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm && e.Container.DataContext is ObjectGridRowGroup group)
        {
            foreach (var row in group.Items)
            {
                vm.RequestThumbnail(row);
            }
        }
    }

    private void OnGridRowContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm && e.Container.DataContext is ObjectGridRowGroup group)
        {
            foreach (var row in group.Items)
            {
                vm.ReleaseThumbnail(row);
            }
        }
    }

    private void OnGridCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: ObjectRowViewModel row } &&
            DataContext is ObjectBrowserTabViewModel vm)
        {
            vm.SelectedRow = row;
            vm.NotifyFocused();
        }
    }

    private void OnGridCardDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: ObjectRowViewModel row } &&
            DataContext is ObjectBrowserTabViewModel vm)
        {
            vm.SelectedRow = row;
            _ = vm.ActivateRowAsync(row);
            e.Handled = true;
        }
    }

    // Virtualized Gallery Filmstrip container lifecycle hooks
    private void OnFilmstripContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm && e.Container.DataContext is ObjectRowViewModel row)
        {
            vm.RequestThumbnail(row);
        }
    }

    private void OnFilmstripContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm && e.Container.DataContext is ObjectRowViewModel row)
        {
            vm.ReleaseThumbnail(row);
        }
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is { Length: > 0 })
        {
            e.DragEffects = DragDropEffects.Copy;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }

        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not ObjectBrowserTabViewModel vm)
        {
            return;
        }

        var files = e.DataTransfer.TryGetFiles();
        if (files is null || files.Length == 0)
        {
            return;
        }

        var localPaths = files
            .Select(item => item.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        if (localPaths.Count > 0)
        {
            vm.EnqueueLocalPathsUpload(localPaths);
        }

        e.Handled = true;
    }
}
