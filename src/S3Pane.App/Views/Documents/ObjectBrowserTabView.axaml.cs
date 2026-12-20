using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using S3Pane.App.ViewModels;
using S3Pane.Core.Utilities;

namespace S3Pane.App.Views.Documents;

public partial class ObjectBrowserTabView : UserControl
{
    private const double DragStartThresholdPx = 6.0;

    private static readonly DataFormat<string> S3DragTransferFormat =
        DataFormat.CreateStringApplicationFormat("s3pane.drag-transfer");

    private static readonly ConcurrentDictionary<string, S3DragTransferPayload> ActiveDragPayloads =
        new(StringComparer.Ordinal);

    private sealed record S3DragTransferPayload(
        ObjectBrowserTabViewModel SourceTab,
        IReadOnlyList<ObjectRowViewModel> Rows);

    private Point _dragStartPoint;
    private PointerPressedEventArgs? _dragStartArgs;
    private ObjectRowViewModel? _dragStartRow;
    private ObjectRowViewModel? _pendingSingleSelectOnRelease;
    private bool _isDragging;

    public ObjectBrowserTabView()
    {
        InitializeComponent();
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(PointerPressedEvent, OnAnyInteraction, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnPointerPressedForDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnPointerMovedForDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPointerReleasedForDrag, RoutingStrategies.Bubble, handledEventsToo: true);
        PointerCaptureLost += (_, _) => ClearPendingDrag();
        GotFocus += OnAnyInteraction;
        SizeChanged += OnTabSizeChanged;
        DataContextChanged += (_, _) => UpdateToolbarWidthFromBounds();
    }

