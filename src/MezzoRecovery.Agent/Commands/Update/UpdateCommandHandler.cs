using System.CommandLine;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using MezzoRecovery.Agent.Configuration;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.Commands.Update;

internal sealed partial class UpdateCommandHandler(ILoggerFactory loggerFactory)
{
    private const string DownloadBaseUrl = "https://mezzorecovery.com/agent";
    private const string ServiceName = "mra.service";
    private const string LegacyServiceName = "mezzorecovery-agent.service";
    private const string ServiceUnitPath = "/etc/systemd/system/mra.service";
    private const string InstallDir = "/opt/mezzorecovery-agent";
    private const string BinaryName = "mra";
    private const string SymlinkPath = "/usr/local/bin/mra";

    private static readonly string ServiceUnit = $"""
        [Unit]
        Description=MezzoRecovery Linux agent (mra)
        After=network-online.target
        Wants=network-online.target

        [Service]
        Type=simple
        ExecStart=/opt/mezzorecovery-agent/mra run --config /etc/mezzorecovery-agent/agent.json --credential /var/lib/mezzorecovery-agent/agent.credential
        Restart=on-failure
        RestartSec=5

        [Install]
        WantedBy=multi-user.target
        """;

    public static readonly Option<bool> NoRestartOption = new("--no-restart")
    {
        Description = "Download and replace the binary but do not restart the systemd service.",
    };

    public static void AddOptions(Command command) => command.Options.Add(NoRestartOption);

    public async Task<int> RunAsync(ParseResult parseResult, CancellationToken ct)
    {
        var noRestart = parseResult.GetValue(NoRestartOption);
        var logger = loggerFactory.CreateLogger<UpdateCommandHandler>();

        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("Update is only supported on Linux.");
            return 1;
        }

        if (Environment.IsPrivilegedProcess != true)
        {
            Console.Error.WriteLine("Update must run as root (use sudo).");
            return 1;
        }

