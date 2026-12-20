using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

public partial class CloudFrontManagerWindow : Window
{
    public CloudFrontManagerWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is CloudFrontManagerViewModel vm)
            {
                _ = vm.LoadDistributionsAsync();
            }
        };
        Closed += (_, _) =>
        {
            if (DataContext is CloudFrontManagerViewModel vm)
            {
                vm.Dispose();
            }
        };
    }
}
