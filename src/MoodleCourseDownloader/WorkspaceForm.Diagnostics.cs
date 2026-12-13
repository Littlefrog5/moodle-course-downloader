using System.Security;
using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private readonly DiagnosticLog? _diagnosticLog;
    private readonly Func<string?> _pickLogArchive;
    private bool _exportingLogs;

    private void RecordDownloadAvailability(JsonElement data)
    {
        static int ReadCount(JsonElement element, string key) =>
            element.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out int count) ? count : -1;

        if (_diagnosticLog is not { } log || _review is not { } review ||
            Number(data, "reviewId") != review.Id || ReadCount(data, "revision") != review.Revision)
            return;

        int total = ReadCount(data, "total"), selected = ReadCount(data, "selected"), eligible = ReadCount(data, "eligible"),
            selectable = ReadCount(data, "selectable"), visible = ReadCount(data, "visible");
        if (total < 0 || selected < 0 || selected > total || eligible < 0 || eligible > selected ||
            visible < 0 || visible > total || selectable < 0 || selectable > visible ||
            !data.TryGetProperty("blockers", out var flags) || flags.ValueKind != JsonValueKind.Array || flags.GetArrayLength() > 11)
            return;
        var blockers = new List<DownloadBlockReason>(flags.GetArrayLength());
        foreach (var flag in flags.EnumerateArray())
        {
            if (flag.ValueKind != JsonValueKind.String || flag.GetString() is not { Length: <= 24 } name ||
                !Enum.TryParse(name, out DownloadBlockReason reason) || Enum.GetName(reason) != name || blockers.Contains(reason))
                return;
            blockers.Add(reason);
        }
        if ((eligible == 0) != blockers.Contains(DownloadBlockReason.NoEligibleSelection))
            return;
        log.RecordAvailability(review.Id, total, selected, eligible, selectable, visible, blockers);
    }

    private string? PickDiagnosticArchive()
    {
        using var dialog = new SaveFileDialog
        {
            Title = T("logs.pack"), Filter = T("logs.zipFilter"), DefaultExt = "zip", AddExtension = true,
            FileName = FormattableString.Invariant($"MoodleCourseDownloader-Logs-{DateTime.Now:yyyyMMdd-HHmmss}.zip"),
            OverwritePrompt = false, RestoreDirectory = true
        };
        return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
    }

    private async Task ExportDiagnosticLogsAsync()
    {
        if (_exportingLogs) return;
        if (_nativeDialogOpen || _diagnosticLog is not { } log)
        {
            Send("logExportFinished", new { message = L("logs.failed") });
            return;
        }

        _exportingLogs = true;
        UiMessage? message = null;
        try
        {
            string? destination;
            _nativeDialogOpen = true;
            try { destination = _pickLogArchive(); }
            finally { _nativeDialogOpen = false; }
            if (!_closing && destination is not null)
            {
                var result = await log.ExportAsync(destination);
                message = L(result switch
                {
                    DiagnosticExportResult.Saved => "logs.saved",
                    DiagnosticExportResult.Empty => "logs.empty",
                    DiagnosticExportResult.Exists => "logs.exists",
                    _ => "logs.failed"
                });
                log.Record(DiagnosticEvent.LogExport, result == DiagnosticExportResult.Saved ? DiagnosticState.Completed : DiagnosticState.Failed,
                    reason: result == DiagnosticExportResult.Exists ? DiagnosticReason.ZipExists :
                        result == DiagnosticExportResult.Empty ? DiagnosticReason.NoLogs : null);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or
            InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            log.Record(DiagnosticEvent.LogExport, DiagnosticState.Failed, error: DiagnosticLog.Classify(ex));
            message = L("logs.failed");
        }
        finally
        {
            _exportingLogs = false;
            Send("logExportFinished", new { message });
        }
    }
}
