using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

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
