using System.IO;
using System.Text;
using System.Threading.Channels;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

internal sealed class RawLogArchive : IDisposable, IAsyncDisposable
{
    private const int PendingLimit = 4096;
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly Channel<ArchiveRequest> _requests = Channel.CreateBounded<ArchiveRequest>(
        new BoundedChannelOptions(PendingLimit) { SingleReader = true });
    private readonly Task _worker;
    private Exception? _error;

    internal RawLogArchive() => _worker = Task.Run(ProcessRequestsAsync);
    internal bool Failed => Volatile.Read(ref _error) is not null;
    internal event Action? WriteFailed;

    internal void Append(LogEntry entry)
    {
        if (Failed) return;
        var request = new AppendRequest(entry);
        // Keep the full transcript. Only apply backpressure if the disk writer falls behind.
        if (!_requests.Writer.TryWrite(request))
            _requests.Writer.WriteAsync(request).AsTask().GetAwaiter().GetResult();
    }

    private async Task ProcessRequestsAsync()
    {
        StreamWriter? writer = null;
        string? path = null;
        try
        {
            await foreach (var request in _requests.Reader.ReadAllAsync())
            {
                if (request is AppendRequest append)
                {
                    if (Failed) continue;
                    try
                    {
                        if (writer is null)
                        {
                            path = Path.Combine(Path.GetTempPath(), $"pmn-activity-{Guid.NewGuid():N}.log");
                            writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write,
                                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.DeleteOnClose), Utf8, 16 * 1024);
                        }
                        writer.WriteLine(append.Entry.ExportText);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ReportFailure(ex); }
                }
                else if (request is SnapshotRequest export)
                {
                    try
                    {
                        if (Volatile.Read(ref _error) is { } error)
                            throw new IOException("The raw activity log is incomplete.", error);
                        if (writer is null) export.Result.SetResult(new(null, 0));
                        else
                        {
                            writer.Flush();
                            var length = writer.BaseStream.Position;
                            var input = new FileStream(path!, FileMode.Open, FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                FileOptions.Asynchronous | FileOptions.SequentialScan);
                            export.Result.SetResult(new(input, length));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        ReportFailure(ex);
                        export.Result.SetException(ex);
                    }
                }
            }
        }
        finally
        {
            try { writer?.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ReportFailure(ex); }
        }
    }

    private void ReportFailure(Exception error)
    {
        if (Interlocked.CompareExchange(ref _error, error, null) is null) WriteFailed?.Invoke();
    }

    internal async Task ExportAsync(string path)
    {
        var result = new TaskCompletionSource<ArchiveSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _requests.Writer.WriteAsync(new SnapshotRequest(result)).ConfigureAwait(false);
        var (input, remaining) = await result.Task.ConfigureAwait(false);
        await using var snapshot = input;
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (snapshot is not null)
                {
                    var buffer = new byte[64 * 1024];
                    while (remaining > 0)
                    {
                        var count = await snapshot.ReadAsync(buffer.AsMemory(0, (int)Math.Min(remaining, buffer.Length)));
                        if (count == 0) throw new EndOfStreamException("The raw activity log ended during export.");
                        await output.WriteAsync(buffer.AsMemory(0, count));
                        remaining -= count;
                    }
                }
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        _requests.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }

    private abstract record ArchiveRequest;
    private sealed record AppendRequest(LogEntry Entry) : ArchiveRequest;
    private sealed record SnapshotRequest(TaskCompletionSource<ArchiveSnapshot> Result) : ArchiveRequest;
    private readonly record struct ArchiveSnapshot(FileStream? Input, long Length);
}
