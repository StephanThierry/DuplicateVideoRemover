using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using deepduplicates;

namespace DuplicateVideoRemover.Desktop.ViewModels;

/// <summary>The Re-encode queue screen: the encode queue with the video being encoded, the ones waiting and the finished ones.</summary>
public partial class EncodeQueueViewModel : ObservableObject
{
    private readonly AppController app;
    private readonly EncodeEngine engine;
    private readonly MainViewModel main;
    private Action? confirmed;                       // what "yes" does in the open confirmation
    private CancellationTokenSource? toastTimer;
    private readonly Dictionary<string, EncodeQueueRow> rows = new();
    private IReadOnlyList<EncodeItemInfo> lastItems = Array.Empty<EncodeItemInfo>();
    private FinishedSortColumn finishedSort = FinishedSortColumn.Status;
    private bool finishedSortDescending = true;
    private int applyQueued;
    private string logKey = "";

    public ObservableCollection<EncodeQueueRow> RunningItems { get; } = new();
    public ObservableCollection<EncodeQueueRow> Waiting { get; } = new();
    public ObservableCollection<EncodeQueueRow> Finished { get; } = new();
    public ObservableCollection<WorkerEndpointOption> WorkerEndpoints { get; } = new();
    private readonly Dictionary<string, bool> selectedEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private const string LocalEndpointId = "local";
    private CoordinatorClient? coordinator;
    private bool showingRemote;
    private bool hybridActive;
    private bool dispatchingExternal;
    private bool pullingForLocal;
    private EncodeProgress? lastRemote;
    private EncodeProgress? lastSnapshot;
    public EncodeProgress CurrentSnapshot => lastSnapshot ?? engine.Current;
    public event Action? QueueChanged;
    private IReadOnlyList<WorkerStatusInfo> remoteWorkers = Array.Empty<WorkerStatusInfo>();

    /// <summary>Set by the view: opens a folder in the file manager.</summary>
    public Func<string, Task>? OpenFolder { get; set; }

    [ObservableProperty] private EncodeQueueRow? current;
    [ObservableProperty] private string workersSummary = "";
    [ObservableProperty] private bool hasWorkers;
    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private bool canStart;
    [ObservableProperty] private bool hasWaiting;
    [ObservableProperty] private bool hasFinished;
    [ObservableProperty] private bool hasDeleted;
    [ObservableProperty] private bool isEmpty = true;
    // An empty or collapsed list shrinks to its header, so the other one gets the room
    [ObservableProperty] private GridLength waitingRowHeight = GridLength.Auto;
    [ObservableProperty] private GridLength finishedRowHeight = GridLength.Auto;

    // Compact view: no pictures anywhere, the lists are tables. The sections can be collapsed to their header.
    [ObservableProperty] private bool compact;
    [ObservableProperty] private bool waitingExpanded = true;
    [ObservableProperty] private bool finishedExpanded = true;
    /// <summary>When on (default), waiting videos are ordered local-only first, then LAN/NAS, longest/largest first.</summary>
    [ObservableProperty] private bool optimizeEncodingOrder = true;
    public bool ShowCurrentFull => HasCurrent && !Compact;
    public bool ShowCurrentCompact => HasCurrent && Compact;
    public bool ShowWaitingFull => HasWaiting && WaitingExpanded && !Compact;
    public bool ShowWaitingCompact => HasWaiting && WaitingExpanded && Compact;
    public bool ShowWaitingEmpty => !HasWaiting && WaitingExpanded;
    public bool ShowFinishedFull => HasFinished && FinishedExpanded && !Compact;
    public bool ShowFinishedCompact => HasFinished && FinishedExpanded && Compact;
    public bool ShowFinishedEmpty => !HasFinished && FinishedExpanded;

    partial void OnCompactChanged(bool value) => ViewChanged();
    partial void OnWaitingExpandedChanged(bool value) => ViewChanged();
    partial void OnFinishedExpandedChanged(bool value) => ViewChanged();
    partial void OnHasWaitingChanged(bool value) => ViewChanged();
    partial void OnHasFinishedChanged(bool value) => ViewChanged();
    partial void OnOptimizeEncodingOrderChanged(bool value)
    {
        if (value) engine.OptimizeQueuedOrder();
    }

    // Which parts are shown follows these few switches
    private void ViewChanged()
    {
        foreach (var name in new[] { nameof(ShowCurrentFull), nameof(ShowCurrentCompact), nameof(ShowWaitingFull), nameof(ShowWaitingCompact),
                                     nameof(ShowWaitingEmpty), nameof(ShowFinishedFull), nameof(ShowFinishedCompact), nameof(ShowFinishedEmpty) })
            OnPropertyChanged(name);
        WaitingRowHeight = HasWaiting && WaitingExpanded ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        FinishedRowHeight = HasFinished && FinishedExpanded ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
    }

    [RelayCommand] private void ToggleWaiting() => WaitingExpanded = !WaitingExpanded;
    [RelayCommand] private void ToggleFinished() => FinishedExpanded = !FinishedExpanded;
    [ObservableProperty] private string headline = "Nothing in the queue";
    [ObservableProperty] private string left = "";
    [ObservableProperty] private string totals = "";
    [ObservableProperty] private string saved = "";
    [ObservableProperty] private string elapsed = "0:00";
    [ObservableProperty] private double percent;
    [ObservableProperty] private string percentText = "";
    [ObservableProperty] private string error = "";
    [ObservableProperty] private string waitingTitle = "Waiting";
    [ObservableProperty] private string finishedTitle = "Finished";
    [ObservableProperty] private string videoHeader = "Video";
    [ObservableProperty] private string statusHeader = "Status ▾";
    [ObservableProperty] private string originalHeader = "Original";
    [ObservableProperty] private string newFileHeader = "New file";
    [ObservableProperty] private string savedHeader = "Saved";
    public bool SortByVideo => finishedSort == FinishedSortColumn.Video;
    public bool SortByStatus => finishedSort == FinishedSortColumn.Status;
    public bool SortByOriginal => finishedSort == FinishedSortColumn.Original;
    public bool SortByNewFile => finishedSort == FinishedSortColumn.NewFile;
    public bool SortBySaved => finishedSort == FinishedSortColumn.Saved;
    [ObservableProperty] private string log = "";
    /// <summary>The number shown on the sidebar item: videos waiting or being encoded (empty when none).</summary>
    [ObservableProperty] private string badge = "";
    [ObservableProperty] private bool hasBadge;

    public bool HasCurrent => Current != null;
    public bool HasError => Error.Length > 0;
    partial void OnCurrentChanged(EncodeQueueRow? value) { OnPropertyChanged(nameof(HasCurrent)); ViewChanged(); }
    partial void OnErrorChanged(string value) => OnPropertyChanged(nameof(HasError));

    // A confirmation before deleting the original or replacing an incomplete new file
    [ObservableProperty] private bool confirmVisible;
    [ObservableProperty] private string confirmTitle = "";
    [ObservableProperty] private string confirmText = "";
    [ObservableProperty] private string confirmButton = "";
    [ObservableProperty] private string? toast;

    public EncodeQueueViewModel(AppController app, MainViewModel main)
    {
        this.app = app;
        engine = app.Encoder;
        this.main = main;
        // Progress arrives a few times a second from a background thread: show only the latest, once per UI turn
        engine.ProgressChanged += _ =>
        {
            if (Interlocked.Exchange(ref applyQueued, 1) == 1) return;
            Dispatcher.UIThread.Post(() =>
            {
                Volatile.Write(ref applyQueued, 0);
                if (!showingRemote)
                {
                    var snapshot = lastRemote != null && lastRemote.Items.Count > 0
                        ? MergeLocalAndRemote(engine.Current, lastRemote)
                        : engine.Current;
                    Apply(snapshot, remoteWorkers);
                }
            });
        };
        Apply(engine.Current);
        _ = StartCoordinatorPollingAsync();
    }

