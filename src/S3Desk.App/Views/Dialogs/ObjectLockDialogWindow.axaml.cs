using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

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
