using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static (string, Func<Task>)[] DeepOrganizeTests() =>
    [
        ("deep status rejects malformed UTF-8, ambiguity, wrong types, identity and bounds", DeepProtocolStatus),
        ("deep result rejects an entire invalid batch and accepts only present permitted decisions", DeepProtocolResults),
        ("deep exchange distinguishes missing, busy, unsafe and invalid without writing the source", DeepExchangeRead),
        ("deep progress preserves sequence across bad pairs, timeouts, cancellation and import", DeepProgressFlow),
        ("deep registry isolates account revisions and commits durable snapshots conditionally", DeepRegistryFlow),
        ("deep archive stores only eligible jobs, isolates revisions and restores attachments", DeepArchiveFlow),
        ("deep archive failures preserve a recoverable copy under file contention", DeepArchiveFailureRecovery),
        ("deep archive releases job and byte capacity without losing old ledger compatibility", DeepArchiveCapacityFlow),
        ("deep manual marks are version-bound, encrypted, scoped and atomically replaced", DeepMarkLedgerFlow),
        ("deep candidates distinguish unknown, conflict, explicit Others, manual and placeholder", DeepCandidates),
        ("deep attachments require same item, strong version, safe type, byte hash and size", DeepAttachments),
        ("deep prompt changes language without translating filenames, IDs or protocol", DeepPromptLanguage),
        ("reading guide verifies stamped paragraphs, not untrusted guide text", DeepReadingGuide),
        ("full content requires all attachment bytes and non-empty evidence for recommendations", DeepContentContract),
        ("deep classification applies atomically after persistence and never modifies saved records", DeepApplyAtomic),
        ("deep classification detects manual edit-and-undo, stale or duplicate suggestions", DeepApplyConflicts),
    ];

    private static DeepOrganizeManifest DeepTestManifest() => new(1, Guid.NewGuid(), "人工智能 / Fixture",
        [new("Lecture", "Lecture"), new("Others", "Others")],
        [new("item-a", "资料 A.pdf", "A", "Week 1", "Others", "insufficient_evidence"),
         new("item-b", "资料 B.pdf", "B", "Week 1", "Others", "conflicting_evidence")], []);

    private static string DeepTestStatus(DeepOrganizeManifest manifest, long seq = 1, string phase = "running", int count = 1) =>
        $$"""{"schemaVersion":1,"taskId":"{{manifest.TaskId:D}}","seq":{{seq}},"phase":"{{phase}}","processedCount":{{count}}}""";

    private static string DeepTestResult(DeepOrganizeManifest manifest, long seq = 2) =>
        $$"""{"schemaVersion":1,"taskId":"{{manifest.TaskId:D}}","seq":{{seq}},"items":[{"itemId":"item-a","decision":"recommend","reason":"Matches the lecture","evidence":"Page 1 <b>title</b>","categoryId":"Lecture"},{"itemId":"item-b","decision":"unresolved","reason":"Not sure","evidence":"Filename only"}]}""";

    private static void DeepReject(Action action)
    {
        try { action(); }
        catch (InvalidDataException error) when (error.Message.StartsWith("deep.protocol.", StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("Expected a bounded deep protocol rejection.");
    }

    private static Task DeepContentContract()
    {
        using var temp = new DeepTestDirectory();
        var registry = new DeepOrganizeRegistry(temp.Path);
        var manifest = DeepTestManifest() with { ReviewMode = "content" };
        var job = DeepTestJob(new(Guid.NewGuid(), Guid.NewGuid(), true), manifest);
        Equal(DeepOrganizeCreateStatus.Ready, registry.PreflightCreate(job));
        Equal(DeepOrganizeCreateStatus.Invalid, registry.TryCreateStaged(job));
        Equal(false, Directory.Exists(registry.JobDirectory(manifest.TaskId)));
        var empty = Encoding.UTF8.GetBytes(DeepTestResult(manifest).Replace("Page 1 <b>title</b>", "  ", StringComparison.Ordinal));
        DeepReject(() => DeepOrganizeProtocol.ParseResult(empty, manifest));
        Equal(2, DeepOrganizeProtocol.ParseResult(empty, manifest with { ReviewMode = null }).Items.Length);
        Equal(true, DeepOrganizePrompt.Render(manifest, temp.Path, UiStrings.Chinese).Contains("禁止仅凭标题", StringComparison.Ordinal));
        return Task.CompletedTask;
    }

    private static Task DeepProtocolStatus()
    {
        var manifest = DeepTestManifest();
        string valid = DeepTestStatus(manifest);
        Equal(1, DeepOrganizeProtocol.ParseStatus(Encoding.UTF8.GetBytes(valid), manifest).ProcessedCount);
        Equal("submitted", DeepOrganizeProtocol.ParseStatus(Encoding.UTF8.GetBytes(DeepTestStatus(manifest, 2, "submitted", 2)), manifest).Phase);
        foreach (string json in new[] { "null", "[]", "{", valid + "{}", valid.Replace("\"seq\":1", "\"seq\":1,\"s\\u0065q\":2"),
            valid.Replace("\"phase\"", "\"unknown\""), valid.Replace("\"running\"", "\"unknown\""), valid.Replace("\"seq\":1", "\"seq\":\"1\""),
            valid.Replace("\"seq\":1", "\"seq\":9223372036854775808"), valid.Replace("\"seq\":1", "\"seq\":1.5"),
            valid.Replace(manifest.TaskId.ToString("D"), Guid.NewGuid().ToString("D")), DeepTestStatus(manifest, 0),
            DeepTestStatus(manifest, count: -1), DeepTestStatus(manifest, count: 3), DeepTestStatus(manifest, phase: "submitted"),
            valid.Insert(valid.Length - 1, ",\"message\":\"\\uD800\""), valid.Insert(valid.Length - 1, ",\"message\":\"\\u0000\""),
            valid.Insert(valid.Length - 1, ",\"message\":\"" + new string('x', 513) + "\""),
            valid.Insert(valid.Length - 1, ",\"message\":[]") })
            DeepReject(() => DeepOrganizeProtocol.ParseStatus(Encoding.UTF8.GetBytes(json), manifest));
        DeepReject(() => DeepOrganizeProtocol.ParseStatus(new byte[] { 0xff, 0xc0, 0x80 }, manifest));
        DeepReject(() => DeepOrganizeProtocol.ParseStatus(new byte[DeepOrganizeProtocol.MaxStatusBytes + 1], manifest));
        return Task.CompletedTask;
    }

    private static Task DeepProtocolResults()
    {
        var manifest = DeepTestManifest();
        string valid = DeepTestResult(manifest);
        Equal("Page 1 <b>title</b>", DeepOrganizeProtocol.ParseResult(Encoding.UTF8.GetBytes(valid), manifest).Items[0].Evidence);
        foreach (string json in new[] { valid.Replace("item-b", "item-a"), valid.Replace("item-b", "unregistered"),
            valid.Replace("\"Lecture\"", "\"../../Lecture\""), valid.Replace("\"Lecture\"", "\"lecture\""),
            valid.Replace("\"Lecture\"", "null"), valid.Replace(",\"categoryId\":\"Lecture\"", ""),
            valid.Replace("Not sure", "  "), valid.Replace("Not sure", new string('x', 513)),
            valid.Replace("Filename only", new string('x', 1025)), valid.Replace("\"unresolved\"", "\"recommend\""),
            valid.Replace("\"unresolved\"", "\"execute\""), valid.Replace("\"unresolved\"", "\"unresolved\",\"categoryId\":null"),
            valid.Replace("\"evidence\":\"Filename only\"", "\"evidence\":123"),
            valid.Replace("\"reason\":", "\"path\":\"C:/test\",\"reason\":"),
            valid + new string(' ', DeepOrganizeProtocol.MaxResultBytes),
            valid[..valid.IndexOf("},{", StringComparison.Ordinal)] + "}]}" })
            DeepReject(() => DeepOrganizeProtocol.ParseResult(Encoding.UTF8.GetBytes(json), manifest));

        DeepReject(() => DeepOrganizeProtocol.ParseResult("[[[[[[[0]]]]]]]"u8.ToArray(), manifest));
        var oversizedManifest = manifest with { Items = Enumerable.Range(1, 31).Select(i => manifest.Items[0] with { ItemId = $"item-{i}" }).ToArray() };
        byte[] oversizedPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new DeepOrganizeResult(1, oversizedManifest.TaskId, 2,
            oversizedManifest.Items.Select(item => new DeepOrganizeResultItem(item.ItemId, "unresolved", "Unknown", "Filename only")).ToArray()),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        DeepReject(() => DeepOrganizeProtocol.ParseResult(oversizedPayload, oversizedManifest));
        // Deterministic invalid UTF-8, independent of the structural and depth cases above.
        var random = new Random(161803);
        for (int i = 0; i < 150; i++)
        {
            var bytes = new byte[random.Next(1, 600)];
            random.NextBytes(bytes);
            bytes[0] = 0x80;
            DeepReject(() => DeepOrganizeProtocol.ParseResult(bytes, manifest));
        }
        return Task.CompletedTask;
    }

    private static Task DeepExchangeRead()
    {
        using var temp = new DeepTestDirectory();
        string directory = temp.Path;
        var manifest = DeepTestManifest();
        string status = System.IO.Path.Combine(directory, "status.json");
        string result = System.IO.Path.Combine(directory, "result.json");
        Equal(DeepOrganizeReadState.Missing, DeepOrganizeExchange.ReadStatus(directory, manifest).State);
        File.WriteAllText(status, DeepTestStatus(manifest));
        var original = File.ReadAllBytes(status);
        using (File.Open(status, FileMode.Open, FileAccess.Write, FileShare.None))
            Equal(DeepOrganizeReadState.Busy, DeepOrganizeExchange.ReadStatus(directory, manifest).State);
        Equal(1L, DeepOrganizeExchange.ReadStatus(directory, manifest).Value!.Seq);
        Equal(true, original.SequenceEqual(File.ReadAllBytes(status)));
        Directory.CreateDirectory(result);
        Equal(DeepOrganizeReadState.Unsafe, DeepOrganizeExchange.ReadResult(directory, manifest).State);
        Directory.Delete(result);
        File.WriteAllText(result, "{");
        var malformed = DeepOrganizeExchange.ReadResult(directory, manifest);
        Equal(DeepOrganizeReadState.Invalid, malformed.State);
        Equal("deep.protocol.format", malformed.Issue);
        File.WriteAllBytes(result, new byte[DeepOrganizeProtocol.MaxResultBytes + 1]);
        Equal("deep.protocol.size", DeepOrganizeExchange.ReadResult(directory, manifest).Issue);
        File.WriteAllText(result, DeepTestResult(manifest));
        Equal(2, DeepOrganizeExchange.ImportResult(result, manifest).Value!.Items.Length);
        return Task.CompletedTask;
    }

    private sealed class DeepTestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("moodle-deep-tests-").FullName;

        public void Dispose()
        {
            string resolved = System.IO.Path.GetFullPath(Path);
            string parent = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()));
            if (!string.Equals(System.IO.Path.GetDirectoryName(resolved), parent, StringComparison.OrdinalIgnoreCase) ||
                !System.IO.Path.GetFileName(resolved).StartsWith("moodle-deep-tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected deep fixture directory.");
            Directory.Delete(resolved, recursive: true);
        }
    }
}
