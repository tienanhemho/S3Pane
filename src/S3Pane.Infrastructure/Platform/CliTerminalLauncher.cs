using System.Diagnostics;
using System.Text;
using S3Pane.Core.Abstractions;
using S3Pane.Infrastructure.Security;

namespace S3Pane.Infrastructure.Platform;

public sealed class CliTerminalLauncher : ICliTerminalLauncher
{
    private readonly string? _appBaseDirectory;
    private readonly string? _appDataDirectory;

    public CliTerminalLauncher(string? appBaseDirectory = null, string? appDataDirectory = null)
    {
        _appBaseDirectory = appBaseDirectory;
        _appDataDirectory = appDataDirectory;
    }

    public CliTerminalLaunchResult LaunchCliTerminal(string? activeTabS3Uri = null, string? workingDirectory = null)
    {
        var baseDir = string.IsNullOrWhiteSpace(_appBaseDirectory)
            ? AppContext.BaseDirectory
            : _appBaseDirectory;

        var cliDir = ResolveCliDirectory(baseDir, OperatingSystem.IsWindows());
        if (string.IsNullOrEmpty(cliDir))
        {
            var expectedBinary = OperatingSystem.IsWindows() ? "s3pane-cli.exe" : "s3pane-cli";
            return new CliTerminalLaunchResult(
                false,
                null,
                $"Could not locate '{expectedBinary}' next to S3Pane or in the build output.\n\nIf you are running from source, build the CLI project first:\n  dotnet build src/S3Pane.Cli");
        }

        var workDir = ResolveWorkingDirectory(workingDirectory, baseDir);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return LaunchWindowsTerminal(cliDir, workDir, activeTabS3Uri);
            }

            if (OperatingSystem.IsMacOS())
            {
                return LaunchMacOsTerminal(cliDir, workDir, activeTabS3Uri);
            }

            if (OperatingSystem.IsLinux())
            {
                return LaunchLinuxTerminal(cliDir, workDir, activeTabS3Uri);
            }

