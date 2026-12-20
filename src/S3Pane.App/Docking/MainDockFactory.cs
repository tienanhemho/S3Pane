using Dock.Avalonia.Controls;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm;
using Dock.Model.Mvvm.Controls;
using S3Pane.App.ViewModels;

namespace S3Pane.App.Docking;

public sealed class MainDockFactory : Factory
{
    public AccountExplorerToolViewModel AccountExplorer { get; }
    public TransferQueueToolViewModel TransferQueue { get; }
    public ObjectPreviewToolViewModel ObjectPreview { get; }
    public ObjectHeadersToolViewModel ObjectHeaders { get; }
    public VersionsToolViewModel VersionsInspector { get; }
    public PermissionsToolViewModel PermissionsInspector { get; }
    public EventLogToolViewModel EventLog { get; }

    public ProportionalDock DocumentsSplitDock { get; private set; } = null!;
    public DocumentDock LeftDocumentDock { get; private set; } = null!;
    public DocumentDock RightDocumentDock { get; private set; } = null!;
    public ProportionalDockSplitter SplitDockSplitter { get; private set; } = null!;
    public ToolDock BottomToolDock { get; private set; } = null!;
    public IRootDock RootLayout { get; private set; } = null!;

    public bool IsSplitPaneEnabled { get; private set; }
    public ObjectBrowserTabViewModel? LastFocusedTab { get; private set; }

    public event Action<ObjectBrowserTabViewModel>? TabClosed;

    public void MarkTabFocused(ObjectBrowserTabViewModel? tab)
    {
        if (tab is not null && IsTabOpen(tab))
        {
            LastFocusedTab = tab;
        }
    }

    public bool IsTabOpen(ObjectBrowserTabViewModel tab) =>
        (LeftDocumentDock.VisibleDockables?.Contains(tab) == true) ||
        (IsSplitPaneEnabled && RightDocumentDock.VisibleDockables?.Contains(tab) == true);

    public MainDockFactory(
        AccountExplorerToolViewModel accountExplorer,
        TransferQueueToolViewModel transferQueue,
        ObjectPreviewToolViewModel objectPreview,
        ObjectHeadersToolViewModel objectHeaders,
        VersionsToolViewModel versionsInspector,
        PermissionsToolViewModel permissionsInspector,
        EventLogToolViewModel eventLog)
    {
        AccountExplorer = accountExplorer;
        TransferQueue = transferQueue;
        ObjectPreview = objectPreview;
        ObjectHeaders = objectHeaders;
        VersionsInspector = versionsInspector;
        PermissionsInspector = permissionsInspector;
        EventLog = eventLog;
    }

    public override IRootDock CreateLayout()
    {
        var leftToolDock = new ToolDock
        {
            Id = "LeftToolDock",
            Title = "Explorer",
            Alignment = Alignment.Left,
            Proportion = 0.24,
            IsCollapsable = false,
            ActiveDockable = AccountExplorer,
            VisibleDockables = CreateList<IDockable>(AccountExplorer)
        };

        LeftDocumentDock = new DocumentDock
        {
            Id = "LeftDocumentDock",
            Title = "Pane A",
            Proportion = 1.0,
            IsCollapsable = false,
            CanCreateDocument = false,
            VisibleDockables = CreateList<IDockable>()
        };

        RightDocumentDock = new DocumentDock
        {
            Id = "RightDocumentDock",
            Title = "Pane B",
            Proportion = 0.5,
            IsCollapsable = false,
            CanCreateDocument = false,
            VisibleDockables = CreateList<IDockable>()
        };

        SplitDockSplitter = new ProportionalDockSplitter
        {
            Id = "DocumentsSplitSplitter"
        };

        DocumentsSplitDock = new ProportionalDock
        {
            Id = "DocumentsSplitDock",
            Orientation = Orientation.Horizontal,
            Proportion = 0.67,
            IsCollapsable = false,
            VisibleDockables = CreateList<IDockable>(LeftDocumentDock)
        };

        BottomToolDock = new ToolDock
        {
            Id = "BottomToolDock",
            Title = "Inspector",
            Alignment = Alignment.Bottom,
            Proportion = 0.33,
            IsCollapsable = false,
            ActiveDockable = TransferQueue,
            VisibleDockables = CreateList<IDockable>(
                TransferQueue,
                ObjectPreview,
                ObjectHeaders,
                VersionsInspector,
                PermissionsInspector,
                EventLog)
        };

        var centerVerticalDock = new ProportionalDock
        {
            Id = "CenterVerticalDock",
            Orientation = Orientation.Vertical,
            Proportion = 0.76,
            IsCollapsable = false,
            VisibleDockables = CreateList<IDockable>(
                DocumentsSplitDock,
                new ProportionalDockSplitter { Id = "CenterBottomSplitter" },
                BottomToolDock)
        };

        var mainLayout = new ProportionalDock
        {
            Id = "MainProportionalDock",
            Orientation = Orientation.Horizontal,
            IsCollapsable = false,
            VisibleDockables = CreateList<IDockable>(
                leftToolDock,
                new ProportionalDockSplitter { Id = "LeftMainSplitter" },
                centerVerticalDock)
        };

        var root = CreateRootDock();
        root.Id = "RootDock";
        root.IsCollapsable = false;
        root.DefaultDockable = mainLayout;
        root.ActiveDockable = mainLayout;
        root.VisibleDockables = CreateList<IDockable>(mainLayout);

        RootLayout = root;
        return root;
    }

