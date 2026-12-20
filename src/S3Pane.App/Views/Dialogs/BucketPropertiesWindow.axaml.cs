using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

public partial class BucketPropertiesWindow : Window
{
    public BucketPropertiesWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is BucketPropertiesViewModel vm)
            {
                _ = vm.LoadAllAsync();
            }
        };
        Closed += (_, _) =>
        {
            if (DataContext is BucketPropertiesViewModel vm)
            {
                vm.Dispose();
            }
        };
    }
}
