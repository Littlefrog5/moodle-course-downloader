using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private sealed record PreviewRequest(bool InOrganizer, long Id, CancellationTokenSource Cancellation);
    private readonly ExternalCoursePreview _externalCoursePreview;
    private readonly Func<CoursePreviewKind, string?> _pickPreviewApplication;
    private bool _settingsViewVisible;

    private static UiMessage PreviewKindLabel(CoursePreviewKind kind) => kind switch
    {
        CoursePreviewKind.Pdf => L("common.raw", "PDF"),
        CoursePreviewKind.Image => L("preview.kindImage"),
        CoursePreviewKind.PowerPoint => L("preview.kindPptx"),
        CoursePreviewKind.Word => L("preview.kindDocx"),
        CoursePreviewKind.Excel => L("preview.kindXlsx"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private object[] PreviewApplications() => Enum.GetValues<CoursePreviewKind>().Select(kind =>
    {
        CoursePreviewApplication app = _preferences.GetPreviewApplication(kind);
        return (object)new
        {
            kind = kind.ToString(), label = PreviewKindLabel(kind), mode = app.Mode.ToString(),
            canUseBuiltIn = CoursePreviewApplication.HasBuiltInViewer(kind),
            application = app.Mode == CoursePreviewMode.Custom ? Path.GetFileName(app.ExecutablePath) : null
        };
    }).ToArray();

    private async Task SavePreviewApplicationAsync(JsonElement data)
    {
        string? kindName = TextValue(data, "kind");
        string? modeName = TextValue(data, "mode");
        if (!_settingsViewVisible || _nativeDialogOpen ||
            !Enum.TryParse(kindName, out CoursePreviewKind kind) || kind.ToString() != kindName || !Enum.IsDefined(kind) ||
            !Enum.TryParse(modeName, out CoursePreviewMode mode) || mode.ToString() != modeName || !Enum.IsDefined(mode) ||
            mode == CoursePreviewMode.BuiltIn && !CoursePreviewApplication.HasBuiltInViewer(kind))
        {
            PublishSettings(previewMessage: L("preview.unsupportedMode"));
            return;
        }

        string? executable = null;
        try
        {
            if (mode == CoursePreviewMode.Custom)
            {
                var identity = _identity.Token;
                _nativeDialogOpen = true;
                try { executable = _pickPreviewApplication(kind); }
                finally { _nativeDialogOpen = false; }
                if (!Current(identity) || _closingAfterCatalogSave || !_settingsViewVisible)
                    return;
                if (executable is null)
                {
                    PublishSettings(); // The picker was cancelled. Keep the previous setting.
                    return;
                }
                if (!CoursePreviewApplication.IsExecutablePath(executable) || !File.Exists(executable))
                {
                    PublishSettings(previewMessage: L("preview.invalidExe"));
                    return;
                }
            }

            await SavePreferenceChangeAsync(current =>
            {
                var choices = current.PreviewApplications is { } previous
                    ? new Dictionary<CoursePreviewKind, CoursePreviewApplication>(previous) : [];
                choices[kind] = new(mode, executable);
                return current with { PreviewApplications = choices };
            });
            PublishSettings(previewMessage: L("preview.modeSaved"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            PublishSettings(previewMessage: L("preview.preferenceSaveFailed"));
        }
    }

    private string? PickPreviewApplication(CoursePreviewKind kind)
    {
        using var picker = new OpenFileDialog
        {
            Title = T("preview.pickerTitle", PreviewKindLabel(kind)),
            Filter = T("preview.windowsExe"),
            CheckFileExists = true, CheckPathExists = true, RestoreDirectory = true, AddExtension = false
        };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private async Task<DialogResult> PresentPreviewAsync(string title, MoodleCourseFileResult file,
        Func<bool> isCurrent, CancellationToken token, UiMessage? organizerSource = null, Action? beforeBuiltIn = null)
    {
        bool CanPresent() => !_nativeDialogOpen && !_closingAfterCatalogSave && isCurrent();
        if (!CanPresent()) return DialogResult.Cancel;

        var kind = CoursePreviewApplication.KindFor(file.FileName ?? title) ??
            CoursePreviewApplication.KindFor("preview" + file.PreviewExtension);
        if (kind is { } format && _preferences.GetPreviewApplication(format) is { Mode: not CoursePreviewMode.BuiltIn } external)
        {
            UiMessage? message = await _externalCoursePreview.OpenAsync(file, external, CanPresent, token);
            if (message is not null && CanPresent()) Send("toast", new { message });
            return DialogResult.Cancel;
        }

        beforeBuiltIn?.Invoke();
        using var dialog = new WorkspacePreviewDialog(title, file, Font, organizerSource, _preferences.Language);
        _nativeDialogOpen = true;
        try { return dialog.ShowDialog(this); }
        finally { _nativeDialogOpen = false; }
    }
}
