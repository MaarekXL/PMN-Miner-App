using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using PmnMinerApp.Models;
using PmnMinerApp.Services;

namespace PmnMinerApp.ViewModels;

public sealed partial class MainViewModel
{
    private readonly ActivityLogJournal _journal = new();
    private readonly object _pendingLogGate = new();
    private readonly Queue<(DateTime At, string Line, LogSource Source, LogStream Stream, long Generation)> _pendingLogs = new();
    private const int PendingLogLimit = 4096;
    private bool _logDrainScheduled, _externalLogClosed, _logCaptureClosed;

    public bool LogArchiveFailed => _journal.ArchiveFailed;

    public ObservableCollection<ActivityLogRow> Logs => _journal.Rows;
    public ActivityLogMode LogMode
    {
        get => _journal.Mode;
        set
        {
            if (_journal.Mode == value || !Enum.IsDefined(value)) return;
            _journal.Mode = value;
            _journal.Rebuild();
            Raise();
        }
    }

    private void QueueExternalLog(string line, LogSource source, LogStream stream, long generation)
    {
        if (Application.Current?.Dispatcher is not { HasShutdownStarted: false } dispatcher) return;
        var at = DateTime.Now;
        lock (_pendingLogGate)
        {
            while (!_externalLogClosed && !dispatcher.HasShutdownStarted && _pendingLogs.Count >= PendingLogLimit)
                Monitor.Wait(_pendingLogGate, TimeSpan.FromSeconds(1));
            if (_externalLogClosed || dispatcher.HasShutdownStarted) return;
            _pendingLogs.Enqueue((at, line, source, stream, generation));
            if (_logDrainScheduled) return;
            _logDrainScheduled = true;
        }

        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainPendingLogs));
    }

    private void DrainPendingLogs()
    {
        var batch = new List<(DateTime At, string Line, LogSource Source, LogStream Stream, long Generation)>(250);
        bool more;
        lock (_pendingLogGate)
        {
            while (batch.Count < 250 && _pendingLogs.TryDequeue(out var item)) batch.Add(item);
            more = _pendingLogs.Count > 0;
            if (!more) _logDrainScheduled = false;
            Monitor.PulseAll(_pendingLogGate);
        }
        foreach (var item in batch) AddLogCore(item.At, item.Line, item.Source, item.Stream, item.Generation);
        if (more && Application.Current?.Dispatcher is { HasShutdownStarted: false } dispatcher)
            dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DrainPendingLogs));
    }

    private void AddApplicationLog(string line, LogSeverity severity = LogSeverity.Info, string? blocker = null) =>
        AddLogEntry(new(DateTime.Now, line, severity), blocker);

    private void AddLogCore(DateTime at, string line, LogSource source, LogStream stream, long generation)
    {
        var current = source == LogSource.Miner ? generation == _miner.Generation : generation == _node.Generation;
        string? blocker = null;
        if (current)
        {
            if (IsSoloMode) CaptureEscrowKey(line);
            if (source == LogSource.Node)
            {
                if (IsSoloMode)
                {
                    _nodeSyncTracker.ObserveProgress(line);
                    ApplyNodeSyncDisplay();
                }
            }
            else
            {
                ObserveEscrowClaim(line);
                if (IsPoolMode && MinerLogParser.TryParseDeviceShares(line, out var gpu, out var accepted, out var rejected))
                    FindMinerGpu(gpu)?.ApplyShareCounters(accepted, rejected);
                var previous = _fallbackStats;
                _fallbackStats = _logParser.Parse(line, previous, IsPoolMode);
                if (IsPoolMode && (previous.Accepted != _fallbackStats.Accepted || previous.Rejected != _fallbackStats.Rejected))
                {
                    Accepted = _fallbackStats.Accepted;
                    Rejected = _fallbackStats.Rejected;
                    if (_activeMinerBackend == MinerBackend.Reference && _minerGpuIndexMap.Count == 1)
                        FindMinerGpu(0)?.ApplyShareCounters(Accepted, Rejected);
                }
                if (_miner.IsRunning && _fallbackStats.HashrateMh > 0)
                {
                    if (Hashrate == "0.00 MH/s") Hashrate = $"{_fallbackStats.HashrateMh:0.00} MH/s";
                    if (_statusKey == "StatusMiningStarting") SetStatus("StatusMining");
                    if (_activeMinerBackend == MinerBackend.Suprnova && ServiceStatusText == T("SuprnovaPreparingModels")) ServiceStatusText = "";
                }
                ParseModelProgress(line);
            }
            if (IsSoloMode) blocker = DetectBlocker(line);
        }
        var severity = blocker is not null || NativeLogError().IsMatch(line) ? LogSeverity.Error
            : IsNonBlockingProblem(line) ? LogSeverity.Warning : LogSeverity.Info;
        AddLogEntry(new(at, line, severity, source, stream), blocker);
    }

    private void AddLogEntry(LogEntry entry, string? blocker)
    {
        if (_logCaptureClosed) return;
        if (blocker is not null)
        {
            _activeBlockers.Add(blocker);
            UpdateBlockingStatus();
        }

        var archiveFailed = LogArchiveFailed;
        _journal.Record(entry, IsLogPaused);
        if (!archiveFailed && LogArchiveFailed) Raise(nameof(LogArchiveFailed));
        if (IsLogPaused) NewLogCount = _journal.PendingCount;
        if (blocker is not null && _pausedBlockers.Add(blocker)) PauseLog(true);
    }

    [GeneratedRegex(@"(?i)^\s*(?:\[[^\]\r\n]*\bERROR\b[^\]\r\n]*\]|(?:error|fatal):|keryx-miner (?:cannot start|stopped):|thread .* panicked at)")]
    private static partial Regex NativeLogError();

    private static bool IsNonBlockingProblem(string line) =>
        Regex.IsMatch(line, @"(?i)(?:\bWARN\b|\bWARNING\b|\bERROR\b|cannot start|failed submitting block)");

    public string GetLogText() => _journal.ViewText();

    internal async Task ExportRawLogAsync(string path)
    {
        DrainCapturedLogPrefix();
        try { await _journal.ExportAsync(path); }
        finally { Raise(nameof(LogArchiveFailed)); }
    }

    private void DrainCapturedLogPrefix()
    {
        (DateTime At, string Line, LogSource Source, LogStream Stream, long Generation)[] prefix;
        lock (_pendingLogGate)
        {
            prefix = _pendingLogs.ToArray();
            _pendingLogs.Clear();
            Monitor.PulseAll(_pendingLogGate);
        }
        foreach (var item in prefix) AddLogCore(item.At, item.Line, item.Source, item.Stream, item.Generation);
    }

    private void CloseActivityLog()
    {
        // Producers have stopped. Drain their final lines before closing the archive.
        lock (_pendingLogGate)
        {
            _externalLogClosed = true;
            Monitor.PulseAll(_pendingLogGate);
        }
        DrainCapturedLogPrefix();
        _logCaptureClosed = true;
        _journal.Dispose();
    }
}