    private async Task StartCoordinatorPollingAsync()
    {
        try
        {
            coordinator = await CoordinatorClient.DiscoverAsync();
            if (coordinator == null) return;
            while (true)
            {
                try
                {
                    var remote = await coordinator.GetQueueAsync();
                    if (remote != null)
                        Dispatcher.UIThread.Post(() =>
                        {
                            lastRemote = remote;
                            remoteWorkers = remote.Workers;
                            bool shouldDispatch = hybridActive || (engine.Current.Running && !engine.Current.Halted);
                            if (engine.Current.Items.Count > 0 && remote.Items.Count > 0)
                            {
                                showingRemote = false;
                                Apply(MergeLocalAndRemote(engine.Current, remote), remoteWorkers);
                                if (shouldDispatch)
                                {
                                    _ = DispatchAvailableToExternalAsync(reserveForLocal: false);
                                    _ = PullOneRemoteForLocalIfIdleAsync();
                                }
                            }
                            else if (engine.Current.Items.Count > 0 || remote.Items.Count == 0)
                            {
                                showingRemote = false;
                                Apply(engine.Current, remoteWorkers);
                                if (shouldDispatch)
                                {
                                    _ = DispatchAvailableToExternalAsync(reserveForLocal: false);
                                    _ = PullOneRemoteForLocalIfIdleAsync();
                                }
                            }
                            else
                            {
                                showingRemote = true;
                                Apply(remote);
                            }
                        });
                }
                catch { }
                await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
        catch { }
    }

    private static EncodeProgress MergeLocalAndRemote(EncodeProgress local, EncodeProgress remote)
    {
        var byPath = new Dictionary<string, int>(EncodeProgress.PathComparer);
        var combined = local.Items.ToList();
        for (int idx = 0; idx < combined.Count; idx++)
            byPath[combined[idx].Path] = idx;

        foreach (var r in remote.Items)
        {
            if (!byPath.TryGetValue(r.Path, out int existingIdx))
            {
                byPath[r.Path] = combined.Count;
                combined.Add(r);
            }
            else
            {
                var cur = combined[existingIdx];
                if (cur.Status != EncodeItemStatus.Running
                    && (r.Status == EncodeItemStatus.Running
                        || (r.FinishedUtc ?? DateTime.MinValue) > (cur.FinishedUtc ?? DateTime.MinValue)))
                {
                    combined[existingIdx] = r;
                }
            }
        }
        bool anyRunning = local.Running || remote.Running || combined.Any(i => i.Status == EncodeItemStatus.Running);
        double totalDuration = combined.Sum(i => (double)Math.Max(0, i.DurationSeconds));
        double doneDuration = combined.Sum(i => i.IsFinished ? Math.Max(0, i.DurationSeconds)
            : i.Status == EncodeItemStatus.Running ? Math.Max(0, i.DurationSeconds) * Math.Clamp(i.Fraction, 0, 1) : 0);
        double fraction = totalDuration > 0 ? Math.Clamp(doneDuration / totalDuration, 0, 1) : 0;
        bool includeLocalSlot = local.AllowLocalEncode && (local.Running || combined.Any(i => i.Status == EncodeItemStatus.Running && !i.IsExternal));
        TimeSpan? remaining = anyRunning
            ? EncodeProgress.EstimateRemaining(combined, remote.Workers, includeLocalSlot)
            : null;
        return local with
        {
            Items = combined,
            Workers = remote.Workers,
            Running = anyRunning,
            Fraction = fraction,
            Elapsed = local.Elapsed > remote.Elapsed ? local.Elapsed : remote.Elapsed,
            Remaining = remaining
        };
    }

    private async Task DispatchAvailableToExternalAsync(bool reserveForLocal)
    {
        bool canDispatch = hybridActive || (engine.Current.Running && !engine.Current.Halted);
        if (coordinator == null || !canDispatch || dispatchingExternal) return;

        var selectedExternal = WorkerEndpoints.Where(w => !w.IsLocal && w.IsSelected && w.IsOnline && !w.IsPaused).ToList();
        if (selectedExternal.Count == 0) return;

        int remoteQueued = lastRemote?.QueuedCount ?? 0;
        int freeSlots = selectedExternal.Sum(w => Math.Max(0, w.Concurrency - w.BusySlots)) - remoteQueued;
        if (freeSlots <= 0) return;

        var queued = engine.Current.Items
            .Where(i => i.Status == EncodeItemStatus.Queued && PathMapper.IsLanAccessible(i.Path))
            .ToList();
        if (reserveForLocal && queued.Count > 0)
        {
            var firstOverall = engine.Current.Items.FirstOrDefault(i => i.Status == EncodeItemStatus.Queued);
            if (firstOverall != null && string.Equals(firstOverall.Id, queued[0].Id, StringComparison.Ordinal))
                queued.RemoveAt(0);
        }
        var batch = new List<EncodeItemInfo>();
        foreach (var item in queued.Take(freeSlots))
        {
            if (engine.Remove(item.Id))
                batch.Add(item);
        }
        if (batch.Count == 0) return;

        hybridActive = true;
        dispatchingExternal = true;
        var cands = batch.Select(i => new EncodeCandidate
        {
            Id = i.VideoId,
            Path = i.Path,
            SizeBytes = i.SizeBytes,
            DurationSeconds = i.DurationSeconds
        }).ToList();
        var settings = app.Settings.EncodeOrDefault();
        try
        {
            await coordinator.EnqueueAsync(cands, settings, start: true);
        }
        catch (Exception ex)
        {
            engine.Enqueue(cands, settings);
            Dispatcher.UIThread.Post(() => Report(new($"Could not send job to external worker: {ex.Message}", "")));
        }
        finally
        {
            dispatchingExternal = false;
        }
    }

    private async Task PullOneRemoteForLocalIfIdleAsync()
    {
        if (coordinator == null || pullingForLocal) return;
        bool useLocal = WorkerEndpoints.Any(w => w.IsLocal && w.IsSelected);
        if (!useLocal || engine.Current.Running || engine.Current.QueuedCount > 0) return;

        var remoteQueued = lastRemote?.Items.Where(i => i.Status == EncodeItemStatus.Queued).ToList();
        if (remoteQueued == null || remoteQueued.Count == 0) return;

        var target = remoteQueued.FirstOrDefault(i => System.IO.File.Exists(PathMapper.ToLocal(i.Path))) ?? remoteQueued[0];
        pullingForLocal = true;
        try
        {
            bool removed = await coordinator.RemoveJobAsync(target.Id);
            if (!removed) return;
            var cand = new EncodeCandidate
            {
                Id = target.VideoId,
                Path = target.Path,
                SizeBytes = target.SizeBytes,
                DurationSeconds = target.DurationSeconds
            };
            engine.Enqueue(new[] { cand }, app.Settings.EncodeOrDefault());
            engine.Start();
            Dispatcher.UIThread.Post(() => ShowToast($"Picked up {System.IO.Path.GetFileName(target.Path)} locally.", 5000));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ShowToast($"Could not pull remote job to local: {ex.Message}", 8000));
        }
        finally
        {
            pullingForLocal = false;
        }
    }

    private void Apply(EncodeProgress p, IReadOnlyList<WorkerStatusInfo>? workersOverride = null)
    {
        lastSnapshot = p;
        var items = p.Items;
        lastItems = items;
        var workerPhases = ExtractWorkerPhases(lastRemote?.Log);
        var remoteIds = new HashSet<string>(lastRemote?.Items.Select(r => r.Id) ?? Enumerable.Empty<string>());
        string remoteHost = coordinator != null && Uri.TryCreate(coordinator.BaseUrl, UriKind.Absolute, out var cu) ? cu.Host : "Server";
        var present = new HashSet<string>();
        foreach (var i in items)
        {
            present.Add(i.Id);
            if (!rows.TryGetValue(i.Id, out var row)) rows[i.Id] = row = new EncodeQueueRow(i, this);
            string? phase = i.IsExternal && i.Status == EncodeItemStatus.Running && i.Fps == 0 && i.Speed == 0
                && !string.IsNullOrEmpty(i.WorkerName)
                && workerPhases.TryGetValue(i.WorkerName, out var ph) ? ph : null;
            string? hostOverride = !i.IsExternal && remoteIds.Contains(i.Id) && !engine.Current.Items.Any(l => l.Id == i.Id) ? remoteHost : null;
            row.Update(i, phase, hostOverride);
        }
        foreach (var gone in rows.Keys.Where(k => !present.Contains(k)).ToList()) rows.Remove(gone);

        Sync(RunningItems, p.RunningItems.Select(i => rows[i.Id]).ToList());
        Sync(Waiting, items.Where(i => i.Status == EncodeItemStatus.Queued).Select(i => rows[i.Id]).ToList());
        SyncFinished(items);
        var running = p.Current;
        Current = running == null ? null : rows[running.Id];

        var workers = workersOverride is { Count: > 0 } ? workersOverride : p.Workers;
        SyncEndpoints(workers);

        IsRunning = p.Running;
        HasWaiting = p.QueuedCount > 0;
        UpdateCanStart();
        HasFinished = p.FinishedCount > 0;
        HasDeleted = items.Any(i => i.IsFinished && (i.OriginalDeleted || i.NewDeleted));
        IsEmpty = items.Count == 0;
        Headline = EncodeText.Headline(p);
        Left = EncodeText.Left(p);
        Totals = items.Count == 0 ? "" : EncodeText.Totals(p);
        Saved = EncodeText.Saved(p);
        Elapsed = Fmt.Time(p.Elapsed);
        Percent = p.Fraction * 100;
        PercentText = items.Count == 0 ? "" : (int)Math.Floor(p.Fraction * 100) + "%";
        Error = p.Error;
        WaitingTitle = $"Waiting ({p.QueuedCount:N0})";
        FinishedTitle = $"Finished ({p.FinishedCount:N0})";
        int pending = p.PendingCount;
        Badge = pending > 99 ? "99+" : pending.ToString();
        HasBadge = pending > 0;

        string key = p.Log.Count + "|" + (p.Log.Count > 0 ? p.Log[^1] : "");
        if (key != logKey) { logKey = key; Log = string.Join("\n", p.Log); }
        QueueChanged?.Invoke();
    }

    private static Dictionary<string, string> ExtractWorkerPhases(IReadOnlyList<string>? log)
    {
        var phases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (log == null) return phases;
        foreach (var line in log)
        {
            int start = line.IndexOf('[');
            int end = start >= 0 ? line.IndexOf(']', start + 1) : -1;
            if (start < 0 || end <= start) continue;
            string worker = line[(start + 1)..end].Trim();
            string msg = line[(end + 1)..].Trim();
            if (msg.Contains("Pre-loading", StringComparison.OrdinalIgnoreCase) || msg.Contains("Downloading via SMB", StringComparison.OrdinalIgnoreCase))
                phases[worker] = "Pre-loading from share";
            else if (msg.Contains("Uploading", StringComparison.OrdinalIgnoreCase))
                phases[worker] = "Uploading to share";
            else if (msg.Contains("Encoding", StringComparison.OrdinalIgnoreCase))
                phases.Remove(worker);
        }
        return phases;
    }

    // Brings a list in line with the wanted rows, touching only what differs (no reset, so scrolling stays put)
    private static void Sync(ObservableCollection<EncodeQueueRow> list, List<EncodeQueueRow> wanted)
    {
        if (list.Count == wanted.Count && list.SequenceEqual(wanted)) return;
        var keep = new HashSet<EncodeQueueRow>(wanted);
        for (int i = list.Count - 1; i >= 0; i--) if (!keep.Contains(list[i])) list.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < list.Count && ReferenceEquals(list[i], wanted[i])) continue;
            int at = list.IndexOf(wanted[i]);
            if (at >= 0) list.Move(at, i); else list.Insert(i, wanted[i]);
        }
    }

    [RelayCommand]
    private void SortFinished(string column)
    {
        if (!Enum.TryParse<FinishedSortColumn>(column, out var target)) return;
        if (finishedSort == target)
            finishedSortDescending = !finishedSortDescending;
        else
        {
            finishedSort = target;
            finishedSortDescending = FinishedSort.DefaultDescending(target);
        }
        VideoHeader = FinishedSort.Header("Video", FinishedSortColumn.Video, finishedSort, finishedSortDescending);
        StatusHeader = FinishedSort.Header("Status", FinishedSortColumn.Status, finishedSort, finishedSortDescending);
        OriginalHeader = FinishedSort.Header("Original", FinishedSortColumn.Original, finishedSort, finishedSortDescending);
        NewFileHeader = FinishedSort.Header("New file", FinishedSortColumn.NewFile, finishedSort, finishedSortDescending);
        SavedHeader = FinishedSort.Header("Saved", FinishedSortColumn.Saved, finishedSort, finishedSortDescending);
        foreach (var name in new[] { nameof(SortByVideo), nameof(SortByStatus), nameof(SortByOriginal), nameof(SortByNewFile), nameof(SortBySaved) })
            OnPropertyChanged(name);
        SyncFinished(lastItems);
    }

    private void SyncFinished(IReadOnlyList<EncodeItemInfo> items) =>
        Sync(Finished, FinishedSort.Order(items.Where(i => i.IsFinished), finishedSort, finishedSortDescending).Select(i => rows[i.Id]).ToList());

    private void SyncEndpoints(IReadOnlyList<WorkerStatusInfo> externalWorkers)
    {
        var wanted = new List<(string Id, string Name, bool IsLocal, bool IsOnline, int Busy, int Concurrency, bool NativeSmb)>();
        int localBusy = engine.Current.Current != null ? 1 : 0;
        wanted.Add((LocalEndpointId, $"This PC ({Environment.MachineName})", true, true, localBusy, 1, true));
        foreach (var w in externalWorkers.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase))
            wanted.Add((w.WorkerId, w.Name, false, w.IsOnline, w.BusySlots, w.Concurrency, w.NativeSmb));

        var pausedById = externalWorkers.ToDictionary(w => w.WorkerId, w => w.IsPaused, StringComparer.OrdinalIgnoreCase);

        var wantedIds = new HashSet<string>(wanted.Select(w => w.Id), StringComparer.OrdinalIgnoreCase);
        for (int i = WorkerEndpoints.Count - 1; i >= 0; i--)
        {
            if (!wantedIds.Contains(WorkerEndpoints[i].Id))
                WorkerEndpoints.RemoveAt(i);
        }

        for (int i = 0; i < wanted.Count; i++)
        {
            var spec = wanted[i];
            bool isPaused = pausedById.TryGetValue(spec.Id, out var p) && p;
            var existing = WorkerEndpoints.FirstOrDefault(e => string.Equals(e.Id, spec.Id, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
            {
                bool isSelected = selectedEndpoints.TryGetValue(spec.Id, out var saved) ? saved : spec.IsOnline;
                existing = new WorkerEndpointOption(spec.Id, spec.Name, spec.IsLocal, isSelected, OnEndpointSelectionChanged, OnToggleWorkerPause);
                existing.Update(spec.Name, spec.IsOnline, spec.Busy, spec.Concurrency, isPaused, spec.NativeSmb);
                WorkerEndpoints.Insert(Math.Min(i, WorkerEndpoints.Count), existing);
            }
            else
            {
                existing.Update(spec.Name, spec.IsOnline, spec.Busy, spec.Concurrency, isPaused, spec.NativeSmb);
                int at = WorkerEndpoints.IndexOf(existing);
                if (at != i && i < WorkerEndpoints.Count)
                    WorkerEndpoints.Move(at, i);
            }
        }

        UpdateWorkersSummary();
    }

    private void OnEndpointSelectionChanged(string id, bool isSelected)
    {
        selectedEndpoints[id] = isSelected;
        UpdateWorkersSummary();
        if (isSelected && (hybridActive || (engine.Current.Running && !engine.Current.Halted)))
        {
            if (OptimizeEncodingOrder) engine.OptimizeQueuedOrder();
            _ = DispatchAvailableToExternalAsync(reserveForLocal: false);
        }
    }

    private void OnToggleWorkerPause(WorkerEndpointOption endpoint) => _ = ToggleWorkerPauseAsync(endpoint);

    private async Task ToggleWorkerPauseAsync(WorkerEndpointOption endpoint)
    {
        if (coordinator == null || endpoint.IsLocal) return;
        try
        {
            if (endpoint.IsPaused)
                await coordinator.ResumeWorkerAsync(endpoint.Id);
            else
                await coordinator.PauseWorkerAsync(endpoint.Id);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ShowToast($"Could not update worker state: {ex.Message}", 8000));
        }
    }

    private void UpdateWorkersSummary()
    {
        HasWorkers = WorkerEndpoints.Count > 0;
        int online = WorkerEndpoints.Count(w => w.IsOnline);
        int selected = WorkerEndpoints.Count(w => w.IsSelected);
        WorkersSummary = $"Workers ({online} online, {selected} selected):";
        UpdateCanStart();
    }

    private void UpdateCanStart()
    {
        bool hasAnyQueued = engine.Current.QueuedCount > 0 || (lastRemote?.QueuedCount ?? 0) > 0;
        bool localCanStart = WorkerEndpoints.Any(w => w.IsLocal && w.IsSelected)
            && !engine.Current.Running && hasAnyQueued;
        bool externalCanStart = coordinator != null
            && WorkerEndpoints.Any(w => !w.IsLocal && w.IsSelected && w.IsOnline && w.BusySlots < w.Concurrency)
            && hasAnyQueued;
        CanStart = (!IsRunning && HasWaiting) || localCanStart || externalCanStart;
    }

    [RelayCommand]
    private async Task Start()
    {
        bool useLocal = WorkerEndpoints.Any(w => w.IsLocal && w.IsSelected);
        bool useExternal = coordinator != null && WorkerEndpoints.Any(w => !w.IsLocal && w.IsSelected && w.IsOnline);

        if (!useLocal && !useExternal)
        {
            Report(new("Select at least one online worker endpoint before starting.", ""));
            return;
        }

        if (useLocal && !engine.Current.Running && engine.Current.QueuedCount == 0 && (lastRemote?.QueuedCount ?? 0) > 0)
        {
            hybridActive = useExternal;
            await PullOneRemoteForLocalIfIdleAsync();
            return;
        }

        if (showingRemote && coordinator != null)
        {
            hybridActive = false;
            await coordinator.StartAsync();
            return;
        }

        if (useLocal && !useExternal)
        {
            hybridActive = false;
            if (OptimizeEncodingOrder) engine.OptimizeQueuedOrder();
            engine.Start();
            return;
        }

        if (!useLocal && useExternal && coordinator != null)
        {
            hybridActive = false;
            if (OptimizeEncodingOrder) engine.OptimizeQueuedOrder();
            var localQueued = engine.Current.Items
                .Where(i => i.Status == EncodeItemStatus.Queued && PathMapper.IsLanAccessible(i.Path))
                .ToList();
            int totalQueued = engine.Current.Items.Count(i => i.Status == EncodeItemStatus.Queued);
            if (localQueued.Count > 0)
            {
                var cands = localQueued.Select(i => new EncodeCandidate
                {
                    Id = i.VideoId,
                    Path = i.Path,
                    SizeBytes = i.SizeBytes,
                    DurationSeconds = i.DurationSeconds
                }).ToList();
                await coordinator.EnqueueAsync(cands, app.Settings.EncodeOrDefault(), start: true);
                foreach (var item in localQueued)
                    engine.Remove(item.Id);
                if (localQueued.Count < totalQueued)
                    ShowToast($"Sent {Fmt.Plural(localQueued.Count, "LAN video", "LAN videos")} to external workers; {Fmt.Plural(totalQueued - localQueued.Count, "local-only video", "local-only videos")} stayed in the local queue.", 8000);
            }
            else if (totalQueued > 0)
            {
                ShowToast("None of the waiting videos are on a LAN-accessible path; select This PC to encode local folders.", 8000);
            }
            else
            {
                await coordinator.StartAsync();
            }
            return;
        }

        // Both local and external selected: run locally and feed free external slots from the same queue
        hybridActive = true;
        if (OptimizeEncodingOrder) engine.OptimizeQueuedOrder();
        bool wasRunning = engine.Current.Running;
        if (!wasRunning) engine.Start();
        await DispatchAvailableToExternalAsync(reserveForLocal: !wasRunning);
    }

    [RelayCommand]
    private async Task Stop()
    {
        bool stopRemote = showingRemote || hybridActive || (lastRemote?.Running ?? false);
        hybridActive = false;
        if (engine.Current.Running) engine.Stop();
        if (stopRemote && coordinator != null) await coordinator.StopAsync();
    }
    [RelayCommand]
    private async Task SkipCurrent()
    {
        if (engine.Current.Current != null)
        {
            engine.SkipCurrent();
            return;
        }
        var remoteRunning = lastRemote?.Current;
        if (remoteRunning != null && coordinator != null)
        {
            try { await coordinator.SkipJobAsync(remoteRunning.Id); }
            catch (Exception ex) { ShowToast($"Could not skip remote job: {ex.Message}", 8000); }
        }
    }

    [RelayCommand]
    private async Task ClearWaiting()
    {
        engine.ClearQueued();
        if (coordinator != null && (lastRemote?.QueuedCount ?? 0) > 0)
        {
            try { await coordinator.ClearWaitingAsync(); }
            catch (Exception ex) { ShowToast($"Could not clear remote waiting queue: {ex.Message}", 8000); }
        }
    }

    [RelayCommand]
    private async Task ClearDeleted()
    {
        engine.ClearDeleted();
        if (coordinator != null && lastRemote?.Items.Any(i => i.IsFinished && (i.OriginalDeleted || i.NewDeleted)) == true)
        {
            try { await coordinator.ClearDeletedAsync(); }
            catch (Exception ex) { ShowToast($"Could not clear deleted remote jobs: {ex.Message}", 8000); }
        }
    }

    [RelayCommand]
    private async Task ClearFinished()
    {
        engine.ClearFinished();
        if (coordinator != null && (lastRemote?.FinishedCount ?? 0) > 0)
        {
            try { await coordinator.ClearFinishedAsync(); }
            catch (Exception ex) { ShowToast($"Could not clear remote finished queue: {ex.Message}", 8000); }
        }
    }
    [RelayCommand] private void GoToEncode() => main.ShowEncode();

    // --- Delete the original (new file checked) / replace an incomplete new file: always asked first ---

    internal void AskDeleteWaiting(EncodeQueueRow row)
    {
        bool recoverable = app.CanRecover(row.OriginalPath);
        ConfirmTitle = recoverable ? "Move this video to the Recycle Bin?" : "Delete this video permanently?";
        ConfirmText = $"{row.FileName} ({row.Size})\n{row.Folder}\n\n"
                    + "This will remove it from the waiting queue and "
                    + (recoverable ? "move the file to the Recycle Bin." : "delete the file permanently (this location has no Recycle Bin).");
        ConfirmButton = recoverable ? "Move to Recycle Bin" : "Delete permanently";
        Ask(() =>
        {
            if (!engine.Remove(row.Id)) { Report(new("This video is no longer waiting in the queue.", "")); return; }
            var error = app.DeleteVideoFile(row.VideoId, row.OriginalPath);
            Report(error == null
                ? new("", recoverable ? $"Moved {row.FileName} to the Recycle Bin ({row.Size})." : $"Deleted {row.FileName} ({row.Size}) permanently.", recoverable)
                : new($"Could not delete {row.FileName}: {error}", ""));
        });
    }

    internal void AskDeleteRunning(EncodeQueueRow row)
    {
        bool recoverable = app.CanRecover(row.OriginalPath);
        ConfirmTitle = recoverable ? "Stop encoding and move to the Recycle Bin?" : "Stop encoding and delete permanently?";
        ConfirmText = $"{row.FileName} ({row.Size})\n{row.Folder}\n\n"
                    + "This will stop the current encode, delete the encoded output, and "
                    + (recoverable ? "move the original video to the Recycle Bin." : "delete the original video permanently (this location has no Recycle Bin).");
        ConfirmButton = recoverable ? "Stop and move to Recycle Bin" : "Stop and delete permanently";
        Ask(() => _ = DeleteRunningAsync(row.Id));
    }

    private async Task DeleteRunningAsync(string id)
    {
        var result = await app.DeleteRunningEncodeAsync(id);
        Dispatcher.UIThread.Post(() => Report(result));
    }

    internal void AskDeleteOriginal(EncodeQueueRow row)
    {
        bool recoverable = app.CanRecover(row.OriginalPath);
        bool onlyCopy = row.NewDeleted || row.IsFailed;
        ConfirmTitle = onlyCopy ? (recoverable ? "Move the last copy to the Recycle Bin?" : "Delete the last copy permanently?")
                     : recoverable ? "Move the original to the Recycle Bin?" : "Delete the original permanently?";
        ConfirmText = $"{row.FileName}\n{row.Folder}\n\n"
                    + (row.IsFailed ? $"Re-encoding failed, so there is no new file. This is the ONLY copy of the video ({row.Size}).\n"
                     : row.NewDeleted ? $"The new file has already been deleted. This is the LAST copy of the video ({row.Size}).\n"
                                      : $"Original: {row.Size}. New file: {row.NewSize}, checked: {row.CheckText}.\n")
                    + (recoverable ? "You can restore the original from the Recycle Bin." : "This location has no Recycle Bin (a network share, for example), so this can't be undone.");
        ConfirmButton = recoverable ? "Move to Recycle Bin" : "Delete permanently";
        Ask(() =>
        {
            if (app.Encoder.Find(row.Id) != null)
            {
                Report(app.DeleteOriginalAfterEncode(row.Id));
            }
            else
            {
                _ = DeleteRemoteOriginalAsync(row, recoverable);
            }
        });
    }

    private async Task DeleteRemoteOriginalAsync(EncodeQueueRow row, bool recoverable)
    {
        string localOriginal = PathMapper.ToLocal(row.OriginalPath);
        string localNew = PathMapper.ToLocal(row.NewPath);
        var remoteItem = lastRemote?.Items.FirstOrDefault(i => i.Id == row.Id);
        if (!row.IsFailed && !row.NewDeleted && remoteItem != null)
        {
            var created = new System.IO.FileInfo(localNew);
            if (!created.Exists || created.Length != remoteItem.OutputBytes)
            {
                Dispatcher.UIThread.Post(() => Report(new("The new file is not there or has changed since it was checked. The original is kept.", "")));
                return;
            }
        }

        string? error = System.IO.File.Exists(localOriginal)
            ? app.DeleteVideoFile(row.VideoId, localOriginal)
            : null;
        if (error != null)
        {
            Dispatcher.UIThread.Post(() => Report(new($"Could not delete {row.FileName}: {error}", "")));
            return;
        }

        MarkRemoteItemDeletedLocally(row.Id, originalDeleted: true, newDeleted: false);
        if (coordinator != null)
        {
            try { await coordinator.MarkOriginalDeletedAsync(row.Id); }
            catch (Exception ex) { Dispatcher.UIThread.Post(() => ShowToast($"Original deleted, but could not update coordinator: {ex.Message}", 8000)); }
        }
        Dispatcher.UIThread.Post(() => Report(new("", recoverable
            ? $"Moved {row.FileName} to the Recycle Bin ({row.Size})."
            : $"Deleted {row.FileName} ({row.Size}) permanently.", recoverable)));
    }

    internal void AskDeleteNew(EncodeQueueRow row)
    {
        bool recoverable = app.CanRecover(row.NewPath);
        ConfirmTitle = row.OriginalDeleted ? (recoverable ? "Move the last copy to the Recycle Bin?" : "Delete the last copy permanently?")
                     : recoverable ? "Move the new file to the Recycle Bin?" : "Delete the new file permanently?";
        ConfirmText = $"{row.NewFileName} ({row.NewSize})\n{row.Folder}\n\n"
                    + (row.CheckOk ? $"Checked: {row.CheckText}.\n" : $"It is incomplete: {row.CheckText}.\n")
                    + (row.OriginalDeleted ? "The original has already been deleted. This is the LAST copy of the video.\n"
                                           : $"The original ({row.Size}) is kept, and the video can be planned for re-encoding again.\n")
                    + (recoverable ? "You can restore the new file from the Recycle Bin." : "This location has no Recycle Bin (a network share, for example), so this can't be undone.");
        ConfirmButton = recoverable ? "Move to Recycle Bin" : "Delete permanently";
        Ask(() =>
        {
            if (app.Encoder.Find(row.Id) != null)
                Report(app.DeleteNewFile(row.Id));
            else
                _ = DeleteRemoteNewAsync(row);
        });
    }

    private async Task DeleteRemoteNewAsync(EncodeQueueRow row)
    {
        string localNew = PathMapper.ToLocal(row.NewPath);
        bool recoverable;
        try
        {
            recoverable = System.IO.File.Exists(localNew) ? RecycleBin.Delete(localNew) : true;
        }
        catch (Exception e)
        {
            Dispatcher.UIThread.Post(() => Report(new($"Could not delete {row.NewFileName}: {e.Message}", "")));
            return;
        }

        MarkRemoteItemDeletedLocally(row.Id, originalDeleted: false, newDeleted: true);
        if (coordinator != null)
        {
            try { await coordinator.MarkNewDeletedAsync(row.Id); }
            catch (Exception ex) { Dispatcher.UIThread.Post(() => ShowToast($"New file deleted, but could not update coordinator: {ex.Message}", 8000)); }
        }
        string kept = row.OriginalDeleted ? " That was the last copy." : " The original is kept.";
        Dispatcher.UIThread.Post(() => Report(new("", recoverable
            ? $"Moved {row.NewFileName} to the Recycle Bin ({row.NewSize})." + kept
            : $"Deleted {row.NewFileName} ({row.NewSize}) permanently: this location has no Recycle Bin." + kept, recoverable)));
    }

    internal void AskReplace(EncodeQueueRow row)
    {
        bool recoverable = app.CanRecover(row.NewPath);
        ConfirmTitle = "Replace the incomplete new file?";
        ConfirmText = $"{row.NewFileName} ({row.NewSize}) is incomplete: {row.CheckText}.\n\nIt will be "
                    + (recoverable ? "moved to the Recycle Bin" : "deleted permanently (this location has no Recycle Bin)")
                    + " and the video encoded again. The original is not touched.";
        ConfirmButton = "Replace and encode again";
        Ask(() =>
        {
            if (app.Encoder.Find(row.Id) != null)
                Report(app.ReplaceIncomplete(row.Id));
            else
                _ = ReplaceRemoteIncompleteAsync(row);
        });
    }

    private async Task ReplaceRemoteIncompleteAsync(EncodeQueueRow row)
    {
        string localNew = PathMapper.ToLocal(row.NewPath);
        bool recoverable;
        try
        {
            recoverable = System.IO.File.Exists(localNew) ? RecycleBin.Delete(localNew) : true;
        }
        catch (Exception e)
        {
            Dispatcher.UIThread.Post(() => Report(new($"Could not remove {row.NewFileName}: {e.Message}", "")));
            return;
        }

        if (coordinator != null)
        {
            try { await coordinator.RetryJobAsync(row.Id); }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => Report(new($"Removed incomplete file, but could not re-queue on coordinator: {ex.Message}", "")));
                return;
            }
        }
        Dispatcher.UIThread.Post(() => Report(new("",
            $"Removed the incomplete {row.NewFileName} ({row.NewSize}"
            + (recoverable ? ", in the Recycle Bin" : ", deleted for good") + ") and queued the video again.", recoverable)));
    }

    private void MarkRemoteItemDeletedLocally(string id, bool originalDeleted, bool newDeleted)
    {
        if (lastRemote == null) return;
        var updated = lastRemote.Items.Select(i =>
            i.Id == id
                ? i with { OriginalDeleted = i.OriginalDeleted || originalDeleted, NewDeleted = i.NewDeleted || newDeleted }
                : i).ToList();
        lastRemote = lastRemote with { Items = updated };
        Dispatcher.UIThread.Post(() =>
        {
            var snapshot = showingRemote
                ? lastRemote
                : MergeLocalAndRemote(engine.Current, lastRemote);
            Apply(snapshot, remoteWorkers);
        });
    }

    /// <summary>"Confirm before deleting" (on by default). When off, deleting and replacing happen at once, also where nothing can be restored.</summary>
    [ObservableProperty] private bool confirmDeletes = true;

    private void Ask(Action yes)
    {
        if (!ConfirmDeletes) { yes(); return; }
        confirmed = yes;
        ConfirmVisible = true;
    }

    private void Report(AppController.EncodeActionResult result) => ShowToast(result.Ok ? result.Message : result.Error, result.Ok ? 6000 : 12000);

    [RelayCommand] private void ConfirmYes() { var yes = confirmed; ConfirmVisible = false; confirmed = null; yes?.Invoke(); }
    [RelayCommand] private void ConfirmNo() { ConfirmVisible = false; confirmed = null; }

    private void ShowToast(string text, int ms)
    {
        Toast = text;
        toastTimer?.Cancel();
        toastTimer = new CancellationTokenSource();
        var token = toastTimer.Token;
        Task.Delay(ms, token).ContinueWith(t => { if (!t.IsCanceled) Dispatcher.UIThread.Post(() => Toast = null); });
    }

    /// <summary>Opens a video in the program the system uses for it. Marks finished items deleted if the folder is reachable and the file is gone.</summary>
    internal void Play(EncodeQueueRow row, bool isNew)
    {
        string localPath = PathMapper.ToLocal(isNew ? row.NewPath : row.OriginalPath);
        try
        {
            if (!System.IO.File.Exists(localPath))
            {
                bool isFinished = row.IsDone || row.IsIncomplete || row.IsFailed || row.IsSkipped;
                if (isFinished)
                    _ = HandleMissingFinishedFileAsync(row, isNew, localPath);
                else
                    ShowToast("The file is not there: " + localPath, 6000);
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(localPath) { UseShellExecute = true });
        }
        catch (Exception e) { ShowToast("Could not open the video: " + e.Message, 6000); }
    }

    private async Task HandleMissingFinishedFileAsync(EncodeQueueRow row, bool isNew, string localPath)
    {
        bool missing = await Task.Run(() => EncodeEngine.IsMissing(localPath));
        if (!missing)
        {
            Dispatcher.UIThread.Post(() => ShowToast("The file is not there (folder cannot be reached): " + localPath, 6000));
            return;
        }

        if (engine.Find(row.Id) != null)
        {
            if (isNew) engine.MarkNewDeleted(row.Id);
            else engine.MarkOriginalDeleted(row.Id);
        }
        else
        {
            MarkRemoteItemDeletedLocally(row.Id, originalDeleted: !isNew, newDeleted: isNew);
            if (coordinator != null)
            {
                try
                {
                    if (isNew) await coordinator.MarkNewDeletedAsync(row.Id);
                    else await coordinator.MarkOriginalDeletedAsync(row.Id);
                }
                catch (Exception ex)
                {
                    Dispatcher.UIThread.Post(() => ShowToast($"Marked as deleted locally, but could not update coordinator: {ex.Message}", 8000));
                    return;
                }
            }
        }
        Dispatcher.UIThread.Post(() => ShowToast("The file is not there anymore — marked as deleted: " + localPath, 6000));
    }

    internal string NewShotPath(string id, int n) => engine.CheckShotPath(id, n);

    internal bool CanFetchRemoteShot(string id) => coordinator != null && IsRemoteItem(id);

    internal async Task<bool> DownloadRemoteCheckShotAsync(string id, int n)
    {
        if (coordinator == null) return false;
        var bytes = await coordinator.GetCheckShotAsync(id, n);
        if (bytes == null || bytes.Length == 0) return false;
        try
        {
            string dest = engine.CheckShotPath(id, n);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            await System.IO.File.WriteAllBytesAsync(dest, bytes);
            return true;
        }
        catch { return false; }
    }

    internal bool IsRemoteItem(string id) =>
        engine.Find(id) == null && lastRemote?.Items.Any(i => i.Id == id) == true;

    internal void Remove(EncodeQueueRow row)
    {
        if (IsRemoteItem(row.Id) && coordinator != null)
        {
            _ = RemoveRemoteAsync(row.Id);
            return;
        }
        engine.Remove(row.Id);
    }

    private async Task RemoveRemoteAsync(string id)
    {
        if (coordinator == null) return;
        try { await coordinator.RemoveJobAsync(id); }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => ShowToast($"Could not remove remote job: {ex.Message}", 8000)); }
    }

    /// <summary>Dragged in the waiting list: <paramref name="row"/> goes just before <paramref name="before"/> (null: to the end).</summary>
    public void MoveWaiting(EncodeQueueRow row, EncodeQueueRow? before)
    {
        if (ReferenceEquals(row, before)) return;
        engine.Move(row.Id, before?.Id);
    }

    internal void Retry(EncodeQueueRow row)
    {
        if (IsRemoteItem(row.Id) && coordinator != null)
        {
            _ = RetryRemoteAsync(row.Id);
            return;
        }
        engine.Retry(row.Id);
    }

    private async Task RetryRemoteAsync(string id)
    {
        if (coordinator == null) return;
        try { await coordinator.RetryJobAsync(id); }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => ShowToast($"Could not retry remote job: {ex.Message}", 8000)); }
    }

    internal void SkipRow(EncodeQueueRow row)
    {
        if (IsRemoteItem(row.Id) && coordinator != null)
        {
            _ = SkipRemoteAsync(row.Id);
            return;
        }
        engine.SkipCurrent();
    }

    private async Task SkipRemoteAsync(string id)
    {
        if (coordinator == null) return;
        try { await coordinator.SkipJobAsync(id); }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => ShowToast($"Could not skip remote job: {ex.Message}", 8000)); }
    }

    internal void RequeueRow(EncodeQueueRow row)
    {
        if (!IsRemoteItem(row.Id) || coordinator == null) return;
        _ = RequeueRemoteAsync(row.Id);
    }

    private async Task RequeueRemoteAsync(string id)
    {
        if (coordinator == null) return;
        try { await coordinator.RequeueJobAsync(id); }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => ShowToast($"Could not re-queue remote job: {ex.Message}", 8000)); }
    }

    internal void PullToLocal(EncodeQueueRow row)
    {
        if (!IsRemoteItem(row.Id) || coordinator == null) return;
        _ = PullToLocalAsync(row);
    }

    private async Task PullToLocalAsync(EncodeQueueRow row)
    {
        if (coordinator == null) return;
        var remoteItem = lastRemote?.Items.FirstOrDefault(i => i.Id == row.Id);
        if (remoteItem == null) return;
        try
        {
            bool removed = await coordinator.RemoveJobAsync(row.Id);
            if (!removed)
            {
                Dispatcher.UIThread.Post(() => ShowToast("Job is no longer waiting on the coordinator.", 6000));
                return;
            }
            var cand = new EncodeCandidate
            {
                Id = remoteItem.VideoId,
                Path = remoteItem.Path,
                SizeBytes = remoteItem.SizeBytes,
                DurationSeconds = remoteItem.DurationSeconds
            };
            engine.Enqueue(new[] { cand }, app.Settings.EncodeOrDefault());
            Dispatcher.UIThread.Post(() => ShowToast($"Moved {row.FileName} back to local queue.", 5000));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ShowToast($"Could not move job to local queue: {ex.Message}", 8000));
        }
    }
    internal async Task ShowFolder(string folder) { if (OpenFolder != null) await OpenFolder(folder); }
}

