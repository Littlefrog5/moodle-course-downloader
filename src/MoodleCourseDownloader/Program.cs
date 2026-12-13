using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MoodleCourseDownloader");
        var firstRunStore = new FirstRunStore(directory);
        var firstRun = firstRunStore.Start();
        using var log = new DiagnosticLog(Path.Combine(directory, "Logs"), typeof(Program).Assembly.GetName().Version!);
        log.Record(DiagnosticEvent.App, DiagnosticState.Started);
        try
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new WorkspaceForm(log, firstRunStore, firstRun));
        }
        catch (Exception ex)
        {
            log.Record(DiagnosticEvent.App, DiagnosticState.Failed, error: DiagnosticLog.Classify(ex));
            throw;
        }
        finally { log.Record(DiagnosticEvent.App, DiagnosticState.Stopped); }
    }
}