        var rid = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "linux-x64",
            _ => null,
        };

        if (rid is null)
        {
            Console.Error.WriteLine($"Unsupported architecture: {RuntimeInformation.OSArchitecture}.");
            return 1;
        }

        // A build without the release key cannot check a download, so it does not update (SEC-09).
        if (ReleaseSignature.EmbeddedPublicKeyPem() is not { } publicKeyPem)
        {
            Console.Error.WriteLine("This mra build has no release signing key, so it cannot verify an update. Reinstall with the install script.");
            return 5;
        }

        var binFileName = SelectBinaryFileName(rid, logger);
        var binUrl = $"{DownloadBaseUrl}/{binFileName}";
        var signatureUrl = $"{binUrl}.sig";
        var installPath = Path.Combine(InstallDir, BinaryName);

        // Temp file must be on the same filesystem as the target so File.Move
        // uses rename(2) rather than falling back to a byte-copy, which would
        // fail with ETXTBSY when the running binary is the update target.
        var tmp = Path.Combine(InstallDir, $".{BinaryName}.new");
        try
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("mra-update/1.0");

            logger.LogInformation("Downloading {Url}...", binUrl);
            using (var binStream = await http.GetStreamAsync(binUrl, ct))
            using (var fileStream = File.Create(tmp))
                await binStream.CopyToAsync(fileStream, ct);

            logger.LogInformation("Downloading signature...");
            var signature = await http.GetByteArrayAsync(signatureUrl, ct);

            bool verified;
            await using (var downloaded = File.OpenRead(tmp))
                verified = ReleaseSignature.Verify(publicKeyPem, downloaded, signature);
            if (!verified)
            {
                Console.Error.WriteLine($"Signature check failed for {binFileName}. The download was not installed.");
                return 4;
            }

            logger.LogInformation("Signature verified.");

            // Resolve which service name is active, trying current then legacy.
            var activeService = ResolveActiveService(logger);

            if (!noRestart && activeService is not null)
            {
                logger.LogInformation("Stopping {Service}...", activeService);
                RunSystemctl("stop", activeService, Systemctl.ServiceJobTimeout, logger);
            }

            // Set permissions on the temp file before the atomic rename,
            // so the live binary is never opened for writing.
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                                     | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                                     | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            // rename(2) - atomic on same filesystem, safe while mra is running.
            File.Move(tmp, installPath, overwrite: true);

            if (File.Exists(SymlinkPath) || File.Exists(SymlinkPath + ".tmp"))
            {
                var tmpLink = SymlinkPath + ".new";
                File.CreateSymbolicLink(tmpLink, installPath);
                File.Move(tmpLink, SymlinkPath, overwrite: true);
            }

            var installedVersion = TryGetInstalledVersion(installPath);

            // If no service unit exists at all, write mra.service now.
            // This repairs installations where the service was never created,
            // or migrates from a legacy service name.
            if (activeService is null)
            {
                logger.LogInformation("No existing service unit found. Writing {Path}.", ServiceUnitPath);
                await File.WriteAllTextAsync(ServiceUnitPath, ServiceUnit, ct);
                RunSystemctl("daemon-reload", string.Empty, Systemctl.QueryTimeout, logger);
                RunSystemctl("enable", ServiceName, Systemctl.QueryTimeout, logger);
                activeService = ServiceName;
            }

            if (!noRestart)
            {
                RunSystemctl("start", activeService, Systemctl.ServiceJobTimeout, logger);
                if (Systemctl.IsActive(activeService) == 0)
                {
                    logger.LogInformation("mra updated to {Version}, service {Service} started.",
                        installedVersion ?? "unknown version", activeService);
                }
                else
                {
                    logger.LogWarning("mra updated to {Version}, but service {Service} is not active. Check: systemctl status {Service}",
                        installedVersion ?? "unknown version", activeService, activeService);
                }
            }
            else
            {
                logger.LogInformation("mra updated to {Version}. Service not restarted (--no-restart).",
                    installedVersion ?? "unknown version");
            }

            return 0;
        }
        catch (HttpRequestException ex)
        {
            Console.Error.WriteLine($"Download failed: {ex.Message}");
            return 2;
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static string? ResolveActiveService(ILogger logger)
    {
        foreach (var name in new[] { ServiceName, LegacyServiceName })
        {
            var code = Systemctl.IsActive(name);
            if (code == 0)
            {
                logger.LogInformation("Active service: {Service}.", name);
                return name;
            }

            // Exit code 3 = inactive (stopped but unit exists); still a valid target.
            if (code == 3)
            {
                logger.LogInformation("Service {Service} is inactive (stopped).", name);
                return name;
            }

            // Exit code 5 = unit not found; try next.
        }

        logger.LogInformation("No installed service unit found ({Service} or {Legacy}). A new unit will be written.", ServiceName, LegacyServiceName);
        return null;
    }

    private static void RunSystemctl(string action, string service, TimeSpan timeout, ILogger logger)
    {
        try
        {
            var code = Systemctl.Run(string.IsNullOrEmpty(service) ? action : $"{action} {service}", timeout);
            if (code is null)
            {
                logger.LogWarning("systemctl {Action} {Service} did not finish within {Seconds} s.", action, service, (int)timeout.TotalSeconds);
            }
            else if (code == 5)
            {
                logger.LogInformation("systemctl {Action} {Service}: unit not found (code 5) - skipping.", action, service);
            }
            else if (code != 0)
            {
                logger.LogWarning("systemctl {Action} {Service} exited with code {Code}.", action, service, code);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "systemctl {Action} {Service} failed.", action, service);
        }
    }


    private static string? TryGetInstalledVersion(string binaryPath)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(binaryPath, "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            var output = proc?.StandardOutput.ReadLine()?.Trim();
            proc?.WaitForExit(5_000);
            return string.IsNullOrWhiteSpace(output) ? null : output;
        }
        catch
        {
            return null;
        }
    }

    // Matches a version pair such as "2.35" anywhere in a line.
    [GeneratedRegex(@"\b(\d+)\.(\d+)\b")]
    private static partial Regex GlibcVersionRegex();

    private static string SelectBinaryFileName(string rid, ILogger logger)
    {
        const int legacyMinorThreshold = 32;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("ldd", "--version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                logger.LogWarning("Could not start ldd to detect glibc version - using legacy binary.");
                return $"{BinaryName}-{rid}-legacy";
            }

            var firstLine = proc.StandardOutput.ReadLine() ?? string.Empty;
            if (string.IsNullOrEmpty(firstLine))
                firstLine = proc.StandardError.ReadLine() ?? string.Empty;
            proc.WaitForExit(3_000);

            // Find the rightmost version pair on the first line, e.g. "ldd (GNU libc) 2.35" -> 35.
            var matches = GlibcVersionRegex().Matches(firstLine);
            if (matches.Count > 0 && int.TryParse(matches[matches.Count - 1].Groups[2].Value, out var minor))
            {
                if (minor >= legacyMinorThreshold)
                {
                    logger.LogInformation("Installing standard binary (glibc 2.{Minor}).", minor);
                    return $"{BinaryName}-{rid}";
                }
                logger.LogInformation("Installing legacy binary (glibc 2.{Minor}).", minor);
                return $"{BinaryName}-{rid}-legacy";
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to detect glibc version - using legacy binary.");
        }

        logger.LogWarning("Could not determine glibc version - using legacy binary.");
        return $"{BinaryName}-{rid}-legacy";
    }
}
