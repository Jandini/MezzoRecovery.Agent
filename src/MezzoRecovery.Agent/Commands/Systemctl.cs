using System.Diagnostics;

namespace MezzoRecovery.Agent.Commands;

/// <summary>Runs systemctl for the update and restart commands.</summary>
internal static class Systemctl
{
    // systemd waits up to 90 s (DefaultTimeoutStopSec) for the old process before killing it, and a
    // start queued behind that stop waits too. Allow more than that so the command never gives up first.
    public static readonly TimeSpan ServiceJobTimeout = TimeSpan.FromSeconds(120);

    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Returns the exit code, or null when systemctl is still running after the timeout. Output is
    /// drained and discarded so it neither reaches the console nor blocks systemctl on a full pipe.
    /// </summary>
    public static int? Run(string args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo("systemctl", args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("systemctl could not be started.");
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        if (proc.WaitForExit(timeout))
            return proc.ExitCode;

        // Killing the client does not cancel the systemd job; it only stops this process waiting.
        proc.Kill();
        return null;
    }

    /// <summary>Exit code of <c>systemctl is-active</c>: 0 active, 3 inactive, 4 or 5 no such unit, -1 on failure.</summary>
    public static int IsActive(string service)
    {
        try
        {
            return Run($"is-active {service}", QueryTimeout) ?? -1;
        }
        catch
        {
            return -1;
        }
    }
}
