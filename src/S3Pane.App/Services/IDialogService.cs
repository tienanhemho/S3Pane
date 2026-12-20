using S3Pane.App.ViewModels;
using S3Pane.Core.Models;

namespace S3Pane.App.Services;

public sealed record AccountDialogResult(AccountProfile Profile, AccountSecrets Secrets);

public sealed record SettingsDialogResult(TransferSettings TransferSettings, ViewerAndSecuritySettings ViewerSecuritySettings);

public interface IDialogService
{
    Task<AccountDialogResult?> ShowAccountDialogAsync(AccountProfile? existing = null, AccountSecrets? existingSecrets = null);
    Task<ExternalBucketEntry?> ShowExternalBucketDialogAsync(IReadOnlyList<AccountProfile> accounts, Guid? defaultAccountId = null);
    Task ShowSyncToolAsync(ObjectBrowserTabViewModel? leftTab = null, ObjectBrowserTabViewModel? rightTab = null);
    Task ShowMultipartManagerAsync(AccountProfile? preferredAccount = null, string? preferredBucket = null);
    Task<SettingsDialogResult?> ShowSettingsDialogAsync(TransferSettings currentTransfer, ViewerAndSecuritySettings currentViewerSecurity);
    Task ShowInAppLightboxAsync(AccountProfile account, S3ObjectItem initialItem, IReadOnlyList<S3ObjectItem> siblingItems, bool requesterPays, Action<S3ObjectItem>? onRequestDownload = null);
    Task ShowBucketPropertiesAsync(AccountProfile account, string bucketName, int initialTabIndex = 0);
    Task ShowWebUrlsDialogAsync(AccountProfile account, string bucketName, IReadOnlyList<string> keys);
    Task ShowStorageClassAndGlacierAsync(AccountProfile account, string bucketName, IReadOnlyList<string> keys);
    Task<HeaderRulesConfig?> ShowDefaultHeadersDialogAsync(HeaderRulesConfig current);
    Task ShowObjectLockDialogAsync(AccountProfile account, string bucketName, IReadOnlyList<string> keys);
    Task<bool> ShowSecurityAndEncryptionDialogAsync();
    Task ShowCloudFrontManagerAsync(AccountProfile? preferredAccount = null, string? preferredBucket = null, IReadOnlyList<string>? initialInvalidationPaths = null, int initialTabIndex = 0);
    Task ShowIamManagerAsync(AccountProfile? preferredAccount = null, string? preferredBucket = null, string? preferredPrefix = null, int initialTabIndex = 0);
    Task<string?> ShowPasswordPromptAsync(string title, string message);
    Task<string?> ShowPromptAsync(string title, string message, string fieldLabel, string defaultValue = "");
    Task<bool> ShowConfirmAsync(string title, string message);
    Task ShowMessageAsync(string title, string message);
    Task<IReadOnlyList<string>> PickFilesToUploadAsync();
    Task<string?> PickDownloadFilePathAsync(string suggestedFileName);
    Task<string?> PickFolderAsync(string title);
    Task<string?> PickS3FolderAsync(string title, string? initialS3Uri = null);
    Task CopyTextToClipboardAsync(string text);
}
