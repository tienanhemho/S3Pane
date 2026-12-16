using Avalonia.Controls;
using S3Desk.App.ViewModels;

namespace S3Desk.App.Views.Dialogs;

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
