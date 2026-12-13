using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed partial class WorkspaceScenarios
{
    internal async Task RunAgentSetupScenariosAsync()
    {
        var root = Directory.CreateDirectory(AccountPath("agent-setup")).FullName;
        var installed = Directory.CreateDirectory(Path.Combine(root, "中文 安装路径", "Agent"));
        var executable = Path.Combine(installed.FullName, "MoodleCourseDownloader.Agent.exe");
        var guide = Path.Combine(installed.FullName, "AGENT-SETUP.md");
        File.WriteAllText(executable, "Fixture only; never executed.");
        File.WriteAllText(guide, "Fixture guide");
        string install = installed.Parent!.FullName;
        string desktopA = Directory.CreateDirectory(Path.Combine(root, "desktop-a", "Agent")).Parent!.FullName;
        string desktopB = Directory.CreateDirectory(Path.Combine(root, "desktop-b")).FullName;
        var bundled = new AgentSetup(desktopA);
        File.WriteAllText(bundled.Executable, "Portable fixture only; never executed.");
        File.WriteAllText(bundled.Guide, "Portable guide");
        foreach (string? unavailable in new[] { null, "", "relative", @"C:drive-relative", @"\\unreachable-host\share\install",
                     Path.GetPathRoot(root), Path.Combine(root, "missing"), Path.Combine(root, "bad\0path") })
        {
            var fallback = new AgentSetup(desktopA, unavailable);
            Check(fallback.Executable == bundled.Executable && fallback.Available, "Unavailable registration preserves the bundled Agent.");
        }
        string withoutGuide = Directory.CreateDirectory(Path.Combine(root, "no-guide", "Agent")).FullName;
        File.WriteAllText(Path.Combine(withoutGuide, Path.GetFileName(executable)), "Fixture only; never executed.");
        var incomplete = new AgentSetup(desktopA, Path.GetDirectoryName(withoutGuide));
        Check(incomplete.Directory == withoutGuide && !incomplete.Available, "A missing guide disables copy without rebinding a valid registered executable.");
        var registeredA = new AgentSetup(desktopA, install + Path.DirectorySeparatorChar);
        var registeredB = new AgentSetup(desktopB, install);
        Check(registeredA.Executable == executable && registeredA.Directory == registeredB.Directory &&
            registeredA.Configuration("deepseek-harness") == registeredB.Configuration("deepseek-harness"),
            "Both desktop locations use the same registered identity and DSH command, not their companion folders.");

        var fixture = new MoodleFixture();
        var copied = new List<string>();
        var timing = WorkspaceCatalogTiming.Default with { Background = false };
        WorkspaceScenarios Open(string profile, AgentSetup setup) => new(root, null, fixture,
            new(Path.Combine(root, "accounts.dpapi")), profile, timing,
            agentSetup: setup, agentClipboard: copied.Add);
        string Policy(string fragment) => $"document.querySelector('[data-i18n=\"agent.policy\"]').textContent.includes({Js(fragment)})";

        await RunZipWindowAsync(Open("installed", registeredA), async ui =>
        {
            await OpenAgentSettingsAsync(ui);
            await ui.WaitJs("!$('agentCopyConfig').disabled && !$('agentCopyForAi').disabled && $('agentUnavailable').hidden", "Agent setup is available");
            using (var stop = new CancellationTokenSource())
            {
                var fixedSession = new AgentConnections(registeredB.Directory).PublishAsync("Fixed entry fixture", stop.Token);
                var otherSession = new AgentConnections(bundled.Directory).PublishAsync("Other installation", stop.Token);
                try
                {
                    await ui.WaitJs("$('agentConnectionStatus').hasAttribute('data-connected') && $('agentConnectionNames').textContent === 'Fixed entry fixture'",
                        "the desktop observes the fixed session shared with the second location, but ignores its own bundled Agent");
                }
                finally { stop.Cancel(); await Task.WhenAll(fixedSession, otherSession); }
            }
            Check(await ui.Eval<bool>("$('agentSetupHeading').textContent === 'Agent 接入' && " + Policy("不覆盖原文件")), "Chinese Agent setup and policy.");
            var ids = new[] { "claude-code", "codex", "deepseek-harness", "opencode-v1", "opencode-v2" };
            Check((await ui.Eval<string[]>("Array.from($('agentHarness').options, option => option.value)")).SequenceEqual(ids), "All five template choices in the UI.");
            for (int i = 0; i < ids.Length; i++)
            {
                int expected = i + 1;
                await ui.Change("#agentHarness", ids[i]);
                await ui.Click("#agentCopyConfig");
                await WaitUntil(() => copied.Count == expected, "copy " + ids[i]);
            }

            using var claude = JsonDocument.Parse(copied[0]);
            var claudeEntry = SingleServer(claude.RootElement.GetProperty("mcpServers"));
            Check(claudeEntry.GetProperty("type").GetString() == "stdio" && claudeEntry.GetProperty("command").GetString() == executable &&
                claudeEntry.GetProperty("args")[0].GetString() == "mcp", "Claude command and args round trip.");
            Check(copied[1].StartsWith("[mcp_servers.xmum-moodle]\n", StringComparison.Ordinal) &&
                ReadQuotedCommand(copied[1], "command = ") == executable && copied[1].Contains("args = [\"mcp\"]", StringComparison.Ordinal), "Codex TOML command and args round trip.");
            Check(copied[2].StartsWith("- id: mcp-manager\n  config:\n    servers:\n      xmum-moodle:\n", StringComparison.Ordinal) &&
                ReadQuotedCommand(copied[2], "command: ") == executable && copied[2].Contains("args: [mcp]", StringComparison.Ordinal) &&
                !copied[2].Contains("dsh-mcp-client", StringComparison.Ordinal), "DSH uses the existing manager with a path-safe MCP command.");
            using var oc1 = JsonDocument.Parse(copied[3]);
            using var oc2 = JsonDocument.Parse(copied[4]);
            var v1 = SingleServer(oc1.RootElement.GetProperty("mcp"));
            var v2 = SingleServer(oc2.RootElement.GetProperty("mcp").GetProperty("servers"));
            foreach (var entry in new[] { v1, v2 })
                Check(entry.GetProperty("type").GetString() == "local" && entry.GetProperty("command")[0].GetString() == executable &&
                    entry.GetProperty("command")[1].GetString() == "mcp", "OpenCode command array round trip.");
            Check(v1.GetProperty("enabled").GetBoolean() && v1.GetProperty("timeout").GetInt32() == 120000 &&
                !v2.GetProperty("codemode").GetBoolean() && v2.GetProperty("protocol").GetString() == "legacy" &&
                v2.GetProperty("timeout").GetProperty("execution").GetInt32() == 120000, "OpenCode v1 and v2 have different option structures.");

            await ui.Click("#agentCopyForAi");
            await WaitUntil(() => copied.Count == 6, "copy Chinese guide prompt");
            Check(copied[5].Contains(guide, StringComparison.Ordinal) && copied[5].Contains("只确认能发现 xmum-moodle 工具", StringComparison.Ordinal) &&
                copied[5].Contains("不要查询 Moodle", StringComparison.Ordinal), "Chinese guide prompt only asks for tool discovery.");
            await ui.SetInterfaceLanguageAsync(UiStrings.English);
            Check(await ui.Eval<bool>("$('agentSetupHeading').textContent === 'Agent setup' && $('agentCopyForAi').textContent === 'Copy for AI' && " + Policy("never overwrites originals")), "English Agent setup and policy.");
            await ui.Click("#agentCopyForAi");
            await WaitUntil(() => copied.Count == 7, "copy English guide prompt");
            Check(copied[6].Contains(guide, StringComparison.Ordinal) && copied[6].Contains("preserve all other entries", StringComparison.Ordinal) &&
                copied[6].Contains("Do not query Moodle", StringComparison.Ordinal), "English guide prompt preserves scope.");
        });
        await RunZipWindowAsync(Open("missing", new(desktopB, Path.Combine(root, "缺少 Agent"))), async ui =>
        {
            await OpenAgentSettingsAsync(ui);
            await ui.WaitJs("!$('agentUnavailable').hidden && $('agentHarness').disabled && $('agentCopyConfig').disabled && $('agentCopyForAi').disabled", "missing Agent disables setup controls");
            await ui.Eval<bool>("(send('agentCopyForAi'), true)");
            await ui.WaitJs("!$('toast').hidden && $('toast').textContent === $('agentUnavailable').textContent", "host rejects a missing Agent even if called directly");
        });
        Check(copied.Count == 7 && File.ReadAllText(guide) == "Fixture guide" && fixture.Logins.IsEmpty && fixture.Transfers.IsEmpty &&
            !File.Exists(Path.Combine(root, "accounts.dpapi")), "Agent settings only copy text; they do not sign in, download or modify the guide.");

        Console.WriteLine("PASS Agent setup WebView2: all five templates use the fixed entry shared by two desktop locations; unrelated presence, portable fallback and missing Agent guards checked.");
    }

    internal async Task VerifyRegisteredAgentPresenceAsync(string expectedExecutable, string client)
    {
        var fixture = new MoodleFixture();
        var copied = new List<string>();
        var scenario = new WorkspaceScenarios(_root, null, fixture, new(AccountPath("registered-accounts.dpapi")),
            "registered-agent-profile", WorkspaceCatalogTiming.Default with { Background = false },
            agentClipboard: copied.Add, useRegisteredAgent: true);
        await RunZipWindowAsync(scenario, async ui =>
        {
            await OpenAgentSettingsAsync(ui);
            await ui.WaitJs("$('agentConnectionStatus').hasAttribute('data-connected') && " +
                "$('agentConnectionNames').textContent.split(/、|, /).includes(" + Js(client) + ")", "live registered client in the production Agent setup path");
            await ui.Change("#agentHarness", "deepseek-harness");
            await ui.Click("#agentCopyConfig");
            await WaitUntil(() => copied.Count == 1, "copy the registered client command");
            Check(ReadQuotedCommand(copied[0], "command: ") == expectedExecutable &&
                copied[0].Contains("args: [mcp]", StringComparison.Ordinal), "Live window copies the installed Agent path and only the mcp argument.");
        });
        Check(fixture.Logins.IsEmpty && fixture.Transfers.IsEmpty, "Live Agent presence check does not sign in or download.");
        Console.WriteLine($"PASS registered Agent: desktop={AppContext.BaseDirectory}; connected=true; client={client}; command={expectedExecutable}; args=[mcp]");
    }

    private static async Task OpenAgentSettingsAsync(WorkspaceScenarios ui)
    {
        await ui.WaitJs("document.documentElement.hasAttribute('data-language-ready') && state.session.status === 'signin'", "isolated startup finishes before opening settings");
        await ui.Click("#navSettings");
        await ui.WaitJs("state.view === 'settings' && !$('settingsView').hidden", "settings are visible");
    }

    private static JsonElement SingleServer(JsonElement servers)
    {
        var server = servers.EnumerateObject().Single();
        Check(server.Name == "xmum-moodle", "Only the intended server is in the template.");
        return server.Value;
    }

    private static string? ReadQuotedCommand(string text, string prefix)
    {
        var line = text.Split('\n').Select(line => line.Trim()).Single(line => line.StartsWith(prefix, StringComparison.Ordinal));
        return JsonSerializer.Deserialize<string>(line[prefix.Length..]);
    }
}
