using System.Text;
using Avalonia.Media.Imaging;
using AvaloniaEdit.Document;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed partial class ObjectPreviewToolViewModel : Tool
{
    private const int BinaryPreviewMaxBytes = 8_192; // 8 KB for binary magic-byte inspection & Hex view
    private const int DefaultPreviewMaxBytes = 262_144; // 256 KB for text/code preview
    private const int ImagePreviewMaxBytes = 4 * 1024 * 1024; // 4 MB for safe inline image preview

    private readonly IMultiAccountConnectionPool _pool;
    private readonly IDialogService _dialogs;
    private readonly SharedObjectCache _sharedCache;
    private CancellationTokenSource? _loadCts;
    private ObjectPreviewSlice? _lastSlice;
    private string? _loadedTargetKey;

    [ObservableProperty] private string _statusBanner = "Select an object to preview (HTTP Range only — 8 KB for binary, up to 256 KB for text, up to 4 MB for images).";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _showTextEditor;
    [ObservableProperty] private bool _showImagePreview;
    [ObservableProperty] private bool _showBinarySummary;
    [ObservableProperty] private bool _forceHexMode;
    [ObservableProperty] private bool _hasPreview;
    [ObservableProperty] private string _binarySummaryTitle = string.Empty;
    [ObservableProperty] private string _binarySummaryDetails = string.Empty;
    [ObservableProperty] private string _binaryFirstBytesPreview = string.Empty;
    [ObservableProperty] private TextDocument _document = new();
    [ObservableProperty] private Bitmap? _previewBitmap;

    public bool CanCopyText => ShowTextEditor && !string.IsNullOrEmpty(Document.Text);
    public string HexToggleButtonLabel => ForceHexMode ? "Exit Hex View" : "Inspect Hex (8 KB)";

    public ObjectPreviewToolViewModel(IMultiAccountConnectionPool pool, IDialogService dialogs, SharedObjectCache sharedCache)
    {
        _pool = pool;
        _dialogs = dialogs;
        _sharedCache = sharedCache;
        Id = "PreviewTool";
        Title = "Preview";
        CanClose = false;
    }

    partial void OnHasPreviewChanged(bool value) => ToggleHexModeCommand.NotifyCanExecuteChanged();
    partial void OnForceHexModeChanged(bool value) => OnPropertyChanged(nameof(HexToggleButtonLabel));
    partial void OnShowTextEditorChanged(bool value) => CopyPreviewTextCommand.NotifyCanExecuteChanged();
    partial void OnDocumentChanged(TextDocument value) => CopyPreviewTextCommand.NotifyCanExecuteChanged();

    public async Task LoadObjectAsync(AccountProfile account, S3ObjectItem? item, bool requesterPays, bool forceRefresh = false)
    {
        if (item is null || item.IsPrefix)
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
            _loadedTargetKey = null;
            ClearPreview("Select a file object to preview.");
            return;
        }

        var targetKey = $"{account.Id:D}|{item.BucketName}|{item.Key}|{item.ETag}";
        if (!forceRefresh && _loadedTargetKey == targetKey && _lastSlice is not null)
        {
            return;
        }

        ForceHexMode = false;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        var session = _pool.GetSession(account.Id);
        if (session is null)
        {
            _loadedTargetKey = null;
            ClearPreview($"Account '{account.DisplayName}' is disconnected.");
            return;
        }

        if (FileSecurityGuard.IsGlacierArchivedStorageClass(item.StorageClass, skipGlacierIr: false))
        {
            _loadedTargetKey = null;
            ClearPreview($"❄ [{account.Alias}] {item.Key} is archived in '{item.StorageClass}'. Initiate Glacier Restore before previewing.");
            return;
        }

        var isLikelyImage = S3PathHelper.IsImageContentType(null, item.Key);
        var isOversizedImage = isLikelyImage && item.SizeBytes > ImagePreviewMaxBytes;
        var isKnownBinary = !isLikelyImage && S3PathHelper.IsKnownBinaryExtension(item.Key);
        var maxBytes = isOversizedImage || isKnownBinary
            ? BinaryPreviewMaxBytes
            : isLikelyImage
                ? ImagePreviewMaxBytes
                : DefaultPreviewMaxBytes;

        if (!forceRefresh && _sharedCache.TryGetPayloadSlice(item.Address, item.ETag, maxBytes, out var cachedSlice) && cachedSlice is not null)
        {
            _lastSlice = cachedSlice;
            _loadedTargetKey = targetKey;
            RenderSlice(account, cachedSlice);
            return;
        }

        var currentCts = new CancellationTokenSource();
        _loadCts = currentCts;
        var ct = currentCts.Token;

        IsLoading = true;
        StatusBanner = $"Loading preview slice for [{account.Alias}] {item.BucketName}/{item.Key}...";

        try
        {
            var slice = await session.ReadObjectSliceAsync(item.Address, maxBytes, requesterPays, ct);
            if (!ReferenceEquals(_loadCts, currentCts) || ct.IsCancellationRequested)
            {
                return;
            }

            _sharedCache.SetPayloadSlice(slice, item.ETag);
            _lastSlice = slice;
            _loadedTargetKey = targetKey;
            RenderSlice(account, slice);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer selection
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                _loadedTargetKey = null;
                ClearPreview($"Preview failed: {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_loadCts, currentCts))
            {
                IsLoading = false;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyText))]
    private async Task CopyPreviewTextAsync()
    {
        if (!string.IsNullOrEmpty(Document.Text))
        {
            await _dialogs.CopyTextToClipboardAsync(Document.Text);
            StatusBanner = "Copied preview text to clipboard.";
        }
    }

    [RelayCommand(CanExecute = nameof(HasPreview))]
    private void ToggleHexMode()
    {
        ForceHexMode = !ForceHexMode;
        if (_lastSlice is not null)
        {
            RenderSlice(null, _lastSlice);
        }
    }

    private void RenderSlice(AccountProfile? account, ObjectPreviewSlice slice)
    {
        HasPreview = true;
        DetachAndDisposePreviewBitmap();

        var prefix = account is not null ? $"[{account.Alias}] " : string.Empty;
        var truncation = slice.IsTruncated
            ? $" (showing first {S3PathHelper.FormatByteSize(slice.Bytes.Length)} of {S3PathHelper.FormatByteSize(slice.TotalSizeBytes)})"
            : $" ({S3PathHelper.FormatByteSize(slice.TotalSizeBytes)})";

        if (!ForceHexMode && !slice.IsTruncated && S3PathHelper.IsImageContentType(slice.ContentType, slice.Address.Key))
        {
            var headerCheck = ImageHeaderInspector.Inspect(slice.Bytes);
            if (headerCheck.IsSafeDimensions)
            {
                try
                {
                    using var ms = new MemoryStream(slice.Bytes, writable: false);
                    PreviewBitmap = new Bitmap(ms);
                    ShowImagePreview = true;
                    ShowTextEditor = false;
                    ShowBinarySummary = false;
                    StatusBanner = $"{prefix}{slice.Address.Key}  •  {headerCheck.Format} {PreviewBitmap.PixelSize.Width}×{PreviewBitmap.PixelSize.Height}{truncation}";
                    return;
                }
                catch
                {
                    // Fall back to summary/hex view if image decoding fails
                }
            }
            else
            {
                ShowImagePreview = false;
                ShowBinarySummary = false;
                ShowTextEditor = true;
                Document = new TextDocument($"{headerCheck.RejectionReason}\n\n{S3PathHelper.FormatHexDump(slice.Bytes, maxBytes: 4096)}");
                StatusBanner = $"⛔ {prefix}{slice.Address.Key}  •  Blocked unsafe image header";
                return;
            }
        }

        ShowImagePreview = false;

        if (!ForceHexMode && S3PathHelper.IsTextContentType(slice.ContentType, slice.Address.Key))
        {
            ShowBinarySummary = false;
            ShowTextEditor = true;
            Document = new TextDocument(Encoding.UTF8.GetString(slice.Bytes));
            StatusBanner = $"{prefix}{slice.Address.Key}  •  Text ({slice.ContentType}){truncation}";
            return;
        }

        if (ForceHexMode)
        {
            ShowBinarySummary = false;
            ShowTextEditor = true;
            Document = new TextDocument(S3PathHelper.FormatHexDump(slice.Bytes, maxBytes: BinaryPreviewMaxBytes));
            StatusBanner = $"{prefix}{slice.Address.Key}  •  Hex View ({slice.ContentType}){truncation}";
            return;
        }

        // Default clean summary card for binary or oversized objects (only fetched up to 8 KB via HTTP Range)
        ShowTextEditor = false;
        ShowBinarySummary = true;
        Document = new TextDocument(string.Empty);

        var fileName = Path.GetFileName(slice.Address.Key);
        var signature = S3PathHelper.DetectMagicSignature(slice.Bytes);
        var headLen = Math.Min(slice.Bytes.Length, 16);
        BinaryFirstBytesPreview = headLen > 0
            ? string.Join(' ', slice.Bytes.Take(headLen).Select(b => b.ToString("X2")))
            : "(0 bytes)";

        var oversizedNote = S3PathHelper.IsImageContentType(slice.ContentType, slice.Address.Key) && slice.TotalSizeBytes > ImagePreviewMaxBytes
            ? $"\nImage exceeds the {S3PathHelper.FormatByteSize(ImagePreviewMaxBytes)} inline preview cap — double-click or press Space for Quick Look / Download."
            : string.Empty;

        BinarySummaryTitle = $"📦 {fileName}  •  {S3PathHelper.FormatByteSize(slice.TotalSizeBytes)}";
        BinarySummaryDetails =
            $"Detected Signature:  {signature}\n" +
            $"Content-Type:        {slice.ContentType}\n" +
            $"Range Sample Loaded: {S3PathHelper.FormatByteSize(slice.Bytes.Length)} of {S3PathHelper.FormatByteSize(slice.TotalSizeBytes)} (RAM-only, full file NOT downloaded)" +
            oversizedNote;
        StatusBanner = $"{prefix}{slice.Address.Key}  •  {signature} ({S3PathHelper.FormatByteSize(slice.TotalSizeBytes)})";
    }

    private void ClearPreview(string message)
    {
        _lastSlice = null;
        HasPreview = false;
        ShowImagePreview = false;
        ShowTextEditor = false;
        ShowBinarySummary = false;
        BinarySummaryTitle = string.Empty;
        BinarySummaryDetails = string.Empty;
        BinaryFirstBytesPreview = string.Empty;
        DetachAndDisposePreviewBitmap();
        Document = new TextDocument(string.Empty);
        StatusBanner = message;
    }

    private void DetachAndDisposePreviewBitmap()
    {
        // Always detach Image.Source BEFORE disposing the native Skia bitmap to prevent Use-After-Dispose crashes!
        var old = PreviewBitmap;
        PreviewBitmap = null;
        if (old is not null)
        {
            try { old.Dispose(); } catch { /* ignore */ }
        }
    }
}
