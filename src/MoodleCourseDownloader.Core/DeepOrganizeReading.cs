using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace MoodleCourseDownloader.Core;

// Derived text is an aid, never a source of authority. Audit the stamped bytes again on receipt.
public static class DeepOrganizeReading
{
    private const int MaxLocations = 500;
    private const int MaxText = 96_000;
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Slides = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static string Normalize(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static IEnumerable<(string Location, string Text)> Extract(Stream stream, string extension)
    {
        if (extension == ".pdf")
        {
            using var pdf = PdfDocument.Open(stream);
            for (int n = 1; n <= Math.Min(pdf.NumberOfPages, MaxLocations + 1); n++)
                yield return ($"Page {n}", ContentOrderTextExtractor.GetText(pdf.GetPage(n)));
            yield break;
        }
        if (extension is not (".docx" or ".pptx")) yield break;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        long budget = 16 * 1024 * 1024;
        XDocument Part(string name)
        {
            var entry = zip.GetEntry(name) ?? throw new InvalidDataException();
            if (entry.Length > 4 * 1024 * 1024 || (budget -= entry.Length) < 0) throw new InvalidDataException();
            using var input = entry.Open();
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4 * 1024 * 1024
            });
            return XDocument.Load(reader);
        }
        int index = 0;
        if (extension == ".docx")
        {
            foreach (var p in Part("word/document.xml").Descendants(Word + "p"))
            {
                string text = string.Concat(p.Descendants(Word + "t").Where(t => t.Ancestors(Word + "p").First() == p).Select(t => t.Value));
                if (!string.IsNullOrWhiteSpace(text)) yield return ($"Paragraph {++index}", text);
            }
            yield break;
        }
        // File numbers need not match the visible order after reordering slides.
        var links = Part("ppt/_rels/presentation.xml.rels").Root!.Elements()
            .Where(e => (string?)e.Attribute("TargetMode") != "External")
            .ToDictionary(e => e.Attribute("Id")!.Value, e => e.Attribute("Target")!.Value, StringComparer.Ordinal);
        foreach (var id in Part("ppt/presentation.xml").Descendants(Slides + "sldId"))
        {
            string target = links[id.Attribute(Relationships + "id")!.Value];
            if (target.StartsWith("/ppt/", StringComparison.Ordinal)) target = target[5..];
            if (!Regex.IsMatch(target, @"^slides/slide[0-9]+\.xml$")) throw new InvalidDataException();
            var paragraphs = Part("ppt/" + target).Descendants(Drawing + "p");
            yield return ($"Slide {++index}", string.Join(' ', paragraphs.Select(p => string.Concat(p.Descendants(Drawing + "t").Select(t => t.Value)))));
        }
    }

    private sealed record Reading(string ItemId, string State, Dictionary<string, string> Locations);

    private static Reading Read(DeepOrganizeJob job, string directory, DeepOrganizeItem item)
    {
        string id = item.ItemId;
        var unavailable = new Reading(id, "inspect-original", []);
        if (job.Manifest.ReviewMode != "content" || !job.Sources.TryGetValue(id, out var source) ||
            source.Attachment is not { } stamp || stamp.Length is <= 0 or > DeepOrganizeSources.MaxAttachmentBytes ||
            CoursePreviewApplication.ExtensionFor(source.FileName) is not { } ext || id.Length is 0 or > 64 ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') || item.Attachment != $"attachments/{id}{ext}") return unavailable;
        try
        {
            string path = Path.Combine(directory, item.Attachment);
            CourseLibraryFileSystem.CheckDirectory(Path.GetDirectoryName(path)!, create: false);
            CourseLibraryFileSystem.EnsureRegularFile(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != stamp.Length || !Convert.ToHexString(SHA256.HashData(stream)).Equals(stamp.Sha256, StringComparison.OrdinalIgnoreCase))
                return unavailable;
            stream.Position = 0;
            var locations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int remaining = MaxText;
            bool partial = false;
            foreach (var (location, value) in Extract(stream, ext))
            {
                string text = Normalize(value);
                if (text.Length == 0) { partial = true; continue; }
                if (locations.Count >= MaxLocations || (remaining -= text.Length) < 0) { partial = true; break; }
                locations.Add(location, text);
            }
            return locations.Count == 0 ? unavailable : new(id, partial ? "partial" : "text-only", locations);
        }
        // Unsupported, encrypted or damaged documents must not break task creation or the review loop.
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException)) { return unavailable; }
    }

    internal static void WriteGuide(DeepOrganizeJob job, string directory)
    {
        if (job.Manifest.ReviewMode != "content") return;
        var documents = job.Manifest.Items.Select(item => Read(job, directory, item)).ToArray();
        var data = JsonSerializer.SerializeToUtf8Bytes(new { job.Manifest.TaskId, documents }, DeepOrganizeProtocol.Json);
        DeepOrganizeRegistry.WriteAtomic(Path.Combine(directory, "reading-guide.json"), data, replace: false);
    }

    private static readonly Regex Citation = new("""\G[\s.;,。；，]*(?:(?<where>(?:Paragraph|Slide|Page) [1-9][0-9]{0,5})\s*[:：]\s*)?(?:"(?<quote>[^"\r\n]+)"|‘(?<quote>[^’\r\n]+)’|“(?<quote>[^”\r\n]+)”|'(?<quote>[^'\r\n]+)')""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static string Check(string evidence, IReadOnlyDictionary<string, string> locations)
    {
        if (locations.Count == 0 || evidence.Length > DeepOrganizeProtocol.MaxEvidence) return "unverified";
        string? where = null;
        int end = 0;
        bool unknown = false;
        foreach (Match m in Citation.Matches(evidence))
        {
            if (m.Groups["where"].Success) where = m.Groups["where"].Value;
            string quote = Normalize(m.Groups["quote"].Value);
            if (where is null || quote.Length == 0) return "unverified";
            if (!locations.TryGetValue(where, out string? text)) unknown = true;
            else if (!text.Contains(quote, StringComparison.Ordinal)) return "mismatch";
            end = m.Index + m.Length;
        }
        return !unknown && end > 0 && evidence[end..].Trim(' ', '\t', '\r', '\n', '.', '。', ';', '；').Length == 0 ? "matched" : "unverified";
    }

    public static DeepOrganizeJob Audit(DeepOrganizeJob job, string directory)
    {
        if (job.Manifest.ReviewMode != "content" || job.Result is not { } result) return job;
        var decisions = result.Items.ToDictionary(i => i.ItemId, StringComparer.Ordinal);
        var checks = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in job.Manifest.Items)
        {
            var doc = Read(job, directory, item);
            checks[item.ItemId] = Check(decisions[item.ItemId].Evidence, doc.Locations);
        }
        return job with { EvidenceChecks = checks };
    }
}
