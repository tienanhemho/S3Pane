using System.Text;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed partial class InAppLightboxViewModel : ObservableObject, IDisposable
{
    private const int MaxTextPreviewBytes = 512 * 1024;       // 512 KB
    private const int MaxImageLightboxBytes = 20 * 1024 * 1024; // 20 MB

    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService _dialogs;
    private readonly SharedObjectCache _sharedCache;
    private readonly IReadOnlyList<S3ObjectItem> _navigableFiles;
    private readonly bool _requesterPays;
    private readonly Action<S3ObjectItem>? _onRequestDownload;

    private CancellationTokenSource? _loadCts;
    private bool _isDisposed;
    private readonly IBrush _accentBrush;
    private int _currentIndex;
    private byte[]? _lastRawBytes;
    private string _lastContentType = string.Empty;
    private long _lastTotalBytes;
    private bool _lastTruncated;

    public AccountProfile Account { get; }
    public S3ObjectItem CurrentItem => _navigableFiles[_currentIndex];

    [ObservableProperty] private string _windowTitle = "Quick Look — S3Pane";
    [ObservableProperty] private string _objectHeader = string.Empty;
    [ObservableProperty] private string _metadataSummary = string.Empty;
    [ObservableProperty] private string _securityBannerText = "🛡 Zero-Disk In-App View (RAM Only — No files written to disk)";
    [ObservableProperty] private IBrush _securityBannerBackground = new SolidColorBrush(Color.Parse("#1F52C98A"));
    [ObservableProperty] private IBrush _securityBannerForeground = new SolidColorBrush(Color.Parse("#52C98A"));

    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _showImage;
    [ObservableProperty] private bool _showText;
    [ObservableProperty] private bool _forceHexMode;
    [ObservableProperty] private bool _wordWrap = true;
    [ObservableProperty] private double _zoomFactor = 1.0;
    [ObservableProperty] private bool _fitToWindow = true;
    [ObservableProperty] private double _displayImageWidth;
    [ObservableProperty] private double _displayImageHeight;
    [ObservableProperty] private Bitmap? _imageBitmap;
    [ObservableProperty] private TextDocument _textDocument = new();

    public string ProviderBadge => ProviderPresets.Get(Account.ProviderType).ShortBadge;
    public IBrush AccentBrush => _accentBrush;
    public string PositionLabel => $"{_currentIndex + 1} / {_navigableFiles.Count}";
    public string ZoomLabel => FitToWindow ? "Fit" : $"{Math.Round(ZoomFactor * 100)}%";
    public bool CanGoPrevious => _currentIndex > 0;
    public bool CanGoNext => _currentIndex < _navigableFiles.Count - 1;
    public bool ShowFitImage => ShowImage && FitToWindow;
    public bool ShowZoomedImage => ShowImage && !FitToWindow;
    public bool CanCopyText => ShowText && !string.IsNullOrEmpty(TextDocument.Text);
    public bool CanDownload => _onRequestDownload is not null && !Account.IsLocalFileSystem;
    public bool CanOpenWebUrls => !Account.IsLocalFileSystem;

    public event Action? CloseRequested;

    public InAppLightboxViewModel(
        IMultiAccountConnectionPool pool,
        IDialogService dialogs,
        SharedObjectCache sharedCache,
        AccountProfile account,
        S3ObjectItem initialItem,
        IReadOnlyList<S3ObjectItem> siblingItems,
        bool requesterPays,
        Action<S3ObjectItem>? onRequestDownload = null)
    {
        _pool = pool;
        _dialogs = dialogs;
        _sharedCache = sharedCache;
        Account = account;
        _accentBrush = ParseBrush(account.AccentColorHex, "#5B8DEF");
        _requesterPays = requesterPays;
        _onRequestDownload = onRequestDownload;

        var filesOnly = siblingItems.Where(x => !x.IsPrefix).ToList();
        if (filesOnly.Count == 0 || !filesOnly.Any(x => x.Key == initialItem.Key))
        {
            filesOnly.Insert(0, initialItem);
        }

        _navigableFiles = filesOnly;
        _currentIndex = Math.Max(0, filesOnly.FindIndex(x => x.Key == initialItem.Key));
    }

    partial void OnZoomFactorChanged(double value)
    {
        UpdateScaledImageDimensions();
        OnPropertyChanged(nameof(ZoomLabel));
    }

    partial void OnFitToWindowChanged(bool value)
    {
        UpdateScaledImageDimensions();
        OnPropertyChanged(nameof(ZoomLabel));
        OnPropertyChanged(nameof(ShowFitImage));
        OnPropertyChanged(nameof(ShowZoomedImage));
    }

    partial void OnShowImageChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowFitImage));
        OnPropertyChanged(nameof(ShowZoomedImage));
    }

    partial void OnShowTextChanged(bool value) => CopyTextCommand.NotifyCanExecuteChanged();
    partial void OnTextDocumentChanged(TextDocument value) => CopyTextCommand.NotifyCanExecuteChanged();

    public async Task InitializeAsync() => await LoadCurrentItemAsync();

    [RelayCommand(CanExecute = nameof(CanGoPrevious), AllowConcurrentExecutions = true)]
    private async Task PreviousAsync()
    {
        if (_currentIndex > 0)
        {
            _currentIndex--;
            NotifyNavigationChanged();
            await LoadCurrentItemAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoNext), AllowConcurrentExecutions = true)]
    private async Task NextAsync()
    {
        if (_currentIndex < _navigableFiles.Count - 1)
        {
            _currentIndex++;
            NotifyNavigationChanged();
            await LoadCurrentItemAsync();
        }
    }

    [RelayCommand]
    private void ZoomIn()
    {
        FitToWindow = false;
        ZoomFactor = Math.Min(4.0, Math.Round(ZoomFactor * 1.25, 2));
    }

    [RelayCommand]
    private void ZoomOut()
    {
        FitToWindow = false;
        ZoomFactor = Math.Max(0.2, Math.Round(ZoomFactor / 1.25, 2));
    }

    [RelayCommand]
    private void ZoomActualSize()
    {
        FitToWindow = false;
        ZoomFactor = 1.0;
    }

    [RelayCommand]
    private void ZoomFit()
    {
        FitToWindow = true;
        ZoomFactor = 1.0;
    }

    [RelayCommand]
    private void ToggleHexMode()
    {
        ForceHexMode = !ForceHexMode;
        if (_lastRawBytes is not null)
        {
            RenderLoadedPayload(CurrentItem, _lastRawBytes, _lastContentType, _lastTotalBytes, _lastTruncated);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyText))]
    private async Task CopyTextAsync()
    {
        if (!string.IsNullOrEmpty(TextDocument.Text))
        {
            await _dialogs.CopyTextToClipboardAsync(TextDocument.Text);
            MetadataSummary = "Copied viewer text to clipboard.";
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenWebUrls))]
    private async Task OpenWebUrlsAsync()
    {
        if (Account.IsLocalFileSystem)
        {
            return;
        }

        var item = CurrentItem;
        await _dialogs.ShowWebUrlsDialogAsync(Account, item.BucketName, [item.Key]);
    }

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private void RequestDownload()
    {
        _onRequestDownload?.Invoke(CurrentItem);
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    private void NotifyNavigationChanged()
    {
        OnPropertyChanged(nameof(CurrentItem));
        OnPropertyChanged(nameof(PositionLabel));
        PreviousCommand.NotifyCanExecuteChanged();
        NextCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadCurrentItemAsync()
    {
        if (_isDisposed) return;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var currentCts = new CancellationTokenSource();
        _loadCts = currentCts;
        var ct = currentCts.Token;

        var item = CurrentItem;
        var assessment = FileSecurityGuard.AssessObject(item.Key, item.SizeBytes);

        WindowTitle = Account.IsLocalFileSystem
            ? $"{item.Name} — Quick Look [This PC]"
            : $"{item.Name} — Quick Look [{Account.Alias}]";
        ObjectHeader = Account.IsLocalFileSystem
            ? LocalFileSystemPathHelper.ToLocalPath(item.BucketName, item.Key)
            : $"[{Account.Alias}] {item.BucketName}/{item.Key}";
        ApplySecurityBanner(assessment);
        ForceHexMode = false;
        FitToWindow = true;
        ZoomFactor = 1.0;
        _lastRawBytes = null;
        ClearVisuals();

        var session = _pool.GetSession(Account.Id);
        if (session is null)
        {
            ShowText = true;
            TextDocument = new TextDocument($"Account '{Account.DisplayName}' is disconnected.");
            return;
        }

        if (FileSecurityGuard.IsGlacierArchivedStorageClass(item.StorageClass, skipGlacierIr: false))
        {
            ShowText = true;
            TextDocument = new TextDocument($"Object is archived in '{item.StorageClass}'. Initiate a Glacier Restore before viewing its contents.");
            MetadataSummary = $"{S3PathHelper.FormatByteSize(item.SizeBytes)}  •  {item.StorageClass}";
            return;
        }

        var isRasterCandidate = assessment.IsRasterImage && item.SizeBytes <= MaxImageLightboxBytes;
        var maxBytes = isRasterCandidate ? MaxImageLightboxBytes : MaxTextPreviewBytes;

        if (_sharedCache.TryGetPayloadSlice(item.Address, item.ETag, maxBytes, out var cachedSlice) && cachedSlice is not null)
        {
            _lastRawBytes = cachedSlice.Bytes;
            _lastContentType = cachedSlice.ContentType;
            _lastTotalBytes = cachedSlice.TotalSizeBytes;
            _lastTruncated = cachedSlice.IsTruncated;
            RenderLoadedPayload(item, cachedSlice.Bytes, cachedSlice.ContentType, cachedSlice.TotalSizeBytes, cachedSlice.IsTruncated);
            return;
        }

        IsLoading = true;
        MetadataSummary = "Loading securely into RAM (Zero-Disk)...";

        try
        {
            var slice = await session.ReadObjectSliceAsync(item.Address, maxBytes, _requesterPays, ct);
            if (_isDisposed || !ReferenceEquals(_loadCts, currentCts) || ct.IsCancellationRequested)
            {
                return;
            }

            _sharedCache.SetPayloadSlice(slice, item.ETag);
            _lastRawBytes = slice.Bytes;
            _lastContentType = slice.ContentType;
            _lastTotalBytes = slice.TotalSizeBytes;
            _lastTruncated = slice.IsTruncated;

            RenderLoadedPayload(item, slice.Bytes, slice.ContentType, slice.TotalSizeBytes, slice.IsTruncated);
        }
        catch (OperationCanceledException)
        {
            // Superseded by Prev/Next navigation or window close
        }
        catch (Exception ex)
        {
            if (!_isDisposed && ReferenceEquals(_loadCts, currentCts))
            {
                ShowText = true;
                TextDocument = new TextDocument($"Failed to load object preview: {ex.Message}");
                MetadataSummary = "Preview error";
            }
        }
        finally
        {
            if (!_isDisposed && ReferenceEquals(_loadCts, currentCts))
            {
                IsLoading = false;
            }
        }
    }

    private void RenderLoadedPayload(S3ObjectItem item, byte[] bytes, string contentType, long totalBytes, bool isTruncated)
    {
        ClearVisuals();
        var assessment = FileSecurityGuard.AssessObject(item.Key, totalBytes);
        var sizeInfo = isTruncated
            ? $"showing first {S3PathHelper.FormatByteSize(bytes.Length)} of {S3PathHelper.FormatByteSize(totalBytes)}"
            : S3PathHelper.FormatByteSize(totalBytes);

        // Raster image rendering (ONLY after ImageHeaderInspector validates magic bytes & blocks pixel bombs)
        if (!ForceHexMode && !isTruncated && (assessment.IsRasterImage || S3PathHelper.IsImageContentType(contentType, item.Key)))
        {
            var header = ImageHeaderInspector.Inspect(bytes);
            if (header.IsSafeDimensions)
            {
                try
                {
                    using var ms = new MemoryStream(bytes, writable: false);
                    var bmp = new Bitmap(ms);
                    ImageBitmap = bmp;
                    UpdateScaledImageDimensions();
                    ShowImage = true;
                    MetadataSummary = $"{header.Format}  •  {bmp.PixelSize.Width} × {bmp.PixelSize.Height} px  •  {sizeInfo}  •  {contentType}";
                    return;
                }
                catch
                {
                    // Fall back to safe hex dump if corrupted image
                }
            }
            else
            {
                SecurityBannerText = $"⛔ {header.RejectionReason}";
                SecurityBannerBackground = new SolidColorBrush(Color.Parse("#2BE06C75"));
                SecurityBannerForeground = new SolidColorBrush(Color.Parse("#E06C75"));
            }
        }

        ShowText = true;
        if (!ForceHexMode && (assessment.IsReadableText || S3PathHelper.IsTextContentType(contentType, item.Key)))
        {
            TextDocument = new TextDocument(Encoding.UTF8.GetString(bytes));
            MetadataSummary = $"Read-Only Text/Source  •  {sizeInfo}  •  {contentType}";
        }
        else
        {
            TextDocument = new TextDocument(S3PathHelper.FormatHexDump(bytes, maxBytes: 16_384));
            MetadataSummary = $"Read-Only Hex Inspection  •  {sizeInfo}  •  {contentType}";
        }
    }

    private void ApplySecurityBanner(FileSecurityAssessment assessment)
    {
        if (assessment.Tier == FileRiskTier.ExecutableBlocked || assessment.HasBidiSpoofing || assessment.HasDoubleExtensionSpoofing)
        {
            SecurityBannerText = "⛔ Executable / Spoofed File — External OS launch blocked; viewing safely as Read-Only Source/Hex in RAM";
            SecurityBannerBackground = new SolidColorBrush(Color.Parse("#2BE06C75"));
            SecurityBannerForeground = new SolidColorBrush(Color.Parse("#E06C75"));
        }
        else if (assessment.Tier == FileRiskTier.ActiveContentRestricted)
        {
            SecurityBannerText = $"⚠ Active Content ({assessment.EffectiveExtension}) — Viewing safely as Read-Only Source (scripts/macros disabled)";
            SecurityBannerBackground = new SolidColorBrush(Color.Parse("#2BE5B567"));
            SecurityBannerForeground = new SolidColorBrush(Color.Parse("#E5B567"));
        }
        else
        {
            SecurityBannerText = "🛡 Zero-Disk In-App Quick Look (RAM Only — No temporary files written to disk)";
            SecurityBannerBackground = new SolidColorBrush(Color.Parse("#1F52C98A"));
            SecurityBannerForeground = new SolidColorBrush(Color.Parse("#52C98A"));
        }
    }

    private void UpdateScaledImageDimensions()
    {
        if (ImageBitmap is null)
        {
            DisplayImageWidth = 0;
            DisplayImageHeight = 0;
            return;
        }

        DisplayImageWidth = ImageBitmap.PixelSize.Width * ZoomFactor;
        DisplayImageHeight = ImageBitmap.PixelSize.Height * ZoomFactor;
    }

    private void ClearVisuals()
    {
        ShowImage = false;
        ShowText = false;
        DetachAndDisposeImageBitmap();
        TextDocument = new TextDocument(string.Empty);
    }

    private void DetachAndDisposeImageBitmap()
    {
        // Always detach Image.Source BEFORE disposing native Skia bitmap!
        var old = ImageBitmap;
        ImageBitmap = null;
        if (old is not null)
        {
            try { old.Dispose(); } catch { /* ignore */ }
        }
    }

    private static IBrush ParseBrush(string hex, string fallbackHex)
    {
        try
        {
            return new SolidColorBrush(Color.Parse(string.IsNullOrWhiteSpace(hex) ? fallbackHex : hex));
        }
        catch
        {
            return new SolidColorBrush(Color.Parse(fallbackHex));
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        var cts = _loadCts;
        _loadCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { /* ignore */ }
            cts.Dispose();
        }

        _lastRawBytes = null;
        DetachAndDisposeImageBitmap();
    }
}
