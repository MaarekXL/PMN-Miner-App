using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using PmnMinerApp.Infrastructure;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

public sealed class ActivityLogRow : ObservableObject
{
    internal const int GroupPreviewLimit = 64;
    private readonly LogEntry _first;
    private Queue<LogEntry>? _preview;
    private long _count = 1;
    private LogEntry _last;

    internal ActivityLogRow(LogEntry first, long sequence)
    {
        _first = _last = first;
        LastSequence = sequence;
    }

    public string DisplayText => _last.DisplayText;
    public string Foreground => _first.Foreground;
    public bool CanExpand => _count > 1;
    public string RepeatText => CanExpand ? $"×{_count}" : "";
    internal DateTime FirstAt => _first.Timestamp;
    internal long LastSequence { get; private set; }
    internal bool IsPreviewTruncated => _count > GroupPreviewLimit;
    internal string GroupText => string.Join(Environment.NewLine, (_preview is null ? new[] { _first } : _preview.AsEnumerable())
        .Select(entry => entry.DisplayText));

    internal void Append(LogEntry entry, long position)
    {
        _preview ??= new Queue<LogEntry>([_first]);
        if (_preview.Count == GroupPreviewLimit) _preview.Dequeue();
        _preview.Enqueue(entry);
        _last = entry;
        _count++;
        LastSequence = position;
        Raise(nameof(DisplayText));
        Raise(nameof(CanExpand));
        Raise(nameof(RepeatText));
    }

    public override string ToString() => CanExpand ? $"{DisplayText}  {RepeatText}" : DisplayText;
}

internal sealed partial class ActivityLogJournal(int displayLimit = ActivityLogJournal.DisplayLimit) : IDisposable, IAsyncDisposable
{
    internal const int DisplayLimit = 4096;
    private static readonly TimeSpan GroupWindow = TimeSpan.FromSeconds(30);
    private readonly int _displayLimit = displayLimit > 0 ? displayLimit : throw new ArgumentOutOfRangeException(nameof(displayLimit));
    private readonly Queue<LogEntry> _recent = new();
    private readonly Queue<(LogEntry Entry, long Sequence, ActivityLogRow? Row)> _view = new();
    private readonly Dictionary<(LogSource, LogSeverity, string), ActivityLogRow> _groups = [];
    private readonly RawLogArchive _archive = new();
    private long _sequence;
    private long _pendingCount;
    internal ActivityLogMode Mode { get; set; } = ActivityLogMode.Pruned;
    internal ObservableCollection<ActivityLogRow> Rows { get; } = [];
    internal int PendingCount => (int)Math.Min(int.MaxValue, _pendingCount);
    internal bool ArchiveFailed => _archive.Failed;
    internal event Action? ArchiveWriteFailed
    {
        add => _archive.WriteFailed += value;
        remove => _archive.WriteFailed -= value;
    }

    internal void Record(LogEntry entry, bool paused)
    {
        _archive.Append(entry);
        if (_recent.Count == _displayLimit) _recent.Dequeue();
        _recent.Enqueue(entry);
        _sequence++;
        if (paused) _pendingCount++;
        else if (_pendingCount > 0) Resume();
        else AddToView(entry, _sequence);
    }

    internal void Rebuild() => ReplaceView(_view.Select(item => (item.Entry, item.Sequence)).ToArray());

    internal void Resume()
    {
        if (_pendingCount == 0) return;
        var first = _sequence - _recent.Count + 1;
        ReplaceView(_recent.Select((entry, index) => (entry, first + index)));
        _pendingCount = 0;
    }

    private void ReplaceView(IEnumerable<(LogEntry Entry, long Sequence)> entries)
    {
        Rows.Clear();
        _groups.Clear();
        _view.Clear();
        foreach (var (entry, position) in entries) AddToView(entry, position);
    }

    private void AddToView(LogEntry entry, long position)
    {
        var row = Project(entry, position);
        _view.Enqueue((entry, position, row));
        if (_view.Count <= _displayLimit) return;

        var removed = _view.Dequeue();
        if (removed.Row is not { } old || old.LastSequence > removed.Sequence) return;
        Rows.Remove(old);
        var group = GroupKey(removed.Entry);
        if (group is null) return;
        var key = (removed.Entry.Source, removed.Entry.Severity, group);
        if (_groups.TryGetValue(key, out var current) && ReferenceEquals(current, old)) _groups.Remove(key);
    }