/// <summary>One video in the queue.</summary>
public partial class EncodeQueueRow : ObservableObject
{
    private readonly EncodeQueueViewModel owner;
    private Bitmap? shot;
    private bool shotLoaded;

    public string Id { get; }
    public int VideoId { get; }
    public string FileName { get; }
    public string Folder { get; }
    public string OriginalPath { get; }
    public string NewPath { get; }
    public string NewFileName { get; }
    public string Size { get; }
    public string Length { get; }
    public string Summary { get; }

    [ObservableProperty] private string statusText = "";
    [ObservableProperty] private bool isExternal;
    [ObservableProperty] private bool isRemoteWaiting;
    [ObservableProperty] private string workerBadge = "";
    [ObservableProperty] private string serverName = "";
    [ObservableProperty] private bool hasServerName;
    // While a waiting video is dragged: the card being moved (lifted)
    [ObservableProperty] private bool isDragged;
    [ObservableProperty] private string detail = "";
    [ObservableProperty] private string resultText = "";
    [ObservableProperty] private double percent;
    [ObservableProperty] private bool isRunning;
    [ObservableProperty] private bool isDone;
    [ObservableProperty] private bool isFailed;
    [ObservableProperty] private bool isIncomplete;
    [ObservableProperty] private bool isSkipped;
    [ObservableProperty] private bool canRetry;
    [ObservableProperty] private string whenText = "";
    // The check of the new file (length and pictures, like the scan): shown with the original's pictures
    [ObservableProperty] private bool hasCheck;
    [ObservableProperty] private bool checkOk;
    [ObservableProperty] private bool checkPending;
    [ObservableProperty] private string checkText = "";
    [ObservableProperty] private string newSize = "";
    [ObservableProperty] private bool canDeleteOriginal;
    [ObservableProperty] private bool canDeleteNew;
    // Each copy on its own: a deleted one is greyed out and loses its buttons, the other keeps them
    [ObservableProperty] private bool originalDeleted;
    [ObservableProperty] private bool newDeleted;
    [ObservableProperty] private bool originalAvailable = true;
    [ObservableProperty] private bool newAvailable = true;
    [ObservableProperty] private string originalCaption = "";
    [ObservableProperty] private string newCaption = "";
    [ObservableProperty] private bool canReplace;
    // What this job saved (shown right of the pictures)
    [ObservableProperty] private bool hasSaving;
    [ObservableProperty] private bool savingIsGood;
    [ObservableProperty] private string savingText = "";
    [ObservableProperty] private string savingDetail = "";
    // The compact table
    [ObservableProperty] private string shortStatus = "";
    [ObservableProperty] private string savedShort = "";
    [ObservableProperty] private Bitmap? newShot1;
    [ObservableProperty] private Bitmap? newShot2;
    [ObservableProperty] private Bitmap? newShot3;
    private string? newShotsKey;

