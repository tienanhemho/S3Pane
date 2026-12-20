using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

public partial class S3FolderPickerWindow : Window
{
    public S3FolderPickerWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is S3FolderPickerViewModel vm)
            {
                vm.OnWindowOpened();
            }
        };
        Closed += (_, _) =>
        {
            if (DataContext is S3FolderPickerViewModel vm)
            {
                vm.Dispose();
            }
        };
    }

    private void OnFolderListDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not S3FolderPickerViewModel vm || vm.SelectedFolder is null)
        {
            return;
        }

        if (e.Source is Visual visual && visual.FindAncestorOfType<ListBoxItem>() is null)
        {
            return;
        }

        _ = vm.EnterFolderAsync(vm.SelectedFolder);
        e.Handled = true;
    }
}
