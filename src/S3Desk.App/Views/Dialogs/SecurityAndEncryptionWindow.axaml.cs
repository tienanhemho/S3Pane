using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

public partial class SecurityAndEncryptionWindow : Window
{
    public SecurityAndEncryptionWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is SecurityAndEncryptionViewModel vm)
            {
                _ = vm.InitializeAsync();
            }
        };
    }
}
