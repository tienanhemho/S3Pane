using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

public partial class SyncToolWindow : Window
{
    public SyncToolWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            if (DataContext is SyncToolViewModel vm)
            {
                vm.Dispose();
            }
        };
    }
}
