using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MoodleCourseDownloader.Core;

public sealed record DeepOrganizeCategory(string Id, string Name);
public sealed record DeepOrganizeItem(string ItemId, string FileName, string ActivityTitle,
    string SectionName, string CurrentCategoryId, string ReasonCode, string? SourceFolder = null,
    string? ZipMemberPath = null, string? Note = null, string? Attachment = null);
public sealed record DeepOrganizeReference(string FileName, string CategoryId, string ReasonCode);
public sealed record DeepOrganizeManifest(int SchemaVersion, Guid TaskId, string CourseName,
    DeepOrganizeCategory[] Categories, DeepOrganizeItem[] Items, DeepOrganizeReference[] References,
    string? ReviewMode = null);
public sealed record DeepOrganizeStatus(int SchemaVersion, Guid TaskId, long Seq, string Phase,
    int ProcessedCount, string? Message = null);
public sealed record DeepOrganizeResultItem(string ItemId, string Decision, string Reason, string Evidence,
    string? CategoryId = null);
public sealed record DeepOrganizeResult(int SchemaVersion, Guid TaskId, long Seq, DeepOrganizeResultItem[] Items);

// Host-only snapshots; never written to task.json or passed to the WebView.
public readonly record struct CourseCategoryEditStamp(Guid Epoch, Guid Mark);
public sealed record DeepOrganizeAttachmentStamp(string? LocalPath, string Sha256, long Length,
    MoodleFileVersion? DownloadVersion = null);
public sealed record DeepOrganizeSourceStamp(long CourseId, string Key, long ActivityId, long? ActivityRevision,
    string FileName, string ActivityTitle, string SectionName, string? SourceFolder, string? ZipMemberPath,
    string? ZipSha256, MoodleFileVersion? KnownVersion, string? OriginalOverride, CourseCategoryEditStamp EditStamp,
    DeepOrganizeAttachmentStamp? Attachment = null, string? FolderMemberIdentity = null);

public static class DeepOrganizeProtocol
{
    public const int Version = 1;
    public const int MaxItems = 30;
    public const int MaxReferences = 8;
    public const int MaxStatusBytes = 16 * 1024;
    public const int MaxResultBytes = 256 * 1024;
    public const int MaxReason = 512;
    public const int MaxEvidence = 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 16
    };

    public static DeepOrganizeStatus ParseStatus(ReadOnlyMemory<byte> bytes, DeepOrganizeManifest manifest) =>
        Decode(bytes, MaxStatusBytes, root =>
        {
            var fields = Fields(root, "schemaVersion", "taskId", "seq", "phase", "processedCount", "message");
            long seq = Envelope(fields, manifest);
            string phase = Text(Required(fields, "phase"), 16, trim: false);
            int total = manifest.Items.Length;
            if (total is < 1 or > MaxItems) throw Error("items");
            if (phase is not ("running" or "submitted" or "failed") ||
                !Integer(Required(fields, "processedCount"), out long count) || count < 0 || count > total ||
                (phase == "submitted" && count != total))
                throw Error("progress");
            string? message = fields.TryGetValue("message", out var value) ? Text(value, MaxReason, allowEmpty: true) : null;
            return new DeepOrganizeStatus(Version, manifest.TaskId, seq, phase, (int)count, message);
        });

    public static DeepOrganizeResult ParseResult(ReadOnlyMemory<byte> bytes, DeepOrganizeManifest manifest) =>
        Decode(bytes, MaxResultBytes, root =>
        {
            var fields = Fields(root, "schemaVersion", "taskId", "seq", "items");
            long seq = Envelope(fields, manifest);
            var array = Required(fields, "items");
            if (manifest.Items.Length is < 1 or > MaxItems || array.ValueKind != JsonValueKind.Array ||
                array.GetArrayLength() != manifest.Items.Length)
                throw Error("items");

            var remaining = manifest.Items.Select(item => item.ItemId).ToHashSet(StringComparer.Ordinal);
            var categories = manifest.Categories.Select(category => category.Id).ToHashSet(StringComparer.Ordinal);
            var decisions = new Dictionary<string, DeepOrganizeResultItem>(StringComparer.Ordinal);
            foreach (var item in array.EnumerateArray())
            {
                var row = Fields(item, "itemId", "decision", "categoryId", "reason", "evidence");
                string id = Text(Required(row, "itemId"), 64, trim: false);
                if (!remaining.Remove(id)) throw Error("items");

                string decision = Text(Required(row, "decision"), 16, trim: false);
                string? category = null;
                if (decision == "recommend")
                {
                    category = Text(Required(row, "categoryId"), 64, trim: false);
                    if (!categories.Contains(category)) throw Error("category");
                }
                else if (decision != "unresolved" || row.ContainsKey("categoryId"))
                    throw Error("decision");

                decisions.Add(id, new(id, decision, Text(Required(row, "reason"), MaxReason),
                    Text(Required(row, "evidence"), MaxEvidence, allowEmpty: manifest.ReviewMode != "content" || decision != "recommend"), category));
            }
            if (remaining.Count != 0) throw Error("items");
            return new DeepOrganizeResult(Version, manifest.TaskId, seq, manifest.Items.Select(item => decisions[item.ItemId]).ToArray());
        });

    private static T Decode<T>(ReadOnlyMemory<byte> bytes, int maximum, Func<JsonElement, T> parse)
    {
        if (bytes.Length == 0 || bytes.Length > maximum) throw Error("size");
        try
        {
            if (bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
            // JsonDocument can defer UTF-8/escape validation until a string is materialized.
            _ = StrictUtf8.GetCharCount(bytes.Span);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 6 });
            return parse(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or InvalidOperationException or FormatException)
        {
            throw Error("format");
        }
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Error("format");
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (Array.IndexOf(allowed, property.Name) < 0 || !fields.TryAdd(property.Name, property.Value))
                throw Error("fields");
        return fields;
    }

    private static JsonElement Required(Dictionary<string, JsonElement> fields, string key) =>
        fields.TryGetValue(key, out var result) ? result : throw Error("fields");

    private static long Envelope(Dictionary<string, JsonElement> fields, DeepOrganizeManifest manifest)
    {
        if (!Integer(Required(fields, "schemaVersion"), out long version) || version != Version)
            throw Error("version");
        string id = Text(Required(fields, "taskId"), 36, trim: false);
        if (id.Length != 36 || !Guid.TryParseExact(id, "D", out Guid task) || task != manifest.TaskId || task == Guid.Empty)
            throw Error("task");
        if (!Integer(Required(fields, "seq"), out long seq) || seq < 1) throw Error("sequence");
        return seq;
    }

    private static bool Integer(JsonElement value, out long number)
    {
        number = 0;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out number);
    }

    private static string Text(JsonElement value, int maximum, bool allowEmpty = false, bool trim = true)
    {
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text || text.Length > maximum ||
            text.Any(c => char.IsControl(c) && (!trim || c is not ('\n' or '\r' or '\t'))))
            throw Error("text");
        if (trim) text = text.Trim();
        if (!allowEmpty && string.IsNullOrWhiteSpace(text)) throw Error("text");
        return text;
    }

    internal static InvalidDataException Error(string code) => new("deep.protocol." + code);
}
