using Avalonia.Controls;
using Avalonia.Input;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Tools;

public partial class EventLogView : UserControl
{
    public EventLogView()
    {
        InitializeComponent();
    }

    private void OnLogSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is EventLogToolViewModel vm)
        {
            var selected = LogListBox.SelectedItems?.OfType<EventLogRowViewModel>() ?? [];
            vm.UpdateSelectedEntries(selected);
        }
    }

    private void OnLogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox || DataContext is not EventLogToolViewModel vm)
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            if (e.Key == Key.C && vm.CopySelectedRowCommand.CanExecute(null))
            {
                vm.CopySelectedRowCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.A)
            {
                LogListBox.SelectAll();
                e.Handled = true;
            }
        }
    }
}
