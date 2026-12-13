using System.Diagnostics;
using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static async Task RestoreInNewProcess()
    {
        string sessionPath = TempPath();
        try
        {
            var store = new SessionStore(sessionPath);
            store.Save([Cookie]);
            Expect(File.ReadAllBytes(sessionPath).AsSpan().IndexOf(Encoding.UTF8.GetBytes(FakeSecret)) < 0,
                "The test cookie was stored in plaintext.");
            var loaded = store.Load();
            Equal(SessionLoadStatus.Loaded, loaded.Status);
            Equal(Cookie, loaded.Cookies!.Single());

            await VerifyStorageInChild("--reopen-test-session", sessionPath, "transport=mock-http course=426");
        }
        finally
        {
            File.Delete(sessionPath);
        }
    }

    private static async Task VerifyStorageInChild(string command, string path, string expected)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add(command);
        start.ArgumentList.Add(path);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Test process did not start.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task<string> outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill();
            throw new TimeoutException("The test process did not exit.");
        }
        string output = await outputTask;
        string error = await errorTask;
        Expect(process.ExitCode == 0, $"Test child exited with {process.ExitCode}: {error}");
        Expect(process.Id != Environment.ProcessId, "Expected a distinct process.");
        Equal($"pid={process.Id} {expected}", output.Trim());
        Console.WriteLine($"  parent={Environment.ProcessId}, child={process.Id}, {expected}");
    }

    private static Task BrokenStore()
    {
        string sessionPath = TempPath();
        try
        {
            var store = new SessionStore(sessionPath);
            Equal(SessionLoadStatus.Missing, store.Load().Status);
            File.WriteAllBytes(sessionPath, [1, 2, 3, 4]);
            Equal(SessionLoadStatus.Invalid, store.Load().Status);
            using (new FileStream(sessionPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Equal(SessionLoadStatus.Unavailable, store.Load().Status);
            return Task.CompletedTask;
        }
        finally
        {
            File.Delete(sessionPath);
        }
    }

    private static Task RejectInvalidCookie()
    {
        string sessionPath = TempPath();
        var store = new SessionStore(sessionPath);
        try
        {
            store.Save([Cookie with { Value = "invalid;cookie" }]);
        }
        catch (ArgumentException)
        {
            Equal(SessionLoadStatus.Missing, store.Load().Status);
            return Task.CompletedTask;
        }
        finally
        {
            File.Delete(sessionPath);
        }
        throw new InvalidOperationException("Invalid cookie was accepted.");
    }

    private static string TempPath() => Path.Combine(Path.GetTempPath(), $"moodle-session-test-{Guid.NewGuid():N}.dpapi");
}