    public bool IsProblem => IsFailed || IsIncomplete;
    public bool CheckFailed => HasCheck && !CheckOk && !CheckPending;
    public bool NoCheck => !HasCheck;

    // The original's pictures from the scan
    public Bitmap? Shot1 => Shots.Get(VideoId, 1);
    public Bitmap? Shot2 => Shots.Get(VideoId, 2);
    public Bitmap? Shot3 => Shots.Get(VideoId, 3);

    /// <summary>A screenshot from the middle of the video (loaded when first shown).</summary>
    public Bitmap? Shot
    {
        get
        {
            if (!shotLoaded) { shotLoaded = true; shot = Shots.Get(VideoId, 2); }
            return shot;
        }
    }

    public EncodeQueueRow(EncodeItemInfo i, EncodeQueueViewModel owner)
    {
        this.owner = owner;
        Id = i.Id; VideoId = i.VideoId;
        FileName = i.FileName; Folder = i.Folder;
        OriginalPath = i.Path; NewPath = i.OutputPath; NewFileName = System.IO.Path.GetFileName(i.OutputPath);
        Size = Fmt.Size(i.SizeBytes); Length = Fmt.Duration(i.DurationSeconds); Summary = i.Summary;
    }

    public void Update(EncodeItemInfo i, string? externalPhase = null, string? remoteHostFallback = null)
    {
        StatusText = EncodeText.Status(i);
        IsExternal = i.IsExternal;
        IsRemoteWaiting = i.Status == EncodeItemStatus.Queued && owner.IsRemoteItem(i.Id);
        WorkerBadge = i.IsExternal ? $"External · {i.WorkerName ?? i.WorkerId}" : "";
        ServerName = i.IsExternal ? (i.WorkerName ?? i.WorkerId ?? "") : (i.IsFinished ? (remoteHostFallback ?? Environment.MachineName) : "");
        HasServerName = ServerName.Length > 0;
        Detail = i.Status == EncodeItemStatus.Running
            ? (externalPhase != null
                ? $"{externalPhase} - {EncodeText.CurrentDetail(i)}"
                : EncodeText.CurrentDetail(i))
            : "";
        Percent = i.Fraction * 100;
        IsRunning = i.Status == EncodeItemStatus.Running;
        IsDone = i.Status is EncodeItemStatus.Done or EncodeItemStatus.AlreadyEncoded;
        IsIncomplete = i.Status == EncodeItemStatus.Incomplete;
        IsFailed = i.Status == EncodeItemStatus.Failed;
        IsSkipped = i.Status == EncodeItemStatus.Skipped;
        CanRetry = IsFailed || IsSkipped;
        ResultText = IsDone ? $"{Size} became {Fmt.Size(i.OutputBytes)}" : "";
        WhenText = i.FinishedUtc is DateTime t ? Fmt.When(t) : "";
        HasCheck = i.HasCheck;
        CheckOk = i.CheckOk;
        CheckPending = i.CheckPending;
        CheckText = i.Status == EncodeItemStatus.Incomplete && i.Message.Length > 0 ? i.Message : i.CheckPending ? "Waiting to be checked..." : i.Check;
        NewSize = Fmt.Size(i.OutputBytes);
        CanDeleteOriginal = i.CanDeleteOriginal;
        CanDeleteNew = i.CanDeleteNew;
        CanReplace = i.CanReplace;
        OriginalDeleted = i.OriginalDeleted; NewDeleted = i.NewDeleted;
        OriginalAvailable = !i.OriginalDeleted; NewAvailable = !i.NewDeleted;
        OriginalCaption = $"Original - {Size}, {Length}" + (i.OriginalDeleted ? " - deleted" : "");
        NewCaption = $"New file - {NewSize}" + (i.NewDeleted ? " - deleted" : "");
        HasSaving = i.Status is EncodeItemStatus.Done or EncodeItemStatus.AlreadyEncoded && !i.NewDeleted;
        SavingIsGood = i.Saved >= 0;
        SavingText = i.Saved >= 0 ? (i.OriginalDeleted ? "Saved " : "Saves ") + Fmt.Size(i.Saved) : Fmt.Size(-i.Saved) + " bigger";
        SavingDetail = i.Saved >= 0 ? EncodeText.Percent(i.SizeBytes, i.OutputBytes) + " smaller" : "no saving";
        SavedShort = !HasSaving ? "" : i.Saved >= 0 ? $"{Fmt.Size(i.Saved)} ({EncodeText.Percent(i.SizeBytes, i.OutputBytes)})" : Fmt.Size(-i.Saved) + " bigger";
        ShortStatus = i.Status switch
        {
            EncodeItemStatus.Done => "Done",
            EncodeItemStatus.AlreadyEncoded => "Already encoded",
            EncodeItemStatus.Incomplete => "Incomplete",
            EncodeItemStatus.Failed => "Failed",
            EncodeItemStatus.Skipped => "Skipped",
            EncodeItemStatus.Running => externalPhase switch
            {
                "Pre-loading from share" => "Pre-loading",
                "Uploading to share" => "Uploading",
                _ => "Encoding",
            },
            _ => "Waiting",
        };
        LoadNewShots(i);
        OnPropertyChanged(nameof(IsProblem));
        OnPropertyChanged(nameof(CheckFailed));
        OnPropertyChanged(nameof(NoCheck));
    }

