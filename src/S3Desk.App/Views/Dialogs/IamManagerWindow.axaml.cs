using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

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
