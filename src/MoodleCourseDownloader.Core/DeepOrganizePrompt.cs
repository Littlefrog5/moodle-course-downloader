using System.Text.Encodings.Web;
using System.Text.Json;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader.Core;

public static class DeepOrganizePrompt
{
    private static readonly JsonSerializerOptions VisibleData = new(DeepOrganizeProtocol.Json) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Render(DeepOrganizeManifest manifest, string registeredDirectory, string language)
    {
        string T(string key, params object?[] args) => UiStrings.Render(L("deep.prompt." + key, args), language);
        var first = manifest.Items[0];
        string resultSample = JsonSerializer.Serialize(new DeepOrganizeResult(1, manifest.TaskId, 2,
            [new(first.ItemId, "recommend", T("sampleReason"), T("sampleEvidence"), manifest.Categories[0].Id)]), VisibleData);
        string runningSample = JsonSerializer.Serialize(new DeepOrganizeStatus(1, manifest.TaskId, 1, "running", 0), VisibleData);
        string submittedSample = JsonSerializer.Serialize(new DeepOrganizeStatus(1, manifest.TaskId, 2, "submitted", manifest.Items.Length), VisibleData);
        string handedOff = JsonSerializer.Serialize(manifest, VisibleData);
        // The Windows JSON formatter can emit CRLF; a WebView textarea normalizes that to LF.
        // Canonicalize at the shared renderer so the visible value and clipboard use the same bytes.
        return string.Join("\n\n", T("intro", registeredDirectory), manifest.ReviewMode == "content" ? T("content") + "\n" + T("guide") : T("limits"),
            T("rubric"), T("decisions"), T("workflow"), T("files"),
            T("examples", runningSample, resultSample, submittedSample), T("data"), handedOff).Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
