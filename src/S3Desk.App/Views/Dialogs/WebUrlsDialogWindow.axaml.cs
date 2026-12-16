using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

public partial class WebUrlsDialogWindow : Window
{
    public WebUrlsDialogWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is WebUrlsDialogViewModel vm)
            {
                _ = vm.InitializeAsync();
            }
        };
    }
}
