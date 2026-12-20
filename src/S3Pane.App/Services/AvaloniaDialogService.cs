using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using S3Pane.App.ViewModels;
using S3Pane.App.Views.Dialogs;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.Services;

public sealed class AvaloniaDialogService(
    IMultiAccountConnectionPool pool,
    ICredentialVault vault,
    ISyncEngine syncEngine,
    IBandwidthThrottler throttler,
    ISettingsRepository settingsRepository,
    IAccountRepository accountRepository,
    ICloudFrontService cloudFrontService,
    IIamService iamService,
    ThumbnailPipelineService thumbnailPipeline,
    SharedObjectCache sharedCache) : IDialogService
{
    private Window? _owner;

    public void AttachOwnerWindow(Window owner) => _owner = owner;

    private Window? ResolveActiveOwner()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var active = desktop.Windows.LastOrDefault(w => w.IsVisible && w.IsActive);
            if (active is not null)
            {
                return active;
            }

            var topVisible = desktop.Windows.LastOrDefault(w => w.IsVisible);
            if (topVisible is not null)
            {
                return topVisible;
            }
        }

        return _owner;
    }

    private T PrepareDialog<T>(T window) where T : Window
    {
        if (_owner?.Icon is { } appIcon)
        {
            window.Icon = appIcon;
        }

        return window;
    }

    public async Task<AccountDialogResult?> ShowAccountDialogAsync(
        AccountProfile? existing = null,
        AccountSecrets? existingSecrets = null)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return null;

        var vm = new AccountDialogViewModel(pool, vault, existing, existingSecrets);
        var window = PrepareDialog(new AccountDialogWindow { DataContext = vm });
        vm.CloseRequested += ok => window.Close(ok);

        var accepted = await window.ShowDialog<bool>(owner);
        return accepted ? vm.Result : null;
    }

    public async Task<ExternalBucketEntry?> ShowExternalBucketDialogAsync(
        IReadOnlyList<AccountProfile> accounts,
        Guid? defaultAccountId = null)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return null;

        var vm = new ExternalBucketDialogViewModel(accounts, defaultAccountId);
        var window = PrepareDialog(new ExternalBucketDialogWindow { DataContext = vm });
        vm.CloseRequested += ok => window.Close(ok);

        var accepted = await window.ShowDialog<bool>(owner);
        return accepted ? vm.Result : null;
    }

    public async Task<string?> PickS3FolderAsync(string title, string? initialS3Uri = null)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return null;

        var vm = new S3FolderPickerViewModel(pool, this, title, initialS3Uri);
        var window = PrepareDialog(new S3FolderPickerWindow { DataContext = vm });
        vm.CloseRequested += ok => window.Close(ok);

        var accepted = await window.ShowDialog<bool>(owner);
        return accepted ? vm.ResultUri : null;
    }

    public async Task ShowSyncToolAsync(ObjectBrowserTabViewModel? leftTab = null, ObjectBrowserTabViewModel? rightTab = null)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new SyncToolViewModel(pool, syncEngine, this, throttler, leftTab, rightTab);
        var window = PrepareDialog(new SyncToolWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task ShowMultipartManagerAsync(AccountProfile? preferredAccount = null, string? preferredBucket = null)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new MultipartManagerViewModel(pool, preferredAccount, preferredBucket, this);
        var window = PrepareDialog(new MultipartManagerWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task<SettingsDialogResult?> ShowSettingsDialogAsync(
        TransferSettings currentTransfer,
        ViewerAndSecuritySettings currentViewerSecurity)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return null;

        var vm = new SettingsDialogViewModel(currentTransfer, currentViewerSecurity, vault, thumbnailPipeline);
        var window = PrepareDialog(new SettingsDialogWindow { DataContext = vm });
        vm.CloseRequested += ok => window.Close(ok);

        var accepted = await window.ShowDialog<bool>(owner);
        return accepted && vm.Result is not null && vm.ViewerSecurityResult is not null
            ? new SettingsDialogResult(vm.Result, vm.ViewerSecurityResult)
            : null;
    }

    public async Task ShowInAppLightboxAsync(
        AccountProfile account,
        S3ObjectItem initialItem,
        IReadOnlyList<S3ObjectItem> siblingItems,
        bool requesterPays,
        Action<S3ObjectItem>? onRequestDownload = null)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new InAppLightboxViewModel(pool, this, sharedCache, account, initialItem, siblingItems, requesterPays, onRequestDownload);
        var window = PrepareDialog(new InAppLightboxWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        _ = vm.InitializeAsync();
        await window.ShowDialog(owner);
    }

    public async Task ShowBucketPropertiesAsync(AccountProfile account, string bucketName, int initialTabIndex = 0)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new BucketPropertiesViewModel(pool, account, bucketName, initialTabIndex, this);
        var window = PrepareDialog(new BucketPropertiesWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task ShowWebUrlsDialogAsync(AccountProfile account, string bucketName, IReadOnlyList<string> keys)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new WebUrlsDialogViewModel(pool, settingsRepository, this, account, bucketName, keys);
        var window = PrepareDialog(new WebUrlsDialogWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task ShowStorageClassAndGlacierAsync(AccountProfile account, string bucketName, IReadOnlyList<string> keys)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new StorageClassAndGlacierViewModel(pool, account, bucketName, keys);
        var window = PrepareDialog(new StorageClassAndGlacierWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task<HeaderRulesConfig?> ShowDefaultHeadersDialogAsync(HeaderRulesConfig current)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return null;

        var vm = new DefaultHeadersDialogViewModel(current);
        var window = PrepareDialog(new DefaultHeadersDialogWindow { DataContext = vm });
        vm.CloseRequested += ok => window.Close(ok);

        var accepted = await window.ShowDialog<bool>(owner);
        return accepted ? vm.Result : null;
    }

    public async Task ShowObjectLockDialogAsync(AccountProfile account, string bucketName, IReadOnlyList<string> keys)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new ObjectLockDialogViewModel(pool, settingsRepository, account, bucketName, keys, this);
        var window = PrepareDialog(new ObjectLockDialogWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task<bool> ShowSecurityAndEncryptionDialogAsync()
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return false;

        var vm = new SecurityAndEncryptionViewModel(settingsRepository, accountRepository, vault, this);
        var window = PrepareDialog(new SecurityAndEncryptionWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
        return vm.AccountsWereImported;
    }

    public async Task ShowCloudFrontManagerAsync(
        AccountProfile? preferredAccount = null,
        string? preferredBucket = null,
        IReadOnlyList<string>? initialInvalidationPaths = null,
        int initialTabIndex = 0)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new CloudFrontManagerViewModel(pool, cloudFrontService, this, preferredAccount, preferredBucket, initialInvalidationPaths, initialTabIndex);
        var window = PrepareDialog(new CloudFrontManagerWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task ShowIamManagerAsync(
        AccountProfile? preferredAccount = null,
        string? preferredBucket = null,
        string? preferredPrefix = null,
        int initialTabIndex = 0)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var vm = new IamManagerViewModel(pool, iamService, this, preferredAccount, preferredBucket, preferredPrefix, initialTabIndex);
        var window = PrepareDialog(new IamManagerWindow { DataContext = vm });
        vm.CloseRequested += () => window.Close();
        await window.ShowDialog(owner);
    }

    public async Task<string?> ShowPasswordPromptAsync(string title, string message)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return null;

        var dialog = PrepareDialog(new Window
        {
            Title = title,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        });

        var pwdBox = new TextBox { PasswordChar = '•', PlaceholderText = "Enter Master Password" };
        var okBtn = new Button { Content = "Unlock", Classes = { "toolbar-btn-accent" }, IsDefault = true };
        var cancelBtn = new Button { Content = "Cancel", Classes = { "toolbar-btn" }, IsCancel = true };
        // Return "" (empty string) when OK pressed with blank input, distinct from null (Cancel)!
        okBtn.Click += (_, _) => dialog.Close(pwdBox.Text ?? string.Empty);
        cancelBtn.Click += (_, _) => dialog.Close((string?)null);
        dialog.Opened += (_, _) => pwdBox.Focus();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                pwdBox,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelBtn, okBtn }
                }
            }
        };

        return await dialog.ShowDialog<string?>(owner);
    }

    public async Task<string?> ShowPromptAsync(string title, string message, string fieldLabel, string defaultValue = "")
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return null;

        var vm = new SimplePromptDialogViewModel(title, message, fieldLabel, defaultValue);
        var window = PrepareDialog(new SimplePromptDialogWindow { DataContext = vm });
        vm.CloseRequested += ok => window.Close(ok);

        var accepted = await window.ShowDialog<bool>(owner);
        return accepted ? vm.Result : null;
    }

    public async Task<bool> ShowConfirmAsync(string title, string message)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return false;

        var dialog = PrepareDialog(new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        });

        var yesButton = new Button { Content = "Confirm", Classes = { "toolbar-btn-accent" }, IsDefault = true };
        var noButton = new Button { Content = "Cancel", Classes = { "toolbar-btn" }, IsCancel = true };
        yesButton.Click += (_, _) => dialog.Close(true);
        noButton.Click += (_, _) => dialog.Close(false);

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 14,
            Children =
            {
                new ScrollViewer
                {
                    MaxHeight = 360,
                    Content = new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { noButton, yesButton }
                }
            }
        };

        return await dialog.ShowDialog<bool>(owner);
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        var owner = ResolveActiveOwner();
        if (owner is null) return;

        var dialog = PrepareDialog(new Window
        {
            Title = title,
            Width = 500,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        });

        var okButton = new Button { Content = "OK", Classes = { "toolbar-btn-accent" }, IsDefault = true, IsCancel = true };
        okButton.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 14,
            Children =
            {
                new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new SelectableTextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap }
                },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Children = { okButton }
                }
            }
        };

        await dialog.ShowDialog(owner);
    }

    public async Task<IReadOnlyList<string>> PickFilesToUploadAsync()
    {
        if (ResolveActiveOwner()?.StorageProvider is not { } storage)
        {
            return [];
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select files to upload to S3",
            AllowMultiple = true
        });

        var result = new List<string>(files.Count);
        foreach (var f in files)
        {
            try
            {
                var p = f.TryGetLocalPath();
                if (!string.IsNullOrWhiteSpace(p))
                {
                    result.Add(p);
                }
            }
            finally
            {
                f.Dispose();
            }
        }

        return result;
    }

    public async Task<string?> PickDownloadFilePathAsync(string suggestedFileName)
    {
        if (ResolveActiveOwner()?.StorageProvider is not { } storage)
        {
            return null;
        }

        using var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save object as",
            SuggestedFileName = suggestedFileName
        });

        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (ResolveActiveOwner()?.StorageProvider is not { } storage)
        {
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });

        string? selectedPath = null;
        foreach (var folder in folders)
        {
            try
            {
                selectedPath ??= folder.TryGetLocalPath();
            }
            finally
            {
                folder.Dispose();
            }
        }

        return selectedPath;
    }

    public async Task CopyTextToClipboardAsync(string text)
    {
        if ((ResolveActiveOwner()?.Clipboard ?? _owner?.Clipboard) is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }
}