    private bool remoteShotsFetching;

    // The new file's pictures were made when the check ran: load them again only when it ran again
    private void LoadNewShots(EncodeItemInfo i)
    {
        string key = i.HasCheckShots ? i.Id + "|" + i.FinishedUtc?.Ticks : "";
        // Same check and the pictures are on screen: nothing to do. (Pictures that were not there yet, or were made again, are looked for again.)
        if (key == newShotsKey && (key.Length == 0 || NewShot1 != null)) return;
        newShotsKey = key;
        Bitmap? Load(int n)
        {
            if (key.Length == 0) return null;
            // The new file has the original's shape
            return Shots.Load(owner.NewShotPath(Id, n), VideoShapes.Of(VideoId));
        }
        NewShot1 = Load(1); NewShot2 = Load(2); NewShot3 = Load(3);
        if (key.Length > 0 && (NewShot1 == null || NewShot2 == null || NewShot3 == null)
            && !remoteShotsFetching && owner.CanFetchRemoteShot(Id))
        {
            remoteShotsFetching = true;
            _ = FetchRemoteShotsAsync(key);
        }
    }

    private async Task FetchRemoteShotsAsync(string expectedKey)
    {
        try
        {
            bool any = false;
            for (int n = 1; n <= 3; n++)
            {
                if (!System.IO.File.Exists(owner.NewShotPath(Id, n)))
                    any |= await owner.DownloadRemoteCheckShotAsync(Id, n);
            }
            if (any)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (newShotsKey != expectedKey) return;
                    var shape = VideoShapes.Of(VideoId);
                    NewShot1 ??= Shots.Load(owner.NewShotPath(Id, 1), shape);
                    NewShot2 ??= Shots.Load(owner.NewShotPath(Id, 2), shape);
                    NewShot3 ??= Shots.Load(owner.NewShotPath(Id, 3), shape);
                });
            }
        }
        finally
        {
            remoteShotsFetching = false;
        }
    }

    [RelayCommand] private void AskDeleteWaiting() => owner.AskDeleteWaiting(this);
    [RelayCommand] private void AskDeleteRunning() => owner.AskDeleteRunning(this);
    [RelayCommand] private void AskDeleteOriginal() => owner.AskDeleteOriginal(this);
    [RelayCommand] private void AskDeleteNew() => owner.AskDeleteNew(this);
    [RelayCommand] private void AskReplace() => owner.AskReplace(this);
    [RelayCommand] private void PlayOriginal() => owner.Play(this, isNew: false);
    [RelayCommand] private void PlayNew() => owner.Play(this, isNew: true);
    [RelayCommand] private void Remove() => owner.Remove(this);
    [RelayCommand] private void Retry() => owner.Retry(this);
    [RelayCommand] private void Skip() => owner.SkipRow(this);
    [RelayCommand] private void Requeue() => owner.RequeueRow(this);
    [RelayCommand] private void PullToLocal() => owner.PullToLocal(this);
    [RelayCommand] private Task ShowFolder() => owner.ShowFolder(Folder);
}

