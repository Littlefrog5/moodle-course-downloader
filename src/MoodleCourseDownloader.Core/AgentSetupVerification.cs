using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MoodleCourseDownloader.Core;

public enum AgentSetupReceipt { Verified, InvalidCode, NotActive }

/// <summary>One local, same-user receipt. No Moodle account, network endpoint or persistent state.</summary>
public sealed class AgentSetupVerification : IDisposable
{
    private const int CodeLength = 32;
    private const byte Acknowledged = 1;
    private static readonly TimeSpan PeerTimeout = TimeSpan.FromSeconds(2);
    private const PipeOptions Access = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
    private readonly NamedPipeServerStream _pipe;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _stopping;
    private int _started;
    private int _disposed;

    public AgentSetupVerification()
    {
        Code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(CodeLength / 2));
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.SetOwner(identity.Owner ?? throw new UnauthorizedAccessException());
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(identity.User ?? throw new UnauthorizedAccessException(),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        _pipe = NamedPipeServerStreamAcl.Create(PipeName(Encoding.ASCII.GetBytes(Code)), PipeDirection.InOut,
            1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 64, 16, security);
        _stopping = _stop.Token;
    }

    public string Code { get; }

    public async Task<bool> WaitAsync(TimeSpan lifetime, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException();
        using var expiry = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping);
        expiry.CancelAfter(lifetime);
        byte[] expected = Encoding.ASCII.GetBytes(Code);
        byte[] supplied = new byte[CodeLength];
        try
        {
            while (!expiry.IsCancellationRequested)
            {
                await _pipe.WaitForConnectionAsync(expiry.Token).ConfigureAwait(false);
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(expiry.Token);
                readTimeout.CancelAfter(PeerTimeout);
                try
                {
                    await _pipe.ReadExactlyAsync(supplied, readTimeout.Token).ConfigureAwait(false);
                    if (CryptographicOperations.FixedTimeEquals(expected, supplied))
                    {
                        expiry.Token.ThrowIfCancellationRequested();
                        await _pipe.WriteAsync(new byte[] { Acknowledged }, expiry.Token).ConfigureAwait(false);
                        return true;
                    }
                }
                catch (IOException) when (!expiry.IsCancellationRequested) { }
                catch (OperationCanceledException) when (!expiry.IsCancellationRequested) { }
                _pipe.Disconnect();
            }
            return false;
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is IOException or ObjectDisposedException or UnauthorizedAccessException) { return false; }
        finally { Dispose(); }
    }

    public static async Task<AgentSetupReceipt> SubmitAsync(string? code, CancellationToken cancellationToken = default)
    {
        if (code is not { Length: CodeLength } || code.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            return AgentSetupReceipt.InvalidCode;
        byte[] supplied = Encoding.ASCII.GetBytes(code);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(PeerTimeout);
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName(supplied), PipeDirection.InOut, Access,
                TokenImpersonationLevel.Identification);
            await client.ConnectAsync(350, deadline.Token).ConfigureAwait(false);
            await client.WriteAsync(supplied, deadline.Token).ConfigureAwait(false);
            byte[] reply = new byte[1];
            await client.ReadExactlyAsync(reply, deadline.Token).ConfigureAwait(false);
            return reply[0] == Acknowledged ? AgentSetupReceipt.Verified : AgentSetupReceipt.NotActive;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return AgentSetupReceipt.NotActive; }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return AgentSetupReceipt.NotActive;
        }
    }

    private static string PipeName(byte[] code) => "xmum-moodle-verify-" + Convert.ToHexStringLower(SHA256.HashData(code));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel();
        _pipe.Dispose();
        _stop.Dispose();
    }
}
