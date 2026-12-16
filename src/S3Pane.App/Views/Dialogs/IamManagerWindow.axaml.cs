using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

public partial class IamManagerWindow : Window
{
    public IamManagerWindow()
    {
        InitializeComponent();
        Opened += (_, _) =>
        {
            if (DataContext is IamManagerViewModel vm)
            {
                _ = vm.LoadIamOverviewAsync();
            }
        };
        Closed += (_, _) =>
        {
            if (DataContext is IamManagerViewModel vm)
            {
                vm.Dispose();
            }
        };
    }
}
