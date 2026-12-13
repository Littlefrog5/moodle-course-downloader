using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private string T(string key, params object?[] args) => UiStrings.Render(L(key, args), _preferences.Language);

    private async Task SaveLanguageAsync(JsonElement data)
    {
        long requestId = Number(data, "requestId");
        if (requestId <= 0) return;

        string? requested = TextValue(data, "language");
        UiMessage? message = null;
        if (!_settingsViewVisible || _nativeDialogOpen || !UiStrings.IsSupported(requested))
            message = L("settings.invalidLanguage");
        else if (requested != _preferences.Language || !_preferenceWrite.IsCompleted)
        {
            try
            {
                await SavePreferenceChangeAsync(current => current with { Language = requested! });
                if (_closing) return;
                Text = T("app.title");
                message = L("settings.languageChanged");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                message = L("settings.languageFailure");
            }
        }
        Send("language", new { requestId, language = _preferences.Language, message });
    }

    internal static UiMessage ProbeFailure(MoodleProbeResult result) => result.FailureStage switch
    {
        ProbeFailureStage.SessionImport => L("probe.importFailed"),
        ProbeFailureStage.CoursesPage => L("probe.coursePageFailed"),
        ProbeFailureStage.CoursesPageConfiguration => L("probe.invalidCoursePage"),
        ProbeFailureStage.CoursesService => L("probe.serviceInvalid"),
        ProbeFailureStage.CoursesPagination => L("probe.incompleteList"),
        ProbeFailureStage.CoursesServiceError when result.MoodleErrorCode is { } code =>
            L("probe.serviceErrorCode", code),
        ProbeFailureStage.CoursesServiceError => L("probe.serviceError"),
        _ => L("probe.unrecognized")
    };

    internal static UiMessage ClassificationReason(CourseMaterialReviewReason reason) => reason switch
    {
        CourseMaterialReviewReason.ConflictingEvidence => L("evidence.conflict"),
        _ => L("evidence.insufficient")
    };
}
