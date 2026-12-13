using System.Runtime.InteropServices;
using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private readonly AgentSetup _agentSetup;
    private readonly AgentConnections _agentConnections;
    private readonly Action<string> _agentClipboard;
    private readonly System.Windows.Forms.Timer _agentConnectionTimer = new() { Interval = 1000 };
    private readonly CancellationTokenSource _agentConnectionStop = new();
    private string[] _agentClients = [];
    private bool _readingAgentConnections;

    private void StartAgentConnectionMonitor()
    {
        _agentConnectionTimer.Tick += async (_, _) => await RefreshAgentConnectionsAsync();
        _agentConnectionTimer.Start();
        _ = RefreshAgentConnectionsAsync();
    }

    private async Task RefreshAgentConnectionsAsync()
    {
        if (_closing || _readingAgentConnections) return;
        _readingAgentConnections = true;
        try
        {
            var names = await _agentConnections.ReadAsync(_agentConnectionStop.Token);
            if (_closing || _agentClients.SequenceEqual(names)) return;
            _agentClients = names;
            Send("agentConnections", new { names });
        }
        finally { _readingAgentConnections = false; }
    }

    private void StopAgentConnectionMonitor()
    {
        _agentConnectionTimer.Dispose();
        _agentConnectionStop.Cancel();
        _agentConnectionStop.Dispose();
    }

    private Task CopyAgentSetupAsync(string action, JsonElement data)
    {
        bool homeSetup = Boolean(data, "firstRun") && CanUseFirstRun(FirstRunStep.Agent);
        string? text = !_agentSetup.Available ? null : action == "agentCopyForAi" ?
            T(homeSetup ? "firstRun.setupPrompt" : "agent.prompt", _agentSetup.Guide) : _agentSetup.Configuration(TextValue(data, "harness"));
        if (text is null)
        {
            Send("toast", new { message = L("agent.unavailable") });
            return Task.CompletedTask;
        }
        try
        {
            _agentClipboard(text);
            Send("toast", new { message = L(action == "agentCopyForAi" ? "agent.promptCopied" : "agent.configCopied") });
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException or ArgumentException)
        {
            Send("toast", new { message = L("agent.copyFailed") });
        }
        return Task.CompletedTask;
    }
}