public sealed partial class WorkerEndpointOption : ObservableObject
{
    private readonly Action<string, bool> onSelectionChanged;
    private readonly Action<WorkerEndpointOption> onTogglePause;

    public string Id { get; }
    public bool IsLocal { get; }
    public bool IsExternalOnline => !IsLocal && IsOnline;
    public bool UsesPreload => !IsLocal && !NativeSmb;

    [ObservableProperty] private string name;
    [ObservableProperty] private bool isOnline;
    [ObservableProperty] private bool isPaused;
    [ObservableProperty] private bool nativeSmb = true;
    [ObservableProperty] private int busySlots;
    [ObservableProperty] private int concurrency;
    [ObservableProperty] private bool isSelected;
    [ObservableProperty] private string label = "";
    [ObservableProperty] private string pauseLabel = "Drain";

    public WorkerEndpointOption(string id, string name, bool isLocal, bool isSelected,
        Action<string, bool> onSelectionChanged, Action<WorkerEndpointOption> onTogglePause)
    {
        Id = id;
        this.name = name;
        IsLocal = isLocal;
        this.isSelected = isSelected;
        this.onSelectionChanged = onSelectionChanged;
        this.onTogglePause = onTogglePause;
    }

    partial void OnIsSelectedChanged(bool value) => onSelectionChanged(Id, value);
    partial void OnIsOnlineChanged(bool value) => OnPropertyChanged(nameof(IsExternalOnline));
    partial void OnNativeSmbChanged(bool value) => OnPropertyChanged(nameof(UsesPreload));

    [RelayCommand] private void TogglePause() => onTogglePause(this);

    public void Update(string name, bool isOnline, int busySlots, int concurrency, bool isPaused = false, bool nativeSmb = true)
    {
        Name = name;
        IsOnline = isOnline;
        IsPaused = isPaused;
        NativeSmb = nativeSmb;
        BusySlots = busySlots;
        Concurrency = concurrency;
        PauseLabel = isPaused ? "Resume" : "Drain";
        Label = !isOnline ? $"{name} (offline)"
            : isPaused ? $"{name} ({busySlots}/{concurrency}, paused)"
            : $"{name} ({busySlots}/{concurrency})";
    }
}