    public override void InitLayout(IDockable layout)
    {
        HostWindowLocator = new Dictionary<string, Func<IHostWindow?>>
        {
            [nameof(IDockWindow)] = () => new HostWindow()
        };

        base.InitLayout(layout);
    }

    public void EnsureSplitPaneVisible()
    {
        if (IsSplitPaneEnabled)
        {
            return;
        }

        LeftDocumentDock.Proportion = 0.5;
        RightDocumentDock.Proportion = 0.5;
        DocumentsSplitDock.VisibleDockables ??= CreateList<IDockable>();

        if (!DocumentsSplitDock.VisibleDockables.Contains(SplitDockSplitter))
        {
            AddDockable(DocumentsSplitDock, SplitDockSplitter);
        }

        if (!DocumentsSplitDock.VisibleDockables.Contains(RightDocumentDock))
        {
            AddDockable(DocumentsSplitDock, RightDocumentDock);
        }

        IsSplitPaneEnabled = true;
    }

    public bool ToggleSplitPane()
    {
        if (!IsSplitPaneEnabled)
        {
            EnsureSplitPaneVisible();
            return true;
        }

        // Move any open right-pane tabs back into the left pane so no work is lost
        var rightTabs = RightDocumentDock.VisibleDockables?.ToList() ?? [];
        foreach (var tab in rightTabs)
        {
            RemoveDockable(tab, collapse: false);
            AddDockable(LeftDocumentDock, tab);
            SetActiveDockable(tab);
        }

        if (DocumentsSplitDock.VisibleDockables?.Contains(RightDocumentDock) == true)
        {
            RemoveDockable(RightDocumentDock, collapse: false);
        }

        if (DocumentsSplitDock.VisibleDockables?.Contains(SplitDockSplitter) == true)
        {
            RemoveDockable(SplitDockSplitter, collapse: false);
        }

        LeftDocumentDock.Proportion = 1.0;
        IsSplitPaneEnabled = false;
        return false;
    }

