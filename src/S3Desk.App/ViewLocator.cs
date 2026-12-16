using Avalonia.Controls;
using Avalonia.Controls.Templates;
using S3Desk.App.ViewModels;
using S3Desk.App.Views.Documents;
using S3Desk.App.Views.Tools;

namespace S3Desk.App;

public sealed class ViewLocator : IDataTemplate
{
    public Control? Build(object? param) => param switch
    {
        AccountExplorerToolViewModel => new AccountExplorerView(),
        ObjectBrowserTabViewModel => new ObjectBrowserTabView(),
        TransferQueueToolViewModel => new TransferQueueView(),
        ObjectPreviewToolViewModel => new ObjectPreviewView(),
        ObjectHeadersToolViewModel => new ObjectHeadersView(),
        VersionsToolViewModel => new VersionsView(),
        PermissionsToolViewModel => new PermissionsView(),
        EventLogToolViewModel => new EventLogView(),
        PlaceholderInspectorToolViewModel => new PlaceholderInspectorView(),
        null => null,
        _ => new TextBlock { Text = $"No view registered for {param.GetType().Name}" }
    };

    public bool Match(object? data) =>
        data is AccountExplorerToolViewModel
            or ObjectBrowserTabViewModel
            or TransferQueueToolViewModel
            or ObjectPreviewToolViewModel
            or ObjectHeadersToolViewModel
            or VersionsToolViewModel
            or PermissionsToolViewModel
            or EventLogToolViewModel
            or PlaceholderInspectorToolViewModel;
}
