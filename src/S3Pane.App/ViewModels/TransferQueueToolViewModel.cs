using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;
using S3Pane.Core.Utilities;

namespace S3Pane.App.ViewModels;

public sealed partial class TransferJobRowViewModel : ObservableObject
{
    private static readonly IBrush CompletedBrush = new SolidColorBrush(Color.Parse("#52C98A"));
    private static readonly IBrush RunningBrush = new SolidColorBrush(Color.Parse("#74ABF7"));
    private static readonly IBrush PausedBrush = new SolidColorBrush(Color.Parse("#E5B567"));
    private static readonly IBrush FailedBrush = new SolidColorBrush(Color.Parse("#E06C75"));
    private static readonly IBrush NeutralBrush = new SolidColorBrush(Color.Parse("#909CB0"));

    public Guid JobId { get; }

    [ObservableProperty] private string _directionLabel = string.Empty;
    [ObservableProperty] private string _sourceDisplay = string.Empty;
    [ObservableProperty] private string _destinationDisplay = string.Empty;
    [ObservableProperty] private TransferStatus _status;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string _sizeProgressDisplay = string.Empty;
    [ObservableProperty] private string _speedDisplay = "—";
    [ObservableProperty] private string _integrityDisplay = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;

    public bool CanPause => Status is TransferStatus.Queued or TransferStatus.Running;
    public bool CanResume => Status == TransferStatus.Paused;
    public bool CanCancel => Status is TransferStatus.Queued or TransferStatus.Running or TransferStatus.Paused;
    public bool CanRetry => Status is TransferStatus.Failed or TransferStatus.Cancelled;

    public IBrush StatusBrush => Status switch
    {
        TransferStatus.Completed => CompletedBrush,
        TransferStatus.Running => RunningBrush,
        TransferStatus.Paused => PausedBrush,
        TransferStatus.Failed => FailedBrush,
        _ => NeutralBrush
    };

    public TransferJobRowViewModel(TransferJobSnapshot snapshot)
    {
        JobId = snapshot.Id;
        Apply(snapshot);
    }

    public void Apply(TransferJobSnapshot snapshot)
    {
        var isLocalTransfer = snapshot.Request.SourceAccountId == LocalFileSystemPathHelper.LocalAccountId &&
                              snapshot.Request.DestinationAccountId == LocalFileSystemPathHelper.LocalAccountId;

        DirectionLabel = snapshot.Request.Direction switch
        {
            TransferDirection.Upload => snapshot.Request.DeleteSourceOnSuccess ? "✂ Upload (Move)" : "⬆ Upload",
            TransferDirection.Download => snapshot.Request.DeleteSourceOnSuccess ? "✂ Download (Move)" : "⬇ Download",
            TransferDirection.SameAccountCopy => isLocalTransfer ? "⧉ Local Copy" : "⧉ Server Copy",
            TransferDirection.SameAccountMove => isLocalTransfer ? "✂ Local Move" : "✂ Server Move",
            TransferDirection.CrossAccountStreamCopy => "⚡ RAM Stream Copy",
            TransferDirection.CrossAccountStreamMove => "⚡ RAM Stream Move",
            _ => snapshot.Request.Direction.ToString()
        };

        SourceDisplay = snapshot.Request.SourceDisplay;
        DestinationDisplay = snapshot.Request.DestinationDisplay;
        Status = snapshot.Status;
        ProgressPercent = Math.Round(snapshot.ProgressPercent, 1);
        SizeProgressDisplay = snapshot.TotalBytes > 0
            ? $"{S3PathHelper.FormatByteSize(snapshot.BytesTransferred)} / {S3PathHelper.FormatByteSize(snapshot.TotalBytes)}"
            : S3PathHelper.FormatByteSize(snapshot.BytesTransferred);
        SpeedDisplay = S3PathHelper.FormatTransferSpeed(snapshot.BytesPerSecond);
        IntegrityDisplay = snapshot.IntegrityStatus ?? string.Empty;
        ErrorMessage = snapshot.ErrorMessage ?? string.Empty;

        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(StatusBrush));
    }

    public string FormatForClipboard() => string.IsNullOrEmpty(ErrorMessage)
        ? $"{DirectionLabel} | {SourceDisplay} -> {DestinationDisplay} | {SizeProgressDisplay} | {Status}"
        : $"{DirectionLabel} | {SourceDisplay} -> {DestinationDisplay} | {SizeProgressDisplay} | {Status} | Error: {ErrorMessage}";
}

public sealed partial class TransferQueueToolViewModel : Tool
{
    private readonly ITransferQueueService _transferService;
    private readonly IDialogService _dialogs;
    private readonly Dictionary<Guid, TransferJobRowViewModel> _index = [];

    public ObservableCollection<TransferJobRowViewModel> Jobs { get; } = [];

    [ObservableProperty] private TransferJobRowViewModel? _selectedJob;
    [ObservableProperty] private string _summaryText = "Idle — 0 transfers";