    private void OnTabSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm && e.NewSize.Width > 0)
        {
            vm.UpdateToolbarViewportWidth(e.NewSize.Width);
        }
    }

    private void UpdateToolbarWidthFromBounds()
    {
        if (DataContext is ObjectBrowserTabViewModel vm && Bounds.Width > 0)
        {
            vm.UpdateToolbarViewportWidth(Bounds.Width);
        }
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
                case Key.A:
                    vm.SelectAllDisplayed();
                    e.Handled = true;
                    return;
            }
        }

        if (e.Key == Key.Escape && vm.HasSelection)
        {
            vm.ClearSelection();
            e.Handled = true;
        }
        else if (e.Key == Key.Space && vm.QuickLookSelectedCommand.CanExecute(null))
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

    private void OnGridCardCheckPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: ObjectRowViewModel row } &&
            DataContext is ObjectBrowserTabViewModel vm &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _pendingSingleSelectOnRelease = null;
            ClearPendingDrag();
            vm.SelectGridCard(row, toggleModifier: true, rangeModifier: false);
            vm.NotifyFocused();
            e.Handled = true;
        }
    }

    private void OnGridCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: ObjectRowViewModel row } ||
            DataContext is not ObjectBrowserTabViewModel vm)
        {
            return;
        }

        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsRightButtonPressed)
        {
            _pendingSingleSelectOnRelease = null;
            vm.SelectGridCard(row, toggleModifier: false, rangeModifier: false, preserveIfAlreadySelected: true);
            vm.NotifyFocused();
            return;
        }

        if (props.IsLeftButtonPressed)
        {
            var toggle = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
            var range = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var deferred = vm.SelectGridCard(row, toggleModifier: toggle, rangeModifier: range, preserveIfAlreadySelected: true);
            _pendingSingleSelectOnRelease = deferred ? row : null;
            vm.NotifyFocused();
        }
    }

    private void OnGridBackgroundPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not ObjectBrowserTabViewModel vm)
        {
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            TryFindRowFromVisual(e.Source) is null &&
            !IsNonDraggableControl(e.Source))
        {
            _pendingSingleSelectOnRelease = null;
            vm.ClearSelection();
            vm.NotifyFocused();
        }
    }

    private void OnGridCardDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsNonDraggableControl(e.Source))
        {
            return;
        }

        if (sender is Control { DataContext: ObjectRowViewModel row } &&
            DataContext is ObjectBrowserTabViewModel vm)
        {
            _pendingSingleSelectOnRelease = null;
            vm.SelectGridCard(row, toggleModifier: false, rangeModifier: false);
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

    // Cross-Pane & Subfolder S3 Drag Initiation (6px threshold so click/double-click stay unaffected)
    private void OnPointerPressedForDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_isDragging)
        {
            return;
        }

        if (e.ClickCount != 1 ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed ||
            IsNonDraggableControl(e.Source))
        {
            ClearPendingDrag();
            return;
        }

        var row = TryFindRowFromVisual(e.Source);
        if (row is null)
        {
            ClearPendingDrag();
            return;
        }

        _dragStartPoint = e.GetPosition(this);
        _dragStartArgs = e;
        _dragStartRow = row;
    }

    private async void OnPointerMovedForDrag(object? sender, PointerEventArgs e)
    {
        if (_isDragging || _dragStartArgs is null || _dragStartRow is null || DataContext is not ObjectBrowserTabViewModel vm)
        {
            return;
        }

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            ClearPendingDrag();
            return;
        }

        var delta = e.GetPosition(this) - _dragStartPoint;
        if (Math.Abs(delta.X) < DragStartThresholdPx && Math.Abs(delta.Y) < DragStartThresholdPx)
        {
            return;
        }

        var pressArgs = _dragStartArgs;
        var initiatorRow = _dragStartRow;
        _pendingSingleSelectOnRelease = null;
        ClearPendingDrag();

        var selected = vm.GetSelectedRows();
        IReadOnlyList<ObjectRowViewModel> rowsToDrag = selected.Any(r =>
            ReferenceEquals(r, initiatorRow) ||
            r.Item.Key.Equals(initiatorRow.Item.Key, StringComparison.Ordinal))
            ? selected.ToList()
            : [initiatorRow];

        var token = Guid.NewGuid().ToString("N");
        ActiveDragPayloads[token] = new S3DragTransferPayload(vm, rowsToDrag);

        var dataTransfer = new DataTransfer();
        dataTransfer.Add(DataTransferItem.Create(S3DragTransferFormat, token));

        _isDragging = true;
        try
        {
            await DragDrop.DoDragDropAsync(pressArgs, dataTransfer, DragDropEffects.Copy | DragDropEffects.Move);
        }
        catch
        {
            // Ignore platform drag-cancel errors
        }
        finally
        {
            ActiveDragPayloads.TryRemove(token, out _);
            _isDragging = false;
            vm.IsDragDropTargetActive = false;
        }
    }

    private void OnPointerReleasedForDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isDragging &&
            _pendingSingleSelectOnRelease is { } deferredRow &&
            DataContext is ObjectBrowserTabViewModel vm)
        {
            vm.SelectGridCard(deferredRow, toggleModifier: false, rangeModifier: false, preserveIfAlreadySelected: false);
        }

        _pendingSingleSelectOnRelease = null;
        ClearPendingDrag();
    }

    private void ClearPendingDrag()
    {
        _dragStartArgs = null;
        _dragStartRow = null;
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (DataContext is not ObjectBrowserTabViewModel vm)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (TryGetActiveS3Payload(e.DataTransfer, out var payload))
        {
            var targetPrefix = ResolveDropTargetPrefix(e.Source, vm.CurrentPrefix);
            if (vm.CanAcceptDroppedRows(payload.SourceTab, payload.Rows, targetPrefix))
            {
                var isMove = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                e.DragEffects = isMove ? DragDropEffects.Move : DragDropEffects.Copy;
                var srcLocal = payload.SourceTab.IsLocalTab;
                var dstLocal = vm.IsLocalTab;
                var verb = (srcLocal, dstLocal, isMove) switch
                {
                    (true, false, false) => "⬆ Drop to Upload",
                    (true, false, true) => "✂ Drop to Upload & Move",
                    (false, true, false) => "⬇ Drop to Download",
                    (false, true, true) => "✂ Drop to Download & Move",
                    (_, _, true) => "✂ Drop to Move",
                    _ => "⬇ Drop to Copy"
                };
                var hint = isMove ? string.Empty : "  (hold Shift to Move)";
                var targetDisplay = LocalFileSystemPathHelper.FormatLocationUri(vm.Account, vm.BucketName, targetPrefix);
                vm.DragDropOverlayText = $"{verb} {payload.Rows.Count} item(s) → {targetDisplay}{hint}";
                vm.IsDragDropTargetActive = true;
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
                vm.IsDragDropTargetActive = false;
            }

            e.Handled = true;
            return;
        }

        if (e.DataTransfer.TryGetFiles() is { Length: > 0 } localFiles)
        {
            var targetPrefix = ResolveDropTargetPrefix(e.Source, vm.CurrentPrefix);
            e.DragEffects = DragDropEffects.Copy;
            var targetDisplay = LocalFileSystemPathHelper.FormatLocationUri(vm.Account, vm.BucketName, targetPrefix);
            vm.DragDropOverlayText = vm.IsLocalTab
                ? $"⬇ Drop {localFiles.Length} local item(s) to Copy → {targetDisplay}"
                : $"⬆ Drop {localFiles.Length} local item(s) to Upload → {targetDisplay}";
            vm.IsDragDropTargetActive = true;
            e.Handled = true;
            return;
        }

        e.DragEffects = DragDropEffects.None;
        vm.IsDragDropTargetActive = false;
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (DataContext is ObjectBrowserTabViewModel vm)
        {
            vm.IsDragDropTargetActive = false;
        }
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not ObjectBrowserTabViewModel vm)
        {
            return;
        }

        vm.IsDragDropTargetActive = false;

        if (TryGetActiveS3Payload(e.DataTransfer, out var payload))
        {
            var targetPrefix = ResolveDropTargetPrefix(e.Source, vm.CurrentPrefix);
            if (vm.CanAcceptDroppedRows(payload.SourceTab, payload.Rows, targetPrefix))
            {
                var isMove = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
                e.DragEffects = isMove ? DragDropEffects.Move : DragDropEffects.Copy;
                _ = payload.SourceTab.TransferRowsToTargetAsync(payload.Rows, vm, targetPrefix, move: isMove);
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
            }

            e.Handled = true;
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
            var targetPrefix = ResolveDropTargetPrefix(e.Source, vm.CurrentPrefix);
            vm.EnqueueLocalPathsUpload(localPaths, targetPrefix);
        }

        e.Handled = true;
    }

    private static bool TryGetActiveS3Payload(
        IDataTransfer dataTransfer,
        [NotNullWhen(true)] out S3DragTransferPayload? payload)
    {
        if (dataTransfer.TryGetValue(S3DragTransferFormat) is string token &&
            ActiveDragPayloads.TryGetValue(token, out var found))
        {
            payload = found;
            return true;
        }

        payload = null;
        return false;
    }

    private string ResolveDropTargetPrefix(object? source, string fallbackPrefix)
    {
        var row = TryFindRowFromVisual(source);
        return row is { IsPrefix: true } ? row.Item.Key : fallbackPrefix;
    }

    private ObjectRowViewModel? TryFindRowFromVisual(object? source)
    {
        for (var current = source as Visual; current is not null && !ReferenceEquals(current, this); current = current.GetVisualParent())
        {
            if (current is Control { DataContext: ObjectRowViewModel row })
            {
                return row;
            }
        }

        return null;
    }

    private bool IsNonDraggableControl(object? source)
    {
        for (var current = source as Visual; current is not null && !ReferenceEquals(current, this); current = current.GetVisualParent())
        {
            if (current is Button or ToggleButton or TextBox or ScrollBar or Thumb or TreeDataGridColumnHeader or ComboBox or MenuItem ||
                (current is Border border && border.Classes.Contains("card-select-check")))
            {
                return true;
            }
        }

        return false;
    }
}
