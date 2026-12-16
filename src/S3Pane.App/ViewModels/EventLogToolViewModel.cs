using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.Services;
using S3Pane.Core.Abstractions;
using S3Pane.Core.Models;

namespace S3Pane.App.ViewModels;

public sealed class EventLogRowViewModel
{
    private static readonly IBrush SuccessBrush = new SolidColorBrush(Color.Parse("#52C98A"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#E5B567"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#E06C75"));
    private static readonly IBrush InfoBrush = new SolidColorBrush(Color.Parse("#74ABF7"));

    public DiagnosticLogEntry Entry { get; }

    public EventLogRowViewModel(DiagnosticLogEntry entry)
    {
        Entry = entry;
    }

    public string TimeDisplay => Entry.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff");
    public string LevelDisplay => Entry.Level.ToString().ToUpperInvariant();
    public string AccountName => Entry.AccountName;
    public string Operation => Entry.Operation;
    public string Target => string.IsNullOrEmpty(Entry.BucketName)
        ? string.Empty
        : string.IsNullOrEmpty(Entry.ObjectKey)
            ? Entry.BucketName
            : $"{Entry.BucketName}/{Entry.ObjectKey}";

    public string StatusDisplay => Entry.StatusCode?.ToString() ?? "—";
    public string DurationDisplay => Entry.DurationMs > 0 ? $"{Entry.DurationMs} ms" : "—";
    public string Message => Entry.Message;

    public IBrush LevelBrush => Entry.Level switch
    {
        DiagnosticLogLevel.Success => SuccessBrush,
        DiagnosticLogLevel.Warning => WarningBrush,
        DiagnosticLogLevel.Error => ErrorBrush,
        _ => InfoBrush
    };

    public bool MatchesFilter(string query) =>
        string.IsNullOrEmpty(query) ||
        AccountName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Operation.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Target.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        LevelDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        StatusDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        Message.Contains(query, StringComparison.OrdinalIgnoreCase);

    public string FormatForClipboard() =>
        $"[{TimeDisplay}] [{LevelDisplay}] [{AccountName}] {Operation}{(string.IsNullOrEmpty(Target) ? string.Empty : " " + Target)} (HTTP {StatusDisplay}, {DurationDisplay}): {Message}";
}

public sealed partial class EventLogToolViewModel : Tool
{
    private const int MaxDisplayedRows = 500;
    private readonly IActivityLogger _logger;
    private readonly IDialogService _dialogs;
    private readonly List<EventLogRowViewModel> _allEntries = [];
    private readonly List<EventLogRowViewModel> _selectedEntries = [];

    public ObservableCollection<EventLogRowViewModel> Entries { get; } = [];

    [ObservableProperty] private string _filterText = string.Empty;
    [ObservableProperty] private EventLogRowViewModel? _selectedEntry;
    [ObservableProperty] private string _summaryText = "0 events";

    public int SelectedCount => _selectedEntries.Count;
    public string CopySelectedButtonLabel => SelectedCount > 1 ? $"Copy ({SelectedCount})" : "Copy Row";
    public bool CanCopySelected => _selectedEntries.Count > 0 || SelectedEntry is not null;
    public bool CanCopyAll => Entries.Count > 0;
    public bool CanClear => _allEntries.Count > 0;

    public EventLogToolViewModel(IActivityLogger logger, IDialogService dialogs)
    {
        _logger = logger;
        _dialogs = dialogs;
        Id = "EventLogTool";
        Title = "Event Log";
        CanClose = false;

        foreach (var entry in _logger.GetRecentEntries().Reverse())
        {
            var row = new EventLogRowViewModel(entry);
            _allEntries.Add(row);
            Entries.Add(row);
        }

        UpdateSummaryAndCommands();
        _logger.EntryLogged += OnEntryLogged;
    }

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnSelectedEntryChanged(EventLogRowViewModel? value) => NotifyCommandStates();

    public void UpdateSelectedEntries(IEnumerable<EventLogRowViewModel> selected)
    {
        var set = selected.ToHashSet();
        _selectedEntries.Clear();
        foreach (var row in Entries)
        {
            if (set.Contains(row))
            {
                _selectedEntries.Add(row);
            }
        }

        SelectedEntry = _selectedEntries.LastOrDefault();
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CopySelectedButtonLabel));
        OnPropertyChanged(nameof(CanCopySelected));
        NotifyCommandStates();
    }

