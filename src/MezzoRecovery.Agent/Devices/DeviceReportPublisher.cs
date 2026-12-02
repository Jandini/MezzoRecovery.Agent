using MezzoRecovery.Agent.Configuration;
using MezzoRecovery.Agent.Contracts;
using MezzoRecovery.Agent.TapeOperations;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace MezzoRecovery.Agent.Devices;

/// <summary>
/// All paths that report tape device state and live operation state to the API
/// funnel through here so the store, the in-memory mirror, and the wire stay in
/// lockstep.
/// </summary>
public sealed class DeviceReportPublisher(
    TapeDeviceDiscoveryService discovery,
    AgentDeviceStateStore store,
    TapeOperationStateStore operationState,
    TapeMediaLoader mediaLoader,
    DeviceDiscoveryOptions discoveryOptions,
    ILogger<DeviceReportPublisher> logger)
{
    private volatile string? _lastPublishedFingerprint;
    private volatile bool _faultReported;
    private volatile string? _lastReportedFault;
    /// <summary>
    /// Runs a full discovery sweep (slow, opens devices, refreshes everything),
    /// stores the result, and reports it to the API. Skips probing devices that
    /// currently have an active operation so the sweep never disturbs a read.
    /// </summary>
    public async Task PublishFullDiscoveryAsync(HubConnection hub, CancellationToken ct, bool suppressIfUnchanged = false)
    {
        if (!discoveryOptions.Enabled)
            return;

        try
        {
            var busyKeys = operationState.SnapshotBusyStableKeys();
            var devices = discovery.DiscoverDevices(busyKeys);
            await ReportDiscoveryFaultAsync(hub, discovery.LastError, ct);

            // Drop loader trackers for devices that vanished between sweeps.
            foreach (var goneKey in store.StableKeysMissingFrom(devices))
                mediaLoader.ForgetDevice(goneKey);

            store.ReplaceAll(devices);

            // Feed the loader the post-replace snapshot so MediaStatus is recomputed and
            // first-sighting preflight can fire on agent start (or after reconnect).
            foreach (var device in store.Snapshot())
                mediaLoader.Observe(hub, device, flags: null, device.Status);

            // Re-snapshot in case Observe mutated MediaStatus.
            var publish = store.Snapshot();

            var fingerprint = ComputeWireFingerprint(publish);
            if (suppressIfUnchanged && fingerprint == _lastPublishedFingerprint)
            {
                logger.LogDebug("Device discovery: {Count} device(s), no change since last report.", publish.Count);
                return;
            }

            _lastPublishedFingerprint = fingerprint;
            await hub.InvokeAsync(AgentHubMethods.ReportTapeDevices, publish.Select(MapToWire).ToArray(), ct);
            logger.LogInformation("Reported {Count} tape device(s) (full discovery).", publish.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to publish full device discovery.");
        }
    }

    /// <summary>
    /// Shows a failed discovery on the agent card and clears it once discovery works again (FUN-12).
    /// The first sweep after start always reports, so a fault fixed while the agent was down clears.
    /// </summary>
    private async Task ReportDiscoveryFaultAsync(HubConnection hub, string? fault, CancellationToken ct)
    {
        if (_faultReported && fault == _lastReportedFault)
            return;

        try
        {
            await hub.InvokeAsync(AgentHubMethods.ReportAgentFault,
                new AgentFaultReport(AgentFaultSources.DeviceDiscovery, fault, DateTimeOffset.UtcNow), ct);
            _lastReportedFault = fault;
            _faultReported = true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An API older than FUN-12 has no such hub method; the fault stays in the agent log.
            logger.LogDebug(ex, "Could not report the device discovery fault to the API.");
        }
    }

    private static string ComputeWireFingerprint(IReadOnlyList<AgentTapeDeviceDto> devices) =>
        string.Join(";", devices
            .OrderBy(d => d.StableDeviceKey, StringComparer.Ordinal)
            .Select(d =>
                $"{d.StableDeviceKey}|{MapDeviceStatusToWire(d.Status)}|{MapMediaStatusToWire(d.MediaStatus)}" +
                $"|{d.IsPresent}|{d.IsAccessible}|{d.MtStatusLabels}|{d.Vendor}|{d.Model}|{d.SerialNumber}" +
                $"|{d.ReadBlockSizeBytes}|{d.ReadBufferSizeBytes}|{d.SupportedTapeGenerations}|{d.LoadedTapeGeneration}"));

    /// <summary>
    /// Sends the current cached state to the API without re-running discovery.
    /// Used by the status poller after it mutates one or more device statuses.
    /// </summary>
    public async Task PublishCurrentAsync(HubConnection hub, CancellationToken ct)
    {
        var snapshot = store.Snapshot();
        if (snapshot.Count == 0) return;

        try
        {
            await hub.InvokeAsync(AgentHubMethods.ReportTapeDevices, snapshot.Select(MapToWire).ToArray(), ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish cached device state.");
        }
    }

    /// <summary>
    /// Sends the agent's authoritative live-operation snapshot to the API. The
    /// API uses this to reconcile its in-memory <c>IDeviceLiveStateService</c>:
    /// any live entry the agent no longer claims is cleared and broadcast to
    /// the UI. Called after every operation terminates and on every poll tick,
    /// so a single dropped <c>TapeOperationCancelled</c> can never leave a
    /// ghost "still reading" badge on a card.
    /// </summary>
    public async Task PublishActiveOperationsAsync(HubConnection hub, CancellationToken ct)
    {
        try
        {
            var snapshots = operationState.BuildSnapshots();
            await hub.InvokeAsync(AgentHubMethods.ReportActiveOperations, snapshots, ct);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to publish active operations snapshot.");
        }
    }

    /// <summary>
    /// On-demand refresh for one drive: probe MT status when idle, push device
    /// cache, then reconcile live operations with the API.
    /// </summary>
    /// <param name="forcePreflight">
    /// When <c>true</c> identification is triggered regardless of preflight history — used
    /// by the operator's explicit Refresh button so a previously-errored tape is re-identified
    /// without needing a physical eject/reload cycle.
    /// </param>
    public async Task PublishDeviceStateRefreshAsync(
        HubConnection hub,
        string stableDeviceKey,
        CancellationToken ct,
        bool forcePreflight = false)
    {
        if (!operationState.IsDeviceBusyByStableKey(stableDeviceKey))
        {
            var device = store.GetByStableKey(stableDeviceKey);
            if (device is not null)
            {
                var (status, labels, flags) = discovery.ProbeStatus(device);
                var changed = store.UpdateStatus(stableDeviceKey, status, labels);
                // Pass the fresh DTO (with latest preflight history) into the loader so it
                // can re-evaluate the trigger policy and recompute MediaStatus.
                var refreshed = store.GetByStableKey(stableDeviceKey) ?? device;
                if (mediaLoader.Observe(hub, refreshed, flags, status, forcePreflight))
                    changed = true;
                if (changed)
                    await PublishCurrentAsync(hub, ct);
            }
        }

        await PublishActiveOperationsAsync(hub, ct);
    }

    /// <summary>
    /// Maps the agent's internal device DTO to the wire DTO that the server's
    /// AgentHub.ReportTapeDevices method expects. Agent-side status enums are richer
    /// than the domain model; this method normalises them to the values the server
    /// can parse and persist.
    /// <para>
    /// Exposed as <c>internal static</c> so <c>TapePreflightRunner</c> can reuse it
    /// without taking a constructor dependency on <c>DeviceReportPublisher</c> (which
    /// would close the DI cycle runner → publisher → loader → trigger → runner).
    /// </para>
    /// </summary>
    internal static TapeDeviceReport MapToWire(AgentTapeDeviceDto d) => new(
        StableDeviceKey:         d.StableDeviceKey,
        LinuxDevicePath:         d.LinuxDevicePath,
        NonRewindingDevicePath:  d.NonRewindingDevicePath,
        RewindingDevicePath:     d.RewindingDevicePath,
        Vendor:                  d.Vendor,
        Model:                   d.Model,
        Revision:                d.Revision,
        SerialNumber:            d.SerialNumber,
        SysfsPath:               d.SysfsPath,
        ScsiAddress:             d.ScsiAddress,
        MtStatusLabels:          d.MtStatusLabels,
        IsPresent:               d.IsPresent,
        IsAccessible:            d.IsAccessible,
        ReadBlockSizeBytes:      d.ReadBlockSizeBytes,
        ReadBufferSizeBytes:     d.ReadBufferSizeBytes,
        DeviceStatus:            MapDeviceStatusToWire(d.Status),
        MediaStatus:             MapMediaStatusToWire(d.MediaStatus),
        SupportedTapeGenerations: d.SupportedTapeGenerations,
        LoadedTapeGeneration:    d.LoadedTapeGeneration);

    // Normalises agent device status to domain-supported values.
    // No-tape is modelled as Ready + MediaStatus.NoMedia; Unavailable maps to Error.
    internal static string MapDeviceStatusToWire(AgentTapeDeviceStatus s) => s switch
    {
        AgentTapeDeviceStatus.Present          => "Ready",
        AgentTapeDeviceStatus.Ready            => "Ready",
        AgentTapeDeviceStatus.NoMedia          => "Ready",
        AgentTapeDeviceStatus.Busy             => "Busy",
        AgentTapeDeviceStatus.PermissionDenied => "PermissionDenied",
        AgentTapeDeviceStatus.Unavailable      => "Error",
        AgentTapeDeviceStatus.Error            => "Error",
        AgentTapeDeviceStatus.Removed          => "Removed",
        _                                      => "Unknown",
    };

    // Maps agent media status to the domain-supported wire values.
    // Operation states (Identifying, Reading, etc.) are passed through so the API
    // can store and broadcast the full cartridge lifecycle to the UI.
    internal static string MapMediaStatusToWire(TapeMediaStatus s) => s switch
    {
        TapeMediaStatus.NoMedia        => "NoMedia",
        TapeMediaStatus.Identifying    => "Identifying",
        TapeMediaStatus.Ready          => "Ready",
        TapeMediaStatus.Error          => "Error",
        TapeMediaStatus.Reading        => "Reading",
        TapeMediaStatus.FastForwarding => "FastForwarding",
        TapeMediaStatus.Rewinding      => "Rewinding",
        TapeMediaStatus.Ejecting       => "Ejecting",
        TapeMediaStatus.Empty          => "Empty",
        _                              => "Unknown",
    };
}
