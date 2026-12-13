using System.Diagnostics;
using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.Agent.Tests;

internal static partial class Program
{
    private static async Task VerifySetupScenariosAsync(McpProcess protocol, FixtureMoodle fixture, CancellationToken token)
    {
        await AssertToolErrorAsync(protocol, "verify_setup", new { code = "../wrong" }, "invalid_verification_code", token).ConfigureAwait(false);
        using (var challenge = new AgentSetupVerification())
        {
            Task<bool> waiting = challenge.WaitAsync(TimeSpan.FromSeconds(10), token);
            await AssertToolErrorAsync(protocol, "verify_setup", new { code = new string('0', 32) }, "verification_not_active", token).ConfigureAwait(false);
            True(!waiting.IsCompleted, "a wrong code cannot settle the pending verification");
            var receipt = await CallToolAsync(protocol, "verify_setup", new { code = challenge.Code }, token).ConfigureAwait(false);
            True(receipt.GetProperty("verified").GetBoolean() && await waiting.ConfigureAwait(false), "actual MCP call reaches and acknowledges the waiting desktop");
            True(!receipt.GetRawText().Contains(challenge.Code, StringComparison.Ordinal), "verification response never echoes the code");
            await AssertToolErrorAsync(protocol, "verify_setup", new { code = challenge.Code }, "verification_not_active", token).ConfigureAwait(false);
        }
        using (var challenge = new AgentSetupVerification())
        {
            True(!await challenge.WaitAsync(TimeSpan.FromMilliseconds(90), token).ConfigureAwait(false), "verification times out without a client");
            await AssertToolErrorAsync(protocol, "verify_setup", new { code = challenge.Code }, "verification_not_active", token).ConfigureAwait(false);
        }
        using (var challenge = new AgentSetupVerification())
        using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            Task<bool> waiting = challenge.WaitAsync(TimeSpan.FromSeconds(10), cancelled.Token);
            cancelled.Cancel();
            True(!await waiting.ConfigureAwait(false), "cancelling the desktop wait invalidates the code");
            await AssertToolErrorAsync(protocol, "verify_setup", new { code = challenge.Code }, "verification_not_active", token).ConfigureAwait(false);
        }
        Equal(0, FixtureMoodle.ReadRequests(fixture.RequestsPath).Count, "setup verification never contacts Moodle");
        Pass("actual stdio Agent confirms a one-use challenge; invalid, wrong, repeated, expired and cancelled codes fail without Moodle traffic");
    }

    private static async Task AssertToolErrorAsync(McpProcess protocol, string name, object input, string expected, CancellationToken token)
        => Equal(expected, (await CallToolErrorAsync(protocol, name, input, token).ConfigureAwait(false)).GetProperty("error").GetString(),
            $"{name} must report {expected}");

    private static async Task VerifyPackagedSetupAsync(string executable)
    {
        if (!Path.IsPathFullyQualified(executable) || Path.GetFileName(executable) != "MoodleCourseDownloader.Agent.exe")
            throw new ArgumentException("Pass the absolute path to the packaged Agent executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("mcp");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Agent process was not launched.");
        var token = deadline.Token;
        var errors = process.StandardError.ReadToEndAsync(token);
        try
        {
            var connections = new AgentConnections(Path.GetDirectoryName(executable)!);
            const string clientName = "packaged-setup-test";
            True(!(await connections.ReadAsync(token).ConfigureAwait(false)).Contains(clientName), "starting the Agent is not a connection");
            var protocol = new McpProcess(process);
            using var initial = await protocol.RequestAsync("initialize", new
            {
                protocolVersion = ProtocolVersion, capabilities = new { }, clientInfo = new { name = clientName, version = "1" }
            }, token).ConfigureAwait(false);
            Equal(Agent.AgentHost.Version, initial.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString(),
                "packaged and built Agent versions match");
            True(!(await connections.ReadAsync(token).ConfigureAwait(false)).Contains(clientName), "an incomplete handshake is not a connection");
            await protocol.NotifyAsync("notifications/initialized", new { }, token).ConfigureAwait(false);
            var announced = false;
            for (int i = 0; i < 20 && !announced; i++)
            {
                announced = (await connections.ReadAsync(token).ConfigureAwait(false)).Contains(clientName);
                if (!announced) await Task.Delay(50, token).ConfigureAwait(false);
            }
            True(announced, "a completed MCP handshake publishes a live custom client name without a tool call");
            using var listed = await protocol.RequestAsync("tools/list", new { }, token).ConfigureAwait(false);
            Equal(7, listed.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength(), "the published Agent discovers seven tools");
            // Do not invoke any tool that reads the Windows user's Moodle accounts, cache or materials.
            using var challenge = new AgentSetupVerification();
            var waiting = challenge.WaitAsync(TimeSpan.FromSeconds(10), token);
            var receipt = await CallToolAsync(protocol, "verify_setup", new { code = challenge.Code }, token).ConfigureAwait(false);
            True(receipt.GetProperty("verified").GetBoolean() && await waiting.ConfigureAwait(false), "packaged MCP process acknowledged the challenge");
            await AssertToolErrorAsync(protocol, "verify_setup", new { code = challenge.Code }, "verification_not_active", token).ConfigureAwait(false);
            await protocol.CloseInputAsync().ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            True(!(await connections.ReadAsync(token).ConfigureAwait(false)).Contains(clientName), "EOF removes the live connection");
            Equal(0, process.ExitCode, "packaged Agent exits after stdin is closed");
            Equal("", await errors.ConfigureAwait(false), "verification emits no diagnostics from the packaged Agent");
            Pass("published Agent EXE: handshake and EOF reflected in live status, seven tools, legacy receipt still single-use, clean shutdown; no Moodle tools invoked");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }
}
