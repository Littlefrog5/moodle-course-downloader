using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace MoodleCourseDownloader.Core;

public enum DiagnosticEvent { App, Workspace, Session, SessionProbe, Scan, LibraryCheck, DownloadAvailability, Confirmation, Download, LogExport }
public enum DiagnosticState { Started, Ready, Stopped, Loading, SigningIn, SignInRequired, Empty, Unavailable, Completed, Enabled, Blocked, Cancelled, Incomplete, Failed }
public enum DiagnosticReason { RuntimeMissing, PageLoadFailed, InitializationFailed, SessionExpired, ReviewUnavailable, CatalogChanged, LibraryChecking, SelectionChanged, NoSelection, DestinationCancelled, ZipExists, NoLogs }
public enum DiagnosticError { AccessDenied, IoError, InvalidData, InvalidState, Other }
public enum DownloadBlockReason { NoEligibleSelection, PickingDestination, WeekPreferencePending, DownloadRunning, Scanning, ReviewStale, ScanFailed, SignInRequired, LibraryChecking, ZipBusy, CategorySavePending }
public enum DiagnosticExportResult { Saved, Empty, Exists, Failed }

/// <summary>Local diagnostics. Entries deliberately accept only enums and numbers from callers.</summary>
public sealed class DiagnosticLog : IDisposable
{
    public const int MaxFileBytes = 2 * 1024 * 1024;
    public const int MaxFiles = 5;
    private const string Prefix = "runtime-";
    private const string Extension = ".jsonl";
    private const int SequenceWidth = 12;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _directory;
    private readonly string _version;
    private readonly int _maxBytes;
    private readonly int _keep;
    private readonly Guid _run = Guid.NewGuid();
    private readonly Channel<Command> _queue = Channel.CreateBounded<Command>(new BoundedChannelOptions(512)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Task _worker;
    private long _lost;

    public DiagnosticLog(string directory, Version version, int maxBytes = MaxFileBytes, int keep = MaxFiles)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1024);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBytes, MaxFileBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(keep, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keep, MaxFiles);
        _directory = Path.GetFullPath(directory);
        _version = version.ToString();
        _maxBytes = maxBytes;
        _keep = keep;
        _worker = Task.Run(ProcessAsync);
    }

    public void Record(DiagnosticEvent kind, DiagnosticState status, long? review = null, int? courses = null,
        int? files = null, int? saved = null, int? remaining = null, int? missing = null,
        int? failures = null, int? skipped = null, DiagnosticReason? reason = null, DiagnosticError? error = null) =>
        Enqueue(new(kind, status) { Review = review, Courses = courses, Files = files, Saved = saved,
            Remaining = remaining, Missing = missing, Failures = failures, Skipped = skipped, Reason = reason, Error = error });

    public void RecordProbe(MoodleProbeResult probe) => Enqueue(new(DiagnosticEvent.SessionProbe, probe.Status switch
    {
        ProbeStatus.Success => DiagnosticState.Ready,
        ProbeStatus.NoCourses => DiagnosticState.Empty,
        ProbeStatus.AuthenticationRequired => DiagnosticState.SignInRequired,
        _ => DiagnosticState.Unavailable
    })
    {
        Courses = probe.Courses.Count,
        ProbeStatus = probe.Status,
        ProbeStage = probe.FailureStage,
        MoodleCode = probe.MoodleErrorCode switch
        {
            "invalidparameter" or "invalidresponse" or "codingerror" or "dmlreadexception" or
                "generalexceptionmessage" or "servicenotavailable" => probe.MoodleErrorCode,
            _ => null
        }
    });

    public void RecordAvailability(long review, int total, int selected, int eligible, int selectable, int visible,
        IReadOnlyList<DownloadBlockReason> blockers) => Enqueue(new(DiagnosticEvent.DownloadAvailability,
        blockers.Count == 0 ? DiagnosticState.Enabled : DiagnosticState.Blocked)
    {
        Review = review, Files = total, Selected = selected, Eligible = eligible, Selectable = selectable,
        Visible = visible, Blockers = blockers.ToArray()
    });

    public void RecordBatchErrors(DiagnosticEvent kind, long? review, IEnumerable<BatchDownloadError> errors)
    {
        foreach (var group in errors.GroupBy(code => code))
            Enqueue(new(kind, DiagnosticState.Incomplete) { Review = review, BatchError = group.Key, Failures = group.Count() });
    }

    public static DiagnosticError Classify(Exception error) => error switch
    {
        UnauthorizedAccessException or SecurityException => DiagnosticError.AccessDenied,
        IOException => DiagnosticError.IoError,
        JsonException or ArgumentException or NotSupportedException => DiagnosticError.InvalidData,
        InvalidOperationException => DiagnosticError.InvalidState,
        _ => DiagnosticError.Other
    };

    public async Task<DiagnosticExportResult> ExportAsync(string destination)
    {
        var export = new Export(destination);
        try { await _queue.Writer.WriteAsync(export).ConfigureAwait(false); }
        catch (ChannelClosedException) { return DiagnosticExportResult.Failed; }
        return await export.Result.Task.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        // Drain on normal exit without prolonging shutdown if a disk operation is stuck.
        _worker.Wait(TimeSpan.FromSeconds(1));
    }

    private void Enqueue(Entry entry)
    {
        if (!_queue.Writer.TryWrite(entry with { Time = DateTimeOffset.UtcNow, Run = _run, Version = _version }))
            Interlocked.Increment(ref _lost);
    }

    private async Task ProcessAsync()
    {
        await foreach (Command command in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (command is Export export)
            {
                try { export.Result.TrySetResult(WriteArchive(export.Destination)); }
                catch (Exception ex) when (IsFileError(ex)) { export.Result.TrySetResult(DiagnosticExportResult.Failed); }
            }
            else if (command is Entry entry)
            {
                long lost = Interlocked.Exchange(ref _lost, 0);
                try { Append(entry with { LostEntries = lost == 0 ? null : lost }); }
                catch (Exception ex) when (IsFileError(ex)) { Interlocked.Add(ref _lost, lost + 1); }
            }
        }
    }

    private void Append(Entry entry)
    {
        byte[] line = JsonSerializer.SerializeToUtf8Bytes(entry, Json);
        Array.Resize(ref line, line.Length + 1);
        line[^1] = (byte)'\n';
        if (line.Length > _maxBytes)
            return;

        using var guard = LockDirectory();
        var files = LogFiles();
        int surplus = Math.Max(0, files.Length - _keep);
        foreach (var file in files.Take(surplus)) File.Delete(file.Path);
        if (files.Length != 0)
        {
            using var stream = File.Open(files[^1].Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            long length = stream.Length;
            if (length + line.Length <= _maxBytes)
            {
                // A process killed mid-write may leave a partial line; don't append to that line.
                stream.Position = Math.Max(0, length - 1);
                if (length == 0 || stream.ReadByte() == '\n')
                {
                    stream.Write(line);
                    return;
                }
            }
        }

        if (files.Length >= _keep) File.Delete(files[surplus].Path);
        long sequence = files.Length == 0 ? 1 : files[^1].Sequence + 1;
        string name = Prefix + sequence.ToString("D12", CultureInfo.InvariantCulture) + Extension;
        using var next = File.Open(Path.Combine(_directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        next.Write(line);
    }

    private (string Path, long Sequence)[] LogFiles()
    {
        var files = new List<(string Path, long Sequence)>();
        foreach (string file in Directory.EnumerateFiles(_directory, Prefix + "*" + Extension))
        {
            string name = Path.GetFileName(file);
            if (name.Length != Prefix.Length + SequenceWidth + Extension.Length ||
                !name.StartsWith(Prefix, StringComparison.Ordinal) || !name.EndsWith(Extension, StringComparison.Ordinal) ||
                !long.TryParse(name.AsSpan(Prefix.Length, SequenceWidth), NumberStyles.None, CultureInfo.InvariantCulture, out long sequence) ||
                sequence <= 0 || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                continue;
            files.Add((file, sequence));
        }
        return files.OrderBy(file => file.Sequence).ToArray();
    }

    private FileStream LockDirectory()
    {
        if (Directory.CreateDirectory(_directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException();
        string lockPath = Path.Combine(_directory, ".write.lock");
        for (int attempt = 0; ; ++attempt)
        {
            try { return File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33 && attempt < 10) { Thread.Sleep(20); }
        }
    }

    private DiagnosticExportResult WriteArchive(string path)
    {
        string destination = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(destination), ".zip", StringComparison.OrdinalIgnoreCase))
            return DiagnosticExportResult.Failed;
        if (File.Exists(destination) || Directory.Exists(destination))
            return DiagnosticExportResult.Exists;

        var snapshots = new List<(string Name, byte[] Bytes)>();
        using (LockDirectory())
        {
            foreach (var file in LogFiles().TakeLast(_keep))
            {
                using var input = File.Open(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length is 0 || input.Length > _maxBytes) continue;
                byte[] bytes = new byte[(int)input.Length];
                input.ReadExactly(bytes);
                int completeBytes = Array.LastIndexOf(bytes, (byte)'\n') + 1;
                if (completeBytes == 0) continue;
                Array.Resize(ref bytes, completeBytes);
                snapshots.Add((Path.GetFileName(file.Path), bytes));
            }
        }
        if (snapshots.Count == 0)
            return DiagnosticExportResult.Empty;

        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".moodle-logs-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var output = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var zip = new ZipArchive(output, ZipArchiveMode.Create);
                foreach (var snapshot in snapshots)
                {
                    using var entry = zip.CreateEntry(snapshot.Name, CompressionLevel.Fastest).Open();
                    entry.Write(snapshot.Bytes);
                }
            }
            File.Move(temporary, destination, overwrite: false);
            created = false;
            return DiagnosticExportResult.Saved;
        }
        catch (IOException) when (File.Exists(destination) || Directory.Exists(destination)) { return DiagnosticExportResult.Exists; }
        finally
        {
            if (created)
                try { File.Delete(temporary); } catch (Exception ex) when (IsFileError(ex)) { }
        }
    }

    private static bool IsFileError(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException or
        ArgumentException or NotSupportedException or InvalidOperationException;

    private abstract record Command;
    private sealed record Export(string Destination) : Command
    {
        internal TaskCompletionSource<DiagnosticExportResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Entry(DiagnosticEvent Event, DiagnosticState Status) : Command
    {
        public int Schema => 1;
        public DateTimeOffset Time { get; init; }
        public Guid Run { get; init; }
        public string Version { get; init; } = "";
        public long? Review { get; init; }
        public int? Courses { get; init; }
        public int? Files { get; init; }
        public int? Selected { get; init; }
        public int? Eligible { get; init; }
        public int? Selectable { get; init; }
        public int? Visible { get; init; }
        public int? Saved { get; init; }
        public int? Remaining { get; init; }
        public int? Missing { get; init; }
        public int? Failures { get; init; }
        public int? Skipped { get; init; }
        public DiagnosticReason? Reason { get; init; }
        public DiagnosticError? Error { get; init; }
        public BatchDownloadError? BatchError { get; init; }
        public ProbeStatus? ProbeStatus { get; init; }
        public ProbeFailureStage? ProbeStage { get; init; }
        public string? MoodleCode { get; init; }
        public DownloadBlockReason[]? Blockers { get; init; }
        public long? LostEntries { get; init; }
    }
}
