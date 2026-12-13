using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace MoodleCourseDownloader.Core;

internal static class CourseOfficePreview
{
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypePrefix = "application/vnd.openxmlformats-officedocument.";

    internal static bool Matches(byte[] bytes, string extension, CancellationToken token)
    {
        (string format, string subtype, string element) = extension switch
        {
            ".pptx" => ("presentationml", "presentation", "presentation"),
            ".docx" => ("wordprocessingml", "document", "document"),
            ".xlsx" => ("spreadsheetml", "sheet", "workbook"),
            _ => throw new ArgumentOutOfRangeException(nameof(extension))
        };
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            if (zip.Entries.Count is < 3 or > 20000)
                return false;
            var parts = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                token.ThrowIfCancellationRequested();
                bool directory = entry.FullName.EndsWith('/');
                if (PartPath(directory ? entry.FullName[..^1] : entry.FullName) is not { } path || IsMacroPart(path))
                    return false;
                if (!directory && !parts.TryAdd(path, entry))
                    return false;
            }

            var types = ReadMetadata(parts.GetValueOrDefault("[Content_Types].xml"), 2 * 1024 * 1024);
            var relationships = ReadMetadata(parts.GetValueOrDefault("_rels/.rels"), 256 * 1024);
            if (types?.Name != Types + "Types" || relationships?.Name != Relationships + "Relationships" ||
                types.Elements().Any(type => IsMacroPart((string?)type.Attribute("ContentType") ?? "")))
                return false;

            var main = relationships.Elements(Relationships + "Relationship").Where(rel => (string?)rel.Attribute("Type") is
                "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" or
                "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument").Take(2).ToArray();
            if (main.Length != 1 || (string?)main[0].Attribute("TargetMode") is not (null or "Internal") ||
                PartPath((string?)main[0].Attribute("Target")) is not { } target || !parts.TryGetValue(target, out var document))
                return false;

            var overrides = types.Elements(Types + "Override").Where(type =>
                string.Equals(PartPath((string?)type.Attribute("PartName")), target, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (overrides.Length != 1 || (string?)overrides[0].Attribute("ContentType") != $"{ContentTypePrefix}{format}.{subtype}.main+xml")
                return false;

            // The main part must actually be the declared document type, not an arbitrary file inside a ZIP.
            token.ThrowIfCancellationRequested();
            const int mainPartLimit = 64 * 1024 * 1024;
            if (document.Length > mainPartLimit) return false;
            using var stream = document.Open();
            using var xml = XmlReader.Create(stream, XmlSettings(mainPartLimit));
            if (xml.MoveToContent() != XmlNodeType.Element || xml.LocalName != element ||
                xml.NamespaceURI != $"http://schemas.openxmlformats.org/{format}/2006/main" &&
                xml.NamespaceURI != $"http://purl.oclc.org/ooxml/{format}/main")
                return false;
            while (xml.Read()) token.ThrowIfCancellationRequested();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static XElement? ReadMetadata(ZipArchiveEntry? entry, int limit)
    {
        if (entry is null || entry.Length > limit)
            return null;
        using var input = entry.Open();
        using var xml = XmlReader.Create(input, XmlSettings(limit));
        return XDocument.Load(xml).Root;
    }

    private static XmlReaderSettings XmlSettings(int limit) => new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        MaxCharactersInDocument = limit
    };

    private static string? PartPath(string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        string path = Uri.UnescapeDataString(name.StartsWith('/') ? name[1..] : name);
        return path.AsSpan().IndexOfAny("\\:#?") < 0 && !path.Any(char.IsControl) &&
            path.Split('/').All(part => part is not ("" or "." or "..")) ? path : null;
    }

    private static bool IsMacroPart(string part) =>
        part.Contains("macroenabled", StringComparison.OrdinalIgnoreCase) ||
        part.Contains("vbaproject", StringComparison.OrdinalIgnoreCase) ||
        part.Contains("vbadata", StringComparison.OrdinalIgnoreCase) ||
        part.Contains("macrosheet", StringComparison.OrdinalIgnoreCase);
}
