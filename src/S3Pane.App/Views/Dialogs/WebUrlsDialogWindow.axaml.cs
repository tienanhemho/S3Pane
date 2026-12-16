using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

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
