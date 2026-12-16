using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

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
