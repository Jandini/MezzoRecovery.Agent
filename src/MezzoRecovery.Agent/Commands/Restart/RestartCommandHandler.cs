using System.CommandLine;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.Commands.Restart;

internal sealed class RestartCommandHandler(ILoggerFactory loggerFactory)
{
    private const string ServiceName = "mra.service";
    private const string LegacyServiceName = "mezzorecovery-agent.service";

    public static void AddOptions(Command _) { }

    public Task<int> RunAsync(ParseResult _, CancellationToken ct)
    {
        var logger = loggerFactory.CreateLogger<RestartCommandHandler>();

        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine("Restart is only supported on Linux.");
            return Task.FromResult(1);
        }

        if (Environment.IsPrivilegedProcess != true)
        {
            Console.Error.WriteLine("Restart must run as root (use sudo).");
            return Task.FromResult(1);
        }

        var service = ResolveActiveService(logger);
        if (service is null)
        {
            Console.Error.WriteLine($"No installed service unit found ({ServiceName} or {LegacyServiceName}).");
            return Task.FromResult(1);
        }

        logger.LogInformation("Restarting {Service}.", service);
        if (!RunSystemctl("restart", service, logger))
            return Task.FromResult(1);

        if (Systemctl.IsActive(service) != 0)
        {
            Console.Error.WriteLine($"Service {service} is not active after the restart. Check: systemctl status {service}");
            return Task.FromResult(1);
        }

        Console.WriteLine($"Service {service} restarted.");
        return Task.FromResult(0);
    }

    private static string? ResolveActiveService(ILogger logger)
    {
        foreach (var name in new[] { ServiceName, LegacyServiceName })
        {
            var code = Systemctl.IsActive(name);
            if (code is 0 or 3)
            {
                logger.LogInformation("Found service: {Service}.", name);
                return name;
            }
        }

        return null;
    }

    private static bool RunSystemctl(string action, string service, ILogger logger)
    {
        try
        {
            var code = Systemctl.Run($"{action} {service}", Systemctl.ServiceJobTimeout);
            if (code is null)
            {
                logger.LogWarning("systemctl {Action} {Service} did not finish within {Seconds} s.",
                    action, service, (int)Systemctl.ServiceJobTimeout.TotalSeconds);
                return false;
            }

            if (code != 0)
            {
                logger.LogWarning("systemctl {Action} {Service} exited with code {Code}.", action, service, code);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to run systemctl {Action} {Service}.", action, service);
            return false;
        }
    }
}
