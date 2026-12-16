using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Tools;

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

    private void OnBucketPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: BucketNodeViewModel bucket } &&
            DataContext is AccountExplorerToolViewModel vm)
        {
            vm.SelectedAccount = bucket.Account;
            vm.SelectedBucket = bucket;
        }
    }

    private void OnBucketDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Ignore double-taps originating from inline action buttons inside the bucket row
        if (e.Source is Visual visual &&
            (visual is Button || visual.FindAncestorOfType<Button>() is not null))
        {
            return;
        }

        if (sender is Control { DataContext: BucketNodeViewModel bucket } &&
            DataContext is AccountExplorerToolViewModel vm)
        {
            vm.SelectedAccount = bucket.Account;
            vm.SelectedBucket = bucket;
            vm.OpenBucketLeftCommand.Execute(bucket);
            e.Handled = true;
        }
    }
}
