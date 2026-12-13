using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MoodleCourseDownloader.Core;

/// <summary>Ephemeral, same-user status for live MCP stdio sessions. Never grants tool access.</summary>
public sealed class AgentConnections(string agentDirectory)
{
    private const int LabelByteLimit = 120;
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromMilliseconds(700);
    // Use a distinct endpoint namespace from the legacy one-use verification pipe.
    private readonly Lazy<string> _prefix = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(agentDirectory)).ToUpperInvariant();
        string installId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directory)).AsSpan(0, 16));
        return $"xmum-moodle-agent-presence-v1-{identity.User?.Value ?? throw new UnauthorizedAccessException()}-{installId}-";
    });

    public async Task PublishAsync(string? clientName, CancellationToken cancellationToken)
    {
        // DSH's Settings probe lists tools then immediately closes; it is not a registered client.
        if (string.Equals(clientName, "dsh-mcp-probe", StringComparison.OrdinalIgnoreCase)) return;
        byte[] label = Encoding.UTF8.GetBytes(DisplayName(clientName));
        byte[] frame = [(byte)label.Length, ..label];
        byte[] ack = new byte[1];
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var security = new PipeSecurity();
            security.SetOwner(identity.Owner ?? throw new UnauthorizedAccessException());
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(identity.User ?? throw new UnauthorizedAccessException(),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            using var pipe = NamedPipeServerStreamAcl.Create(_prefix.Value + Guid.NewGuid().ToString("N"),
                PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                16, LabelByteLimit + 1, security);

            while (!cancellationToken.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var peer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                peer.CancelAfter(PeerTimeout);
                try
                {
                    await pipe.WriteAsync(frame, peer.Token).ConfigureAwait(false);
                    // Don't discard the frame on Disconnect before the reader has read it.
                    await pipe.ReadExactlyAsync(ack, peer.Token).ConfigureAwait(false);
                }
                catch (IOException) { }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                finally { pipe.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Local reporting is optional and must not interrupt or log anything on the MCP transport.
        }
    }

    public async Task<string[]> ReadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string prefix = _prefix.Value;
            var endpoints = Directory.EnumerateFiles(@"\\.\pipe\", prefix + "*")
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _))
                .Take(32)
                .Select(name => ReadPeerAsync(name, cancellationToken));
            var names = await Task.WhenAll(endpoints).ConfigureAwait(false);
            return names.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
    }

    private static async Task<string?> ReadPeerAsync(string endpoint, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PeerTimeout);
        try
        {
            using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            byte[] size = new byte[1];
            await pipe.ReadExactlyAsync(size, deadline.Token).ConfigureAwait(false);
            if (size[0] is 0 or > LabelByteLimit) return null;
            byte[] frame = new byte[size[0]];
            await pipe.ReadExactlyAsync(frame, deadline.Token).ConfigureAwait(false);
            await pipe.WriteAsync(new byte[] { 1 }, deadline.Token).ConfigureAwait(false);
            return DisplayName(Encoding.UTF8.GetString(frame));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        { return null; }
    }

    private static string DisplayName(string? value)
    {
        value ??= "";
        // ClientInfo is self-reported display data, not a trust decision or executable instruction.
        string name = new string(value[..Math.Min(128, value.Length)]
            .Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').Take(40).ToArray()).Trim();
        return name.ToLowerInvariant() switch
        {
            "dsh-mcp-client" or "deepseek-harness" or "deepseek harness" => "DeepSeek Harness",
            "claude-code" => "Claude Code",
            "codex" or "codex-cli" or "codex-mcp-client" => "Codex",
            "opencode" => "OpenCode",
            "hermes" or "hermes-agent" => "Hermes Agent",
            "kimi-cli" or "kimi-code" => "Kimi Code",
            "" => "Agent",
            _ => name
        };
    }
}
