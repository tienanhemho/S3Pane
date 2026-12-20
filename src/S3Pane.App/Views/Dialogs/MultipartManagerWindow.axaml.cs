using Avalonia.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

public partial class MultipartManagerWindow : Window
{
    public MultipartManagerWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            if (DataContext is MultipartManagerViewModel vm)
            {
                vm.Dispose();
            }
        };
    }
}
