using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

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
