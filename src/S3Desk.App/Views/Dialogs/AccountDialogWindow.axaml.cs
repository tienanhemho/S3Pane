using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

public partial class AccountDialogWindow : Window
{
    public AccountDialogWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            if (DataContext is AccountDialogViewModel vm)
            {
                vm.Dispose();
            }
        };
    }
}