    internal string ViewText() => string.Join(Environment.NewLine, Rows);
    internal Task ExportAsync(string path) => _archive.ExportAsync(path);
    public void Dispose() => _archive.Dispose();
    public ValueTask DisposeAsync() => _archive.DisposeAsync();

    private ActivityLogRow? Project(LogEntry entry, long position)
    {
        if (Mode == ActivityLogMode.Full)
        {
            var fullRow = new ActivityLogRow(entry, position);
            Rows.Add(fullRow);
            return fullRow;
        }

        var group = GroupKey(entry);
        if (Mode == ActivityLogMode.Minimal && (group is not null || !IsMilestone(entry))) return null;
        if (group is null)
        {
            _groups.Clear();
            var singleRow = new ActivityLogRow(entry, position);
            Rows.Add(singleRow);
            return singleRow;
        }

        var key = (entry.Source, entry.Severity, group);
        if (_groups.TryGetValue(key, out var row) && entry.Timestamp - row.FirstAt < GroupWindow)
        {
            row.Append(entry, position);
            return row;
        }

        row = new(entry, position);
        _groups[key] = row;
        Rows.Add(row);
        return row;
    }

    private static string? GroupKey(LogEntry entry)
    {
        var line = entry.Message;
        if (entry.Source == LogSource.Node)
        {
            var relay = RelayWarning().Match(line);
            if (relay.Success) return relay.Value.ToLowerInvariant();
            if (entry.Severity != LogSeverity.Info) return null;
            var match = NodeRoutine().Match(line);
            if (match.Success) return match.Groups["family"].Value.ToLowerInvariant();
        }
        if (entry.Source == LogSource.Miner && entry.Severity == LogSeverity.Info)
        {
            var device = DeviceTick().Match(line);
            if (device.Success) return "device " + device.Groups["id"].Value;
            if (line.Contains("Current hashrate is", StringComparison.OrdinalIgnoreCase)) return "hashrate";
            if (line.Contains("Shares:", StringComparison.OrdinalIgnoreCase) && line.Contains("Pending:", StringComparison.OrdinalIgnoreCase))
                return "shares";
            if (ModelProgress().IsMatch(line)) return "download";
        }
        return null;
    }

    private static bool IsMilestone(LogEntry entry) => entry.Source == LogSource.Pmn
        || entry.Severity != LogSeverity.Info || Milestone().IsMatch(entry.Message);

    [GeneratedRegex(@"(?i)\b(?:HandleRelayBlockRequests|HandleRelayInvsFlow) flow error\b")]
    private static partial Regex RelayWarning();

    [GeneratedRegex(@"(?i)\b(?<family>IBD:\s*Processed|Accepted(?=\s+(?:block\b|\d+ blocks?\b))|Orphaned|Unorphaned|Processed(?=\s+\d+ blocks?)|Received(?=\s+\d+ UTXO)|Virtual-index cache|Tx throughput stats|P2P health|Connection manager|P2P Connected|Querying DNS seeder|Retrieved(?=\s+\d+ addresses))\b")]
    private static partial Regex NodeRoutine();

    [GeneratedRegex(@"(?i)\bDevice\s*#?\s*(?<id>\d+)\b[^\r\n]*?\b(?:hash(?:rate)?|[KMGT]?H(?:ash)?/s)\b")]
    private static partial Regex DeviceTick();

    [GeneratedRegex(@"(?i)\d+(?:[.,]\d+)?/\d+(?:[.,]\d+)?\s*(?:MB|GB)\s*\(\d{1,3}%\)")]
    private static partial Regex ModelProgress();

    [GeneratedRegex(@"(?i)\b(?:IBD started|IBD with peer .* completed|solver armed|model loaded|model .* ready|block submitted successfully|failed submitting block|claim accepted|IPFS daemon ready|GRPC Server start|GRPC Server stopp|GPU inference verified|TLS session established)")]
    private static partial Regex Milestone();
}
