using Microsoft.Win32;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace MoodleCourseDownloader;

internal sealed class AgentSetup
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\XMUM-MoodleCourseDownloader";
    private const string ExecutableName = "MoodleCourseDownloader.Agent.exe";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal AgentSetup(string desktopDirectory, string? registeredInstallLocation = null)
    {
        Directory = TryRegisteredAgentDirectory(registeredInstallLocation) ?? Path.GetFullPath(Path.Combine(desktopDirectory, "Agent"));
    }

    internal static AgentSetup ForCurrentUser(string desktopDirectory) => new(desktopDirectory, ReadInstallLocation());

    internal string Directory { get; }
    internal string Executable => Path.Combine(Directory, ExecutableName);
    internal string Guide => Path.Combine(Directory, "AGENT-SETUP.md");
    internal bool Available => File.Exists(Executable) && File.Exists(Guide);

    private static string? ReadInstallLocation()
    {
        try
        {
            // Match the per-user NSIS registration, including its 32-bit registry view.
            using var currentUser = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry32);
            using var key = currentUser.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static string? TryRegisteredAgentDirectory(string? installLocation)
    {
        try
        {
            if (installLocation is null || !Path.IsPathFullyQualified(installLocation) || Path.GetPathRoot(installLocation) is not { Length: 3 } root)
                return null; // No UNC, device, drive-relative, or workspace-relative paths.
            string normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installLocation));
            if (normalized.Length <= root.Length || new DriveInfo(root).DriveType == DriveType.Network) return null;
            string candidate = Path.Combine(normalized, "Agent");
            // The guide can be missing without changing the presence identity of a registered Agent.
            return File.Exists(Path.Combine(candidate, ExecutableName)) ? candidate : null;
        }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal string? Configuration(string? harness)
    {
        string command = JsonSerializer.Serialize(Executable, Json); // A JSON basic string is valid here in TOML and YAML too.
        return harness switch
        {
            "claude-code" => JsonSerializer.Serialize(new { mcpServers = new Dictionary<string, object>
                { ["xmum-moodle"] = new { type = "stdio", command = Executable, args = new[] { "mcp" } } } }, Json),
            "codex" => $"[mcp_servers.xmum-moodle]\ncommand = {command}\nargs = [\"mcp\"]\ntool_timeout_sec = 120\n",
            "deepseek-harness" => "- id: mcp-manager\n  config:\n    servers:\n      xmum-moodle:\n" +
                $"        transport: stdio\n        command: {command}\n        args: [mcp]\n        toolCallTimeoutMs: 120000\n",
            "opencode-v1" => JsonSerializer.Serialize(new { mcp = new Dictionary<string, object>
                { ["xmum-moodle"] = new { type = "local", command = new[] { Executable, "mcp" }, enabled = true, timeout = 120000 } } }, Json),
            "opencode-v2" => JsonSerializer.Serialize(new { mcp = new { servers = new Dictionary<string, object>
                { ["xmum-moodle"] = new { type = "local", command = new[] { Executable, "mcp" }, codemode = false,
                    protocol = "legacy", timeout = new { execution = 120000 } } } } }, Json),
            _ => null
        };
    }
}