    public ObjectBrowserTabViewModel? FindOpenTab(Guid accountId, string bucketName, bool useRightPane)
    {
        if (useRightPane && !IsSplitPaneEnabled)
        {
            return null;
        }

        var targetDock = useRightPane ? RightDocumentDock : LeftDocumentDock;
        return targetDock.VisibleDockables?
            .OfType<ObjectBrowserTabViewModel>()
            .FirstOrDefault(t =>
                t.Account.Id == accountId &&
                t.BucketName.Equals(bucketName, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsRightPaneFocused()
    {
        if (!IsSplitPaneEnabled)
        {
            return false;
        }

        var active = GetActiveTab();
        return active is not null && RightDocumentDock.VisibleDockables?.Contains(active) == true;
    }

    public (ObjectBrowserTabViewModel Tab, bool IsRightPane)? FindOpenTabAnyPane(
        Guid accountId,
        string bucketName,
        bool preferRightPane)
    {
        var primary = FindOpenTab(accountId, bucketName, preferRightPane);
        if (primary is not null)
        {
            return (primary, preferRightPane);
        }

        var secondary = FindOpenTab(accountId, bucketName, !preferRightPane);
        if (secondary is not null)
        {
            return (secondary, !preferRightPane);
        }

        return null;
    }

    public void FocusExistingTab(ObjectBrowserTabViewModel tab, bool useRightPane)
    {
        if (useRightPane)
        {
            EnsureSplitPaneVisible();
        }

        var targetDock = useRightPane ? RightDocumentDock : LeftDocumentDock;
        SetActiveDockable(tab);
        SetFocusedDockable(targetDock, tab);
        LastFocusedTab = tab;
    }

    public void OpenDocumentTab(ObjectBrowserTabViewModel tab, bool useRightPane)
    {
        if (useRightPane)
        {
            EnsureSplitPaneVisible();
        }

        var targetDock = useRightPane ? RightDocumentDock : LeftDocumentDock;
        AddDockable(targetDock, tab);
        SetActiveDockable(tab);
        SetFocusedDockable(targetDock, tab);
        LastFocusedTab = tab;
    }

    public override void CloseDockable(IDockable? dockable)
    {
        ObjectBrowserTabViewModel? closedTab = null;
        if (dockable is ObjectBrowserTabViewModel tab)
        {
            closedTab = tab;
            if (ReferenceEquals(LastFocusedTab, tab))
            {
                LastFocusedTab = null;
            }

            tab.Cleanup();
        }

        base.CloseDockable(dockable!);

        if (closedTab is not null)
        {
            TabClosed?.Invoke(closedTab);
        }
    }

    public void CloseTabsMatching(Func<ObjectBrowserTabViewModel, bool> predicate)
    {
        var toClose = new List<ObjectBrowserTabViewModel>();
        if (LeftDocumentDock.VisibleDockables is { } leftTabs)
        {
            toClose.AddRange(leftTabs.OfType<ObjectBrowserTabViewModel>().Where(predicate));
        }

        if (RightDocumentDock.VisibleDockables is { } rightTabs)
        {
            toClose.AddRange(rightTabs.OfType<ObjectBrowserTabViewModel>().Where(predicate));
        }

        foreach (var tab in toClose)
        {
            CloseDockable(tab);
        }
    }

    public void CleanupAllOpenTabs()
    {
        if (LeftDocumentDock.VisibleDockables is { } leftTabs)
        {
            foreach (var tab in leftTabs.OfType<ObjectBrowserTabViewModel>().ToList())
            {
                tab.Cleanup();
            }
        }

        if (RightDocumentDock.VisibleDockables is { } rightTabs)
        {
            foreach (var tab in rightTabs.OfType<ObjectBrowserTabViewModel>().ToList())
            {
                tab.Cleanup();
            }
        }
    }

    public ObjectBrowserTabViewModel? GetActiveTab()
    {
        if (RootLayout.FocusedDockable is ObjectBrowserTabViewModel focused && IsTabOpen(focused))
        {
            LastFocusedTab = focused;
            return focused;
        }

        if (LastFocusedTab is { } last && IsTabOpen(last))
        {
            // Ensure LastFocusedTab is still the active tab of its pane
            var inLeft = LeftDocumentDock.VisibleDockables?.Contains(last) == true;
            var inRight = IsSplitPaneEnabled && RightDocumentDock.VisibleDockables?.Contains(last) == true;
            if ((inLeft && ReferenceEquals(LeftDocumentDock.ActiveDockable, last)) ||
                (inRight && ReferenceEquals(RightDocumentDock.ActiveDockable, last)))
            {
                return last;
            }
        }

        if (LeftDocumentDock.ActiveDockable is ObjectBrowserTabViewModel leftActive)
        {
            return leftActive;
        }

        if (IsSplitPaneEnabled && RightDocumentDock.ActiveDockable is ObjectBrowserTabViewModel rightActive)
        {
            return rightActive;
        }

        return null;
    }

    public ObjectBrowserTabViewModel? GetOppositeActiveTab(ObjectBrowserTabViewModel currentTab)
    {
        if (!IsSplitPaneEnabled)
        {
            return null;
        }

        var inLeft = LeftDocumentDock.VisibleDockables?.Contains(currentTab) == true;
        var inRight = RightDocumentDock.VisibleDockables?.Contains(currentTab) == true;

        if (inLeft)
        {
            return RightDocumentDock.ActiveDockable as ObjectBrowserTabViewModel;
        }

        if (inRight)
        {
            return LeftDocumentDock.ActiveDockable as ObjectBrowserTabViewModel;
        }

        return null;
    }

    /// <summary>
    /// Resolves the currently active tabs in the Left and Right document panes,
    /// supporting both the built-in Split Pane toggle and any manual Dock drag-splits.
    /// </summary>
    public (ObjectBrowserTabViewModel? LeftTab, ObjectBrowserTabViewModel? RightTab) GetSplitPaneActiveTabs()
    {
        var leftTab = ResolveActiveTabInDock(LeftDocumentDock);
        var rightTab = IsSplitPaneEnabled ? ResolveActiveTabInDock(RightDocumentDock) : null;

        if (leftTab is not null && rightTab is not null)
        {
            return (leftTab, rightTab);
        }

        // Also discover any DocumentDocks created dynamically via Dock drag-splitting
        var allDocDocks = new List<IDocumentDock>();
        CollectDocumentDocks(DocumentsSplitDock, allDocDocks);
        var activeTabs = allDocDocks
            .Select(ResolveActiveTabInDock)
            .Where(t => t is not null)
            .Distinct()
            .Cast<ObjectBrowserTabViewModel>()
            .ToList();

        if (activeTabs.Count >= 2)
        {
            return (activeTabs[0], activeTabs[1]);
        }

        return (leftTab ?? activeTabs.FirstOrDefault(), rightTab);
    }

    private static ObjectBrowserTabViewModel? ResolveActiveTabInDock(IDocumentDock dock) =>
        dock.ActiveDockable as ObjectBrowserTabViewModel
        ?? dock.VisibleDockables?.OfType<ObjectBrowserTabViewModel>().FirstOrDefault();

    private static void CollectDocumentDocks(IDockable? node, List<IDocumentDock> result)
    {
        if (node is null) return;
        if (node is IDocumentDock docDock)
        {
            result.Add(docDock);
            return;
        }

        if (node is IDock container && container.VisibleDockables is { } children)
        {
            foreach (var child in children)
            {
                CollectDocumentDocks(child, result);
            }
        }
    }
}
