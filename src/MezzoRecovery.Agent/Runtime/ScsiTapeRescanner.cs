using MezzoRecovery.TapeDrive.Abstractions;
using MezzoRecovery.TapeDrive.Linux;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.Runtime;

/// <summary>
/// Removes tape devices the kernel still lists but that no longer answer, then rescans the SCSI hosts.
/// Logs under the connection loop's category, as it did when this was part of the loop.
/// </summary>
public sealed class ScsiTapeRescanner(
    IScsiHostEnumerator scsiEnumerator,
    IScsiTapeDeviceManager scsiTapeDeviceManager,
    ILogger<AgentConnectionLoop> logger)
{
    public void Rescan()
    {
        RemoveStaleScsiTapeDevices();
        scsiEnumerator.ScanScsiHosts();
    }

    private void RemoveStaleScsiTapeDevices()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var devices = scsiTapeDeviceManager.GetScsiTapeDevices();
        if (devices.Count == 0)
            return;

        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var device in devices)
        {
            if (!seen.Add(device.ScsiAddress))
                continue;

            var devPath = "/dev/" + device.DeviceName;
            var probe = LinuxTapeDriveStatus.Probe(devPath);
            if (probe.Ok || probe.Errno != 5)
                continue;

            logger.LogInformation(
                "RescanScsi: removing stale tape device {DeviceName} at {ScsiAddress} (EIO).",
                device.DeviceName, device.ScsiAddress);

            if (!scsiTapeDeviceManager.TryDeleteScsiDevice(device.ScsiAddress))
                logger.LogWarning(
                    "RescanScsi: failed to remove {ScsiAddress} - root access may be required.",
                    device.ScsiAddress);
        }
    }
}
