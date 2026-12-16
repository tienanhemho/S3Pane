using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Tools;

public partial class AccountExplorerView : UserControl
{
    public AccountExplorerView()
    {
        InitializeComponent();
    }

    private void OnAccountPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: AccountNodeViewModel account } &&
            DataContext is AccountExplorerToolViewModel vm)
        {
            vm.SelectedAccount = account;
        }
    }

    private void OnAccountHeaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsFromButton(e.Source))
        {
            return;
        }

        if (sender is Control { DataContext: AccountNodeViewModel account } &&
            DataContext is AccountExplorerToolViewModel vm &&
            !account.IsConnected &&
            !account.IsBusy)
        {
            vm.SelectedAccount = account;
            vm.ConnectAccountCommand.Execute(account);
            e.Handled = true;
        }
    }

    private void OnBucketPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: BucketNodeViewModel bucket } ||
            DataContext is not AccountExplorerToolViewModel vm)
        {
            return;
        }

        vm.SelectedAccount = bucket.Account;
        vm.SelectedBucket = bucket;

        // Ignore clicks originating from inline action buttons (L / R / Unhide) inside the bucket row
        if (IsFromButton(e.Source))
        {
            return;
        }

        var properties = e.GetCurrentPoint(this).Properties;

        // Right-click selects the bucket and lets ContextMenu open without switching tabs
        if (properties.IsRightButtonPressed)
        {
            return;
        }

        // Middle-click opens/focuses directly in the Right Split Pane (side-by-side)
        if (properties.IsMiddleButtonPressed)
        {
            vm.OpenBucketRightCommand.Execute(bucket);
            e.Handled = true;
            return;
        }

        // Single left-click immediately focuses an existing tab or opens the bucket in the active pane;
        // Ctrl+Click opens/focuses in the Right Split Pane. Ignore ClickCount > 1 to avoid double-triggering.
        if (properties.IsLeftButtonPressed && e.ClickCount == 1)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                vm.OpenBucketRightCommand.Execute(bucket);
            }
            else
            {
                vm.ActivateBucketCommand.Execute(bucket);
            }

            e.Handled = true;
        }
    }

    private static bool IsFromButton(object? source) =>
        source is Visual visual &&
        (visual is Button || visual.FindAncestorOfType<Button>() is not null);
}
