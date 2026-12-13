using System.IO.Compression;
using System.Text;

internal static class OfficePreviewFixture
{
    internal static byte[] Build(string extension, string? contentType = null, string? document = null,
        string? extraPart = null, bool external = false)
    {
        (string folder, string file, string format, string subtype, string element) = extension switch
        {
            ".pptx" => ("ppt", "presentation", "presentationml", "presentation", "presentation"),
            ".docx" => ("word", "document", "wordprocessingml", "document", "document"),
            ".xlsx" => ("xl", "workbook", "spreadsheetml", "sheet", "workbook"),
            _ => throw new ArgumentOutOfRangeException(nameof(extension))
        };
        string part = $"{folder}/{file}.xml";
        contentType ??= $"application/vnd.openxmlformats-officedocument.{format}.{subtype}.main+xml";
        document ??= $"<{element} xmlns=\"http://schemas.openxmlformats.org/{format}/2006/main\"/>";
        string target = external ? "Target=\"https://example.invalid/course\" TargetMode=\"External\"" : $"Target=\"{part}\"";
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }
            Add("[Content_Types].xml", $"""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Override PartName="/{part}" ContentType="{contentType}"/>
                </Types>
                """);
            Add("_rels/.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" {target}/>
                </Relationships>
                """);
            Add(part, document);
            if (extraPart is not null) Add(extraPart, "Fixture placeholder");
        }
        return buffer.ToArray();
    }
}
