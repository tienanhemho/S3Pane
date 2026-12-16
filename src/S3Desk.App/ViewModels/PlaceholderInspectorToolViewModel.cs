using CommunityToolkit.Mvvm.ComponentModel;
using Dock.Model.Mvvm.Controls;
using S3Desk.Core.Models;

namespace S3Desk.App.ViewModels;

public sealed partial class PlaceholderInspectorToolViewModel : Tool
{
    [ObservableProperty] private string _heading;
    [ObservableProperty] private string _description;
    [ObservableProperty] private string _selectedContext = "No object selected.";

    public PlaceholderInspectorToolViewModel(string id, string title, string heading, string description)
    {
        Id = id;
        Title = title;
        CanClose = false;
        _heading = heading;
        _description = description;
    }

    public void UpdateSelection(AccountProfile account, S3ObjectItem? item)
    {
        SelectedContext = item is null
            ? $"Active Account: {account.DisplayName}"
            : $"Selected: {item.Address.ToDisplayUri(account.Alias)}";
    }
}
