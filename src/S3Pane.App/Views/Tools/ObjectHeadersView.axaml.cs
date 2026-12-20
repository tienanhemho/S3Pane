using Avalonia.Controls;
using Avalonia.Input;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Views.Tools;

public partial class ObjectHeadersView : UserControl
{
    public ObjectHeadersView()
    {
        InitializeComponent();
    }

    private void OnHeadersSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is ObjectHeadersToolViewModel vm)
        {
            var selected = HeadersListBox.SelectedItems?.OfType<HeaderKeyValueRow>() ?? [];
            vm.UpdateSelectedEntries(selected);
        }
    }

    private void OnHeadersKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox || DataContext is not ObjectHeadersToolViewModel vm)
        {
            return;
        }

        // Preserve native partial-text copy if user highlighted a substring inside a SelectableTextBlock
        if (e.Source is SelectableTextBlock stb && !string.IsNullOrEmpty(stb.SelectedText))
        {
            return;
        }

        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
        {
            if (e.Key == Key.C && vm.CopySelectedValueCommand.CanExecute(null))
            {
                vm.CopySelectedValueCommand.Execute(null);
                e.Handled = true;
            }
            else if (e.Key == Key.A)
            {
                HeadersListBox.SelectAll();
                e.Handled = true;
            }
        }
    }
}