    private void OnEntryLogged(object? sender, DiagnosticLogEntry entry)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var row = new EventLogRowViewModel(entry);
            _allEntries.Insert(0, row);
            while (_allEntries.Count > MaxDisplayedRows)
            {
                _allEntries.RemoveAt(_allEntries.Count - 1);
            }

            var query = FilterText.Trim();
            if (row.MatchesFilter(query))
            {
                Entries.Insert(0, row);
                while (Entries.Count > MaxDisplayedRows)
                {
                    Entries.RemoveAt(Entries.Count - 1);
                }
            }

            UpdateSummaryAndCommands();
        });
    }

    private void ApplyFilter()
    {
        var query = FilterText.Trim();
        Entries.Clear();
        foreach (var row in _allEntries)
        {
            if (row.MatchesFilter(query))
            {
                Entries.Add(row);
            }
        }

        UpdateSummaryAndCommands();
    }

    private void UpdateSummaryAndCommands()
    {
        SummaryText = string.IsNullOrWhiteSpace(FilterText)
            ? $"S3 API & Transfer Activity Log  •  {_allEntries.Count} event(s)"
            : $"Showing {Entries.Count} of {_allEntries.Count} event(s)";
        NotifyCommandStates();
    }

    private void NotifyCommandStates()
    {
        CopySelectedRowCommand.NotifyCanExecuteChanged();
        CopySelectedMessageCommand.NotifyCanExecuteChanged();
        CopyAllLogsCommand.NotifyCanExecuteChanged();
        ClearCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCopySelected))]
    private async Task CopySelectedRowAsync()
    {
        var rows = GetEffectiveSelectedEntries();
        if (rows.Count == 0)
        {
            return;
        }

        var text = string.Join(Environment.NewLine, rows.Select(r => r.FormatForClipboard()));
        await _dialogs.CopyTextToClipboardAsync(text);
        SummaryText = rows.Count == 1
            ? "Copied selected event log line to clipboard."
            : $"Copied {rows.Count} selected event log lines to clipboard.";
    }

    [RelayCommand(CanExecute = nameof(CanCopySelected))]
    private async Task CopySelectedMessageAsync()
    {
        var rows = GetEffectiveSelectedEntries();
        if (rows.Count == 0)
        {
            return;
        }

        var text = string.Join(Environment.NewLine, rows.Select(r => r.Message));
        await _dialogs.CopyTextToClipboardAsync(text);
        SummaryText = rows.Count == 1
            ? "Copied selected event message to clipboard."
            : $"Copied {rows.Count} selected event messages to clipboard.";
    }

    private IReadOnlyList<EventLogRowViewModel> GetEffectiveSelectedEntries()
    {
        if (_selectedEntries.Count > 0)
        {
            return _selectedEntries;
        }

        return SelectedEntry is not null ? [SelectedEntry] : [];
    }

    [RelayCommand(CanExecute = nameof(CanCopyAll))]
    private async Task CopyAllLogsAsync()
    {
        var text = string.Join(Environment.NewLine, Entries.Select(e => e.FormatForClipboard()));
        await _dialogs.CopyTextToClipboardAsync(text);
        SummaryText = $"Copied {Entries.Count} event log line(s) to clipboard.";
    }

    [RelayCommand(CanExecute = nameof(CanClear))]
    private void Clear()
    {
        _logger.Clear();
        _allEntries.Clear();
        _selectedEntries.Clear();
        Entries.Clear();
        SelectedEntry = null;
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(CopySelectedButtonLabel));
        OnPropertyChanged(nameof(CanCopySelected));
        UpdateSummaryAndCommands();
    }
}