    public bool CanPauseSelected => SelectedJob?.CanPause == true;
    public bool CanResumeSelected => SelectedJob?.CanResume == true;
    public bool CanCancelSelected => SelectedJob?.CanCancel == true;
    public bool CanRetrySelected => SelectedJob?.CanRetry == true;
    public bool CanCopySelected => SelectedJob is not null;
    public bool CanPauseAll => Jobs.Any(j => j.CanPause);
    public bool CanResumeAll => Jobs.Any(j => j.CanResume);
    public bool CanRetryAllFailed => Jobs.Any(j => j.Status == TransferStatus.Failed);
    public bool CanClearFinished => Jobs.Any(j => j.Status is TransferStatus.Completed or TransferStatus.Cancelled or TransferStatus.Failed);

    public TransferQueueToolViewModel(ITransferQueueService transferService, IDialogService dialogs)
    {
        _transferService = transferService;
        _dialogs = dialogs;
        Id = "TasksTool";
        Title = "Tasks (Transfer Queue)";
        CanClose = false;

        foreach (var existing in _transferService.GetAllJobs())
        {
            UpsertOnUiThread(existing);
        }

        _transferService.JobUpdated += OnJobUpdated;
        NotifyCommandStates();
    }

    partial void OnSelectedJobChanged(TransferJobRowViewModel? value) => NotifyCommandStates();

    private void OnJobUpdated(object? sender, TransferJobSnapshot snapshot)
    {
        Dispatcher.UIThread.Post(() => UpsertOnUiThread(snapshot));
    }

    private void UpsertOnUiThread(TransferJobSnapshot snapshot)
    {
        if (_index.TryGetValue(snapshot.Id, out var row))
        {
            row.Apply(snapshot);
        }
        else
        {
            row = new TransferJobRowViewModel(snapshot);
            _index[snapshot.Id] = row;
            Jobs.Insert(0, row);
        }

        RefreshSummary();
        NotifyCommandStates();
    }

    private void RefreshSummary()
    {
        if (Jobs.Count == 0)
        {
            SummaryText = "Idle — 0 transfers";
            Title = "Tasks (Transfer Queue)";
            return;
        }

        var running = Jobs.Count(j => j.Status == TransferStatus.Running);
        var queued = Jobs.Count(j => j.Status == TransferStatus.Queued);
        var paused = Jobs.Count(j => j.Status == TransferStatus.Paused);
        var failed = Jobs.Count(j => j.Status == TransferStatus.Failed);
        var speed = S3PathHelper.FormatTransferSpeed(_transferService.CurrentTotalBytesPerSecond);
        SummaryText = $"Running: {running} ({speed})  |  Queued: {queued}  |  Paused: {paused}  |  Failed: {failed}  |  Total: {Jobs.Count}";
        Title = running + queued > 0 ? $"Tasks ({running + queued})" : "Tasks (Transfer Queue)";
    }

    private void NotifyCommandStates()
    {
        PauseSelectedCommand.NotifyCanExecuteChanged();
        ResumeSelectedCommand.NotifyCanExecuteChanged();
        CancelSelectedCommand.NotifyCanExecuteChanged();
        RetrySelectedCommand.NotifyCanExecuteChanged();
        CopySelectedDetailsCommand.NotifyCanExecuteChanged();
        PauseAllCommand.NotifyCanExecuteChanged();
        ResumeAllCommand.NotifyCanExecuteChanged();
        RetryAllFailedCommand.NotifyCanExecuteChanged();
        ClearFinishedCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanPauseSelected))]
    private void PauseSelected()
    {
        if (SelectedJob is not null)
        {
            _transferService.Pause(SelectedJob.JobId);
        }
    }

    [RelayCommand(CanExecute = nameof(CanResumeSelected))]
    private void ResumeSelected()
    {
        if (SelectedJob is not null)
        {
            _transferService.Resume(SelectedJob.JobId);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelSelected))]
    private void CancelSelected()
    {
        if (SelectedJob is not null)
        {
            _transferService.Cancel(SelectedJob.JobId);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRetrySelected))]
    private void RetrySelected()
    {
        if (SelectedJob is not null)
        {
            _transferService.Retry(SelectedJob.JobId);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopySelected))]
    private async Task CopySelectedDetailsAsync()
    {
        if (SelectedJob is not null)
        {
            await _dialogs.CopyTextToClipboardAsync(SelectedJob.FormatForClipboard());
        }
    }

    [RelayCommand(CanExecute = nameof(CanPauseAll))]
    private void PauseAll() => _transferService.PauseAll();

    [RelayCommand(CanExecute = nameof(CanResumeAll))]
    private void ResumeAll() => _transferService.ResumeAll();

    [RelayCommand(CanExecute = nameof(CanRetryAllFailed))]
    private void RetryAllFailed() => _transferService.RetryAllFailed();

    [RelayCommand(CanExecute = nameof(CanClearFinished))]
    private void ClearFinished()
    {
        _transferService.ClearFinished();
        for (var i = Jobs.Count - 1; i >= 0; i--)
        {
            var status = Jobs[i].Status;
            if (status is TransferStatus.Completed or TransferStatus.Cancelled or TransferStatus.Failed)
            {
                if (SelectedJob == Jobs[i])
                {
                    SelectedJob = null;
                }

                _index.Remove(Jobs[i].JobId);
                Jobs.RemoveAt(i);
            }
        }

        RefreshSummary();
        NotifyCommandStates();
    }
}
