using System.Text.Json;

namespace MoodleCourseDownloader;

// The host advertises this contract in the first language reply. Keep only bootstrap
// names in the page before that point. Domain validation still belongs to each action.
internal static class WorkspaceProtocol
{
    internal const int Version = 1;
    internal const int MaxChars = 4_000_000;
    internal static readonly string[] Resources = [
        "index.html", "workspace.css", "first-run.js", "ui.js", "state.js", "bridge.js", "navigation.js",
        "courses.js", "categories.js", "activities.js", "library.js", "organizer.js", "review-menu.js",
        "drag-drop.js", "downloads.js", "settings.js", "deep-organize.js", "messages.js", "workspace.js", "Moodly.svg"
    ];

    internal static readonly string[] Actions = [
        "ready", "rendered", "workspaceView", "exportLogs", "downloadAvailability", "saveLanguage",
        "firstRunOpen", "firstRunCollapse", "firstRunSkip", "firstRunFinish", "firstRunNext", "firstRunBack",
        "firstRunSaveAccount", "firstRunRetryLogin", "firstRunLocations", "agentCopyConfig", "agentCopyForAi",
        "refresh", "login", "compare", "settings", "accountAdd", "accountEdit", "accountDelete", "accountDefault",
        "accountPause", "savePreferences", "savePreviewApplication", "selectCourse", "directory", "openCourse",
        "openActivity", "preview", "reviewPreview", "reviewPreviewCancel", "expandZip", "cancelZipExpansion",
        "dismissActivityNotice", "catalogDrag", "catalogOpen", "catalogOverrides", "libraryContentPreference",
        "libraryAddCategory", "libraryPickPath", "libraryClearPath", "libraryRefresh", "saveWeekPreference",
        "review", "retryScan", "stopScan", "chooseLocation", "retryDownload", "cancelDownload", "openDownloadLocation",
        "deepCourseReview", "deepList", "deepDetail", "deepMark", "deepCreate", "deepCopy", "deepOpenDirectory",
        "deepImport", "deepCancel", "deepApply", "deepClose", "deepHistory", "deepArchive", "deepRestore"
    ];

    internal static readonly string[] Events = [
        "language", "toast", "reset", "session", "courses", "directory", "settings", "comparison", "agentConnections",
        "firstRun", "firstRunAccountSaved", "logExportFinished", "catalogOverrides", "categoryReceipt", "catalogNotice",
        "organizerUnavailable", "review", "reviewConfirmed", "reviewPreviewFinished", "activityNotices", "scanProgress",
        "libraryConfiguration", "libraryStatus", "weekPreferenceFinished", "pickerAccepted", "pickerClosed",
        "download", "downloadProgress", "downloadCancelling", "deepActivity", "deepList", "deepDetail", "deepNotice", "deepMarked",
        "deepHistory", "deepHistoryChanged"
    ];

    internal static object Description => new { version = Version, maxChars = MaxChars, actions = Actions, events = Events };

    internal static bool Accepts(string? action, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || action is null || !Actions.Contains(action, StringComparer.Ordinal)) return false;
        if (data.TryGetProperty("version", out var version) && (version.ValueKind != JsonValueKind.Number ||
            !version.TryGetInt32(out var value) || value != Version)) return false;
        foreach (string name in IdFields)
        {
            if (!data.TryGetProperty(name, out var field)) continue;
            if (field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out long id) || id is <= 0 or > 9007199254740991L)
                return false;
        }
        return action switch
        {
            "reviewPreview" or "reviewPreviewCancel" or "catalogOverrides" or "saveLanguage" or "deepHistory" => data.TryGetProperty("requestId", out _),
            "review" or "catalogOpen" or "deepCourseReview" or "firstRunLocations" => data.TryGetProperty("organizerRequestId", out _),
            "workspaceView" => data.TryGetProperty("view", out var view) && view.ValueKind == JsonValueKind.String &&
                view.GetString() is "courses" or "review" or "downloads" or "settings" or "deep",
            _ => true
        };
    }

    private static readonly string[] IdFields = ["requestId", "organizerRequestId"];
}
