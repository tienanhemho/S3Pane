using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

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
