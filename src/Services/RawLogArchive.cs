using System.IO;
using System.Text;
using PmnMinerApp.Models;

namespace PmnMinerApp.Services;

internal sealed class RawLogArchive : IDisposable
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private StreamWriter? _writer;
    private string? _archivePath;
    private Exception? _error;

    internal bool Failed => _error is not null;

    internal void Append(LogEntry entry)
    {
        if (Failed) return;
        try
        {
            if (_writer is null)
            {
                _archivePath = Path.Combine(Path.GetTempPath(), $"pmn-activity-{Guid.NewGuid():N}.log");
                var stream = new FileStream(_archivePath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.DeleteOnClose);
                _writer = new StreamWriter(stream, Utf8, 16 * 1024);
            }
            _writer.WriteLine(entry.ExportText);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _error = ex;
        }
    }

    internal async Task ExportAsync(string path)
    {
        if (_error is not null) throw new IOException("The raw activity log is incomplete.", _error);

        FileStream? input = null;
        long remaining = 0;
        if (_writer is not null)
        {
            try
            {
                _writer.Flush();
                remaining = _writer.BaseStream.Position;
                input = new FileStream(_archivePath!, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _error = ex;
                throw;
            }
        }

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

    public void Dispose()
    {
        try { _writer?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _error ??= ex; }
    }
}
