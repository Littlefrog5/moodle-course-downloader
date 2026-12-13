using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MoodleCourseDownloader;

internal enum FirstRunStep { Account = 1, Agent, Location }
internal enum FirstRunEnd { Pending = 1, Completed, Skipped }
internal sealed record FirstRunProgress(FirstRunStep Step, FirstRunEnd End);

internal sealed class FirstRunStore(string directory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };
    private readonly string _path = Path.Combine(Path.GetFullPath(directory), "first-run.json");
    private readonly string _lockName = "Local\\XmumMoodleFirstRun-" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(Path.GetFullPath(directory).ToUpperInvariant())));

    // Must be called before the first start writes a runtime log or creates a WebView profile.
    internal FirstRunProgress? Start()
    {
        FirstRunProgress? progress = null;
        try
        {
            Locked(() =>
            {
                progress = Read(out bool exists);
                if (exists || PriorUse()) return;
                progress = new(FirstRunStep.Account, FirstRunEnd.Pending);
                Write(progress);
            });
        }
        catch (Exception error) when (StorageError(error)) { }
        return progress;
    }

    internal bool Save(FirstRunProgress progress)
    {
        try
        {
            return Locked(() =>
            {
                // An older window advancing a step cannot re-enable automatic display after another window ended it.
                var previous = Read(out _);
                Write(previous is { End: not FirstRunEnd.Pending } && progress.End == FirstRunEnd.Pending
                    ? progress with { End = previous.End } : progress);
            });
        }
        catch (Exception error) when (StorageError(error)) { return false; }
    }

    private FirstRunProgress? Read(out bool exists)
    {
        exists = true;
        try
        {
            using var stream = File.OpenRead(_path);
            if (stream.Length > 512) return null;
            var value = JsonSerializer.Deserialize<FirstRunProgress>(stream, Json);
            return value is not null && Enum.IsDefined(value.Step) && Enum.IsDefined(value.End) ? value : null;
        }
        catch (JsonException) { return null; } // A damaged record is not evidence that this is a fresh installation.
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            exists = false;
            return null;
        }
    }

    private bool PriorUse()
    {
        string root = Path.GetDirectoryName(_path)!;
        if (new[] { "accounts.dpapi", "session.dpapi", "preferences.json" }.Any(file => File.Exists(Path.Combine(root, file))))
            return true;
        if (new[] { "WorkspaceWebView", "WebView2", "CourseCatalog", "CourseLibrary", "DeepOrganize" }
            .Any(name => Directory.Exists(Path.Combine(root, name))))
            return true;
        string logs = Path.Combine(root, "Logs");
        return Directory.Exists(logs) && Directory.EnumerateFiles(logs, "runtime-*.jsonl").Any();
    }

    private void Write(FirstRunProgress progress)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(progress, Json));
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private bool Locked(Action action)
    {
        using var mutex = new Mutex(false, _lockName);
        try { if (!mutex.WaitOne(500)) return false; }
        catch (AbandonedMutexException) { }
        try { action(); return true; }
        finally { mutex.ReleaseMutex(); }
    }

    private static bool StorageError(Exception error) => error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException;
}
