namespace S3Pane.Core.Abstractions;

public sealed record CliTerminalLaunchResult(
    bool Succeeded,
    string? CliDirectory,
    string? Message);

public interface ICliTerminalLauncher
{
    /// <summary>
    /// Opens an interactive OS terminal window with the directory containing <c>s3pane-cli</c>
    /// prepended to the session PATH (without modifying global OS environment variables),
    /// so portable and dev users can immediately run <c>s3pane-cli ...</c>.
    /// </summary>
    CliTerminalLaunchResult LaunchCliTerminal(string? activeTabS3Uri = null, string? workingDirectory = null);
}
