using Avalonia.Controls;
using Avalonia.Input;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Dialogs;

public partial class InAppLightboxWindow : Window
{
    public InAppLightboxWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            if (DataContext is InAppLightboxViewModel vm)
            {
                vm.Dispose();
            }
        };
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not InAppLightboxViewModel vm)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.Left when vm.PreviousCommand.CanExecute(null):
                vm.PreviousCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Right when vm.NextCommand.CanExecute(null):
                vm.NextCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Add or Key.OemPlus when vm.ShowImage:
                vm.ZoomInCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Subtract or Key.OemMinus when vm.ShowImage:
                vm.ZoomOutCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0 when vm.ShowImage:
                vm.ZoomFitCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }
}