            return new CliTerminalLaunchResult(false, cliDir, "Opening an interactive CLI terminal is not supported on this OS.");
        }
        catch (Exception ex)
        {
            return new CliTerminalLaunchResult(false, cliDir, $"Failed to open CLI terminal: {ex.Message}");
        }
    }

    public static string? ResolveCliDirectory(string appBaseDirectory, bool isWindows)
    {
        var cliFileName = isWindows ? "s3pane-cli.exe" : "s3pane-cli";

        // 1. Portable / installed layout: s3pane-cli sits directly alongside S3Pane
        if (!string.IsNullOrWhiteSpace(appBaseDirectory))
        {
            var directCandidate = Path.Combine(appBaseDirectory, cliFileName);
            if (File.Exists(directCandidate))
            {
                return TrimTrailingSeparator(Path.GetFullPath(appBaseDirectory));
            }

            // 2. Developer `dotnet run --project src/S3Pane.App` layout: locate sibling src/S3Pane.Cli/bin/<Config>/<Tfm>
            var preferRelease = appBaseDirectory.Contains(
                $"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}",
                StringComparison.OrdinalIgnoreCase) ||
                appBaseDirectory.Contains("/Release/", StringComparison.OrdinalIgnoreCase);

            var configs = preferRelease ? new[] { "Release", "Debug" } : new[] { "Debug", "Release" };
            var dir = new DirectoryInfo(appBaseDirectory);
            for (var depth = 0; depth < 7 && dir is not null; depth++, dir = dir.Parent)
            {
                var cliProjectDir = Path.Combine(dir.FullName, "S3Pane.Cli");
                if (!Directory.Exists(cliProjectDir))
                {
                    cliProjectDir = Path.Combine(dir.FullName, "src", "S3Pane.Cli");
                }

                if (!Directory.Exists(cliProjectDir))
                {
                    continue;
                }

                foreach (var config in configs)
                {
                    var configBin = Path.Combine(cliProjectDir, "bin", config);
                    if (!Directory.Exists(configBin))
                    {
                        continue;
                    }

                    // Prefer net10.0 first, then any other TFM folder containing the binary
                    var net10Dir = Path.Combine(configBin, "net10.0");
                    if (File.Exists(Path.Combine(net10Dir, cliFileName)))
                    {
                        return TrimTrailingSeparator(Path.GetFullPath(net10Dir));
                    }

                    foreach (var tfmDir in Directory.EnumerateDirectories(configBin))
                    {
                        if (File.Exists(Path.Combine(tfmDir, cliFileName)))
                        {
                            return TrimTrailingSeparator(Path.GetFullPath(tfmDir));
                        }
                    }
                }
            }
        }

        // 3. Fallback: already installed on global OS PATH
        var onPath = FindExecutableOnPath(cliFileName, isWindows);
        if (!string.IsNullOrEmpty(onPath))
        {
            var parent = Path.GetDirectoryName(onPath);
            if (!string.IsNullOrEmpty(parent))
            {
                return TrimTrailingSeparator(parent);
            }
        }

        return null;
    }

    public static string BuildPowerShellBootstrapScript(string cliDirectory, string? activeTabS3Uri = null)
    {
        var escapedDir = EscapePowerShellSingleQuoted(TrimTrailingSeparator(cliDirectory));
        var sb = new StringBuilder();
        sb.AppendLine($"$cliDir = '{escapedDir}'");
        sb.AppendLine("$parts = @($env:Path -split ';' | Where-Object { $_ })");
        sb.AppendLine("if (-not ($parts | Where-Object { $_.TrimEnd('\\') -ieq $cliDir.TrimEnd('\\') })) { $env:Path = \"$cliDir;$env:Path\" }");
        sb.AppendLine("Write-Host ''");
        sb.AppendLine("Write-Host '  S3Pane CLI Terminal — portable PATH active for this session' -ForegroundColor Cyan");
        sb.AppendLine("Write-Host '  Try: s3pane-cli --help   |   s3pane-cli accounts list' -ForegroundColor Gray");

        var sanitizedUri = SanitizeHintText(activeTabS3Uri);
        if (!string.IsNullOrEmpty(sanitizedUri))
        {
            var escapedUri = EscapePowerShellSingleQuoted(sanitizedUri);
            sb.AppendLine($"Write-Host '  Active tab: s3pane-cli ls {escapedUri}' -ForegroundColor DarkCyan");
        }

        sb.AppendLine("Write-Host ''");
        return sb.ToString();
    }

    public static string EncodePowerShellCommand(string script) =>
        Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    public static string BuildUnixBootstrapScript(string cliDirectory, string workingDirectory, bool isMacOs, string? activeTabS3Uri = null)
    {
        var escapedDir = EscapePosixSingleQuoted(TrimTrailingSeparator(cliDirectory));
        var escapedWorkDir = EscapePosixSingleQuoted(workingDirectory);
        var defaultShell = isMacOs ? "/bin/zsh" : "/bin/bash";

        var sb = new StringBuilder();
        sb.Append("#!/usr/bin/env bash\n");
        sb.Append($"cd '{escapedWorkDir}' || true\n");
        sb.Append($"export PATH='{escapedDir}':\"$PATH\"\n");
        sb.Append("printf '\\n  S3Pane CLI Terminal — portable PATH active for this session\\n'\n");
        sb.Append("printf '  Try: s3pane-cli --help   |   s3pane-cli accounts list\\n'\n");

        var sanitizedUri = SanitizeHintText(activeTabS3Uri);
        if (!string.IsNullOrEmpty(sanitizedUri))
        {
            var escapedUri = EscapePosixSingleQuoted(sanitizedUri);
            sb.Append($"printf '  Active tab: s3pane-cli ls %s\\n' '{escapedUri}'\n");
        }

        sb.Append("printf '\\n'\n");
        sb.Append($"exec \"${{SHELL:-{defaultShell}}}\" -i\n");
        return sb.ToString();
    }

    public static string EscapePowerShellSingleQuoted(string value) =>
        (value ?? string.Empty).Replace("'", "''", StringComparison.Ordinal);

    public static string EscapePosixSingleQuoted(string value) =>
        (value ?? string.Empty).Replace("'", "'\\''", StringComparison.Ordinal);

    private static CliTerminalLaunchResult LaunchWindowsTerminal(string cliDir, string workDir, string? activeTabS3Uri)
    {
        var bootstrapScript = BuildPowerShellBootstrapScript(cliDir, activeTabS3Uri);
        var encodedCommand = EncodePowerShellCommand(bootstrapScript);

        var shellExe = FindExecutableOnPath("pwsh.exe", isWindows: true) ?? "powershell.exe";
        var wtExe = FindWindowsTerminalExecutable();

        if (!string.IsNullOrEmpty(wtExe))
        {
            var wtPsi = new ProcessStartInfo
            {
                FileName = wtExe,
                WorkingDirectory = workDir,
                UseShellExecute = false
            };
            wtPsi.ArgumentList.Add("new-tab");
            wtPsi.ArgumentList.Add("-d");
            wtPsi.ArgumentList.Add(workDir);
            wtPsi.ArgumentList.Add("--title");
            wtPsi.ArgumentList.Add("S3Pane CLI");
            wtPsi.ArgumentList.Add("--");
            wtPsi.ArgumentList.Add(shellExe);
            wtPsi.ArgumentList.Add("-NoLogo");
            wtPsi.ArgumentList.Add("-NoExit");
            wtPsi.ArgumentList.Add("-EncodedCommand");
            wtPsi.ArgumentList.Add(encodedCommand);

            using var proc = Process.Start(wtPsi);
            if (proc is not null)
            {
                return new CliTerminalLaunchResult(true, cliDir, "Opened S3Pane CLI Terminal (Windows Terminal) — 's3pane-cli' is ready to use.");
            }
        }

        // Fallback to standalone PowerShell window; UseShellExecute=true ensures a dedicated console window
        // even when S3Pane.App is running via `dotnet run`. encodedCommand is strictly Base64 [A-Za-z0-9+/=].
        var psPsi = new ProcessStartInfo
        {
            FileName = shellExe,
            WorkingDirectory = workDir,
            Arguments = $"-NoLogo -NoExit -EncodedCommand {encodedCommand}",
            UseShellExecute = true
        };

        using var psProc = Process.Start(psPsi);
        return psProc is not null
            ? new CliTerminalLaunchResult(true, cliDir, "Opened S3Pane CLI Terminal (PowerShell) — 's3pane-cli' is ready to use.")
            : new CliTerminalLaunchResult(false, cliDir, "OS did not start PowerShell terminal process.");
    }

    private CliTerminalLaunchResult LaunchMacOsTerminal(string cliDir, string workDir, string? activeTabS3Uri)
    {
        EnsureUnixExecutable(Path.Combine(cliDir, "s3pane-cli"));
        var scriptPath = WriteUnixBootstrapScript("cli-shell.command", BuildUnixBootstrapScript(cliDir, workDir, isMacOs: true, activeTabS3Uri));

        var psi = new ProcessStartInfo
        {
            FileName = "open",
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-a");
        psi.ArgumentList.Add("Terminal");
        psi.ArgumentList.Add(scriptPath);

        using var proc = Process.Start(psi);
        return proc is not null
            ? new CliTerminalLaunchResult(true, cliDir, "Opened S3Pane CLI Terminal (Terminal.app) — 's3pane-cli' is ready to use.")
            : new CliTerminalLaunchResult(false, cliDir, "Could not launch Terminal.app.");
    }

    private CliTerminalLaunchResult LaunchLinuxTerminal(string cliDir, string workDir, string? activeTabS3Uri)
    {
        EnsureUnixExecutable(Path.Combine(cliDir, "s3pane-cli"));
        var scriptPath = WriteUnixBootstrapScript("cli-shell.sh", BuildUnixBootstrapScript(cliDir, workDir, isMacOs: false, activeTabS3Uri));

        var terminalSpecs = new (string Binary, string[] Args)[]
        {
            ("x-terminal-emulator", ["-e", scriptPath]),
            ("gnome-terminal", ["--", scriptPath]),
            ("konsole", ["-e", scriptPath]),
            ("xfce4-terminal", ["-x", scriptPath]),
            ("kitty", [scriptPath]),
            ("alacritty", ["-e", scriptPath]),
            ("wezterm", ["start", "--", scriptPath]),
            ("xterm", ["-e", scriptPath])
        };

        foreach (var (binary, args) in terminalSpecs)
        {
            var resolved = FindExecutableOnPath(binary, isWindows: false);
            if (string.IsNullOrEmpty(resolved))
            {
                continue;
            }

            var psi = new ProcessStartInfo
            {
                FileName = resolved,
                WorkingDirectory = workDir,
                UseShellExecute = false
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                return new CliTerminalLaunchResult(true, cliDir, $"Opened S3Pane CLI Terminal ({binary}) — 's3pane-cli' is ready to use.");
            }
        }

        return new CliTerminalLaunchResult(
            false,
            cliDir,
            $"No supported Linux terminal emulator found on PATH. Run manually:\n  export PATH=\"{cliDir}:$PATH\" && s3pane-cli --help");
    }

    private string WriteUnixBootstrapScript(string fileName, string content)
    {
        var baseDir = string.IsNullOrWhiteSpace(_appDataDirectory)
            ? AppDataPathProvider.GetAppDataDirectory()
            : _appDataDirectory;
        Directory.CreateDirectory(baseDir);

        var scriptPath = Path.Combine(baseDir, fileName);
        File.WriteAllText(scriptPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        EnsureUnixExecutable(scriptPath);
        return scriptPath;
    }

    private static void EnsureUnixExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            // Best-effort permission hardening on Unix
        }
    }

    private static string ResolveWorkingDirectory(string? requested, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(requested) && Directory.Exists(requested))
        {
            return requested;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
        {
            return home;
        }

        return Directory.Exists(fallback) ? fallback : Environment.CurrentDirectory;
    }

    private static string? FindWindowsTerminalExecutable()
    {
        var onPath = FindExecutableOnPath("wt.exe", isWindows: true);
        if (!string.IsNullOrEmpty(onPath))
        {
            return onPath;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var aliasPath = Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(aliasPath))
            {
                return aliasPath;
            }
        }

        return null;
    }

    private static string? FindExecutableOnPath(string fileName, bool isWindows)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            try
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                if (isWindows && !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var exeCandidate = candidate + ".exe";
                    if (File.Exists(exeCandidate))
                    {
                        return exeCandidate;
                    }
                }
            }
            catch
            {
                // Ignore malformed PATH segments
            }
        }

        return null;
    }

    private static string SanitizeHintText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var cleaned = new string(value.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return cleaned.Length > 240 ? cleaned[..240] : cleaned;
    }

    private static string TrimTrailingSeparator(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == 2 && trimmed[1] == ':')
        {
            return trimmed + Path.DirectorySeparatorChar;
        }

        return string.IsNullOrEmpty(trimmed) ? Path.DirectorySeparatorChar.ToString() : trimmed;
    }
}
