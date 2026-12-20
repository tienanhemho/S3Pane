using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

public partial class ObjectLockDialogWindow : Window
{
    public ObjectLockDialogWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is ObjectLockDialogViewModel vm)
            {
                _ = vm.InitializeAsync();
            }
        };
    }
}
