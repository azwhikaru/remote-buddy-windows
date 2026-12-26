// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Localization;
using RemoteBuddy.Core.Models;

namespace RemoteBuddy.Platform.Windows.Audio;

public enum DriverReadinessStatus
{
    Ready,
    NotInstalled,
    Disabled,
    RebootRequired,
    InitializationFailed
}

public enum CableOutputReadiness
{
    Unknown,
    Active,
    Disabled,
    Missing
}

public static class VirtualAudioAuditor
{
    internal const string VbCableAdapterName = "VB-Audio Virtual Cable";
    internal const string SteamMicrophoneAdapterName = "Steam Streaming Microphone";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);
    private static readonly object _auditLock = new();
    private static readonly object _notificationLock = new();
    private static readonly object _resolutionLock = new();
    private static readonly PropertyKey ContainerIdKey = new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);
    private static int _endpointVersion;
    private static int _preferredDriver = (int)VirtualAudioDriverPreference.Auto;
    private static bool _prewarmEnabled;
    private static Task<EndpointResolution>? _resolving;
    // Only the resolver uses the metadata. Notifications queue property invalidations separately.
    private static readonly Dictionary<string, EndpointMetadata> EndpointProperties = new(StringComparer.Ordinal);
    private static readonly HashSet<string> ChangedEndpointProperties = new(StringComparer.Ordinal);
    private static bool _clearEndpointProperties;
    private static EndpointResolution? _resolved;
    private static AuditSnapshot? _lastAudit;

    private sealed record EndpointMetadata(string AdapterName, string FriendlyName, Guid? ContainerId);
    private sealed record EndpointResolution(
        int Version,
        VirtualAudioDriverPreference Preference,
        VirtualAudioBackend Backend,
        CableEndpoint? Input,
        CableEndpoint? Output,
        DriverReadinessStatus UnavailableStatus,
        DateTime ResolvedAt,
        VirtualAudioBackend FallbackBackend = VirtualAudioBackend.None,
        CableEndpoint? FallbackInput = null,
        CableEndpoint? FallbackOutput = null);
    private sealed record AuditSnapshot(
        EndpointResolution Resolution,
        DriverReadinessStatus Status,
        CableOutputReadiness Output,
        VirtualAudioBackend Backend,
        DateTime AuditedAt);

    internal readonly record struct CableEndpoint(
        string Id, string AdapterName, Guid? ContainerId, DeviceState State, string FriendlyName = "");
    private static MMDeviceEnumerator? _notificationEnumerator;
    private static EndpointNotificationClient? _notificationClient;

    public static DriverReadinessStatus? StatusOverride { get; set; }
    public static CableOutputReadiness? CableOutputOverride { get; set; }
    public static VirtualAudioBackend? ActiveBackendOverride { get; set; }
    public static VirtualAudioDriverPreference PreferredDriver
    {
        get => (VirtualAudioDriverPreference)Volatile.Read(ref _preferredDriver);
        set
        {
            if (!Enum.IsDefined(value)) value = VirtualAudioDriverPreference.Auto;
            int next = (int)value;
            if (Interlocked.Exchange(ref _preferredDriver, next) == next) return;
            lock (_resolutionLock)
            {
                Volatile.Write(ref _resolved, null);
                Volatile.Write(ref _lastAudit, null);
            }
            InvalidateEndpoints();
        }
    }
    public static bool IsCableOutputActive => GetCableOutputStatus() == CableOutputReadiness.Active;
    public static bool IsCableOutputDisabled => GetCableOutputStatus() == CableOutputReadiness.Disabled;
    public static bool IsCableOutputMissing => GetCableOutputStatus() == CableOutputReadiness.Missing;

    internal static VirtualAudioBackend IdentifyBackend(string adapterName)
    {
        if (adapterName.Equals(VbCableAdapterName, StringComparison.OrdinalIgnoreCase))
            return VirtualAudioBackend.VbCable;
        if (adapterName.Equals(SteamMicrophoneAdapterName, StringComparison.OrdinalIgnoreCase))
            return VirtualAudioBackend.SteamStreamingMicrophone;
        return VirtualAudioBackend.None;
    }

    internal static string GetBackendDisplayName(VirtualAudioBackend backend) => backend switch
    {
        VirtualAudioBackend.VbCable => "VB-CABLE",
        VirtualAudioBackend.SteamStreamingMicrophone => SteamMicrophoneAdapterName,
        _ => "Virtual Audio"
    };

    public static VirtualAudioBackend GetActiveBackend() =>
        ActiveBackendOverride ?? (StatusOverride is { } status
            ? GetOverrideBackend(status)
            : Volatile.Read(ref _lastAudit)?.Backend ?? Volatile.Read(ref _resolved)?.Backend ?? VirtualAudioBackend.None);

    public static CableOutputReadiness GetCableOutputStatus() =>
        CableOutputOverride ?? (StatusOverride is { } status
            ? GetOverrideOutput(status)
            : Volatile.Read(ref _lastAudit)?.Output ?? CableOutputReadiness.Unknown);

    private static CableOutputReadiness GetOverrideOutput(DriverReadinessStatus status) =>
        status == DriverReadinessStatus.Ready ? CableOutputReadiness.Active : CableOutputReadiness.Unknown;

    private static VirtualAudioBackend GetOverrideBackend(DriverReadinessStatus status)
    {
        if (ActiveBackendOverride is { } overridden) return overridden;
        if (PreferredDriver == VirtualAudioDriverPreference.SteamStreamingMicrophone)
            return VirtualAudioBackend.SteamStreamingMicrophone;
        return status == DriverReadinessStatus.Ready ? VirtualAudioBackend.VbCable : VirtualAudioBackend.None;
    }

    private sealed class EndpointNotificationClient : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => InvalidateEndpoints();
        public void OnDeviceAdded(string pwstrDeviceId) => InvalidateEndpoints(pwstrDeviceId);
        public void OnDeviceRemoved(string deviceId) => InvalidateEndpoints(deviceId);
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            if (key.Equals(ContainerIdKey) || key.Equals(PropertyKeys.PKEY_DeviceInterface_FriendlyName) ||
                key.Equals(PropertyKeys.PKEY_Device_FriendlyName))
                InvalidateEndpoints(pwstrDeviceId);
        }
    }

    private static void EnsureEndpointNotificationRegistered()
    {
        lock (_notificationLock)
        {
            if (_notificationEnumerator != null) return;
            try
            {
                var enumerator = new MMDeviceEnumerator();
                var client = new EndpointNotificationClient();
                if (enumerator.RegisterEndpointNotificationCallback(client) == 0)
                {
                    _notificationEnumerator = enumerator;
                    _notificationClient = client;
                }
                else
                {
                    enumerator.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLogger.Debug($"Endpoint notification callback registration skipped: {ex.Message}", "VirtualAudioAuditor");
            }
        }
    }

    public static void PrewarmEndpointCache()
    {
        lock (_resolutionLock) _prewarmEnabled = true;
        _ = ResolveEndpointsAsync();
    }

    public static void Shutdown()
    {
        lock (_resolutionLock)
        {
            _prewarmEnabled = false;
            _clearEndpointProperties = true;
            Interlocked.Increment(ref _endpointVersion);
            Volatile.Write(ref _resolved, null);
            Volatile.Write(ref _lastAudit, null);
        }

        lock (_notificationLock)
        {
            if (_notificationEnumerator == null) return;
            try
            {
                if (_notificationClient != null)
                    _notificationEnumerator.UnregisterEndpointNotificationCallback(_notificationClient);
            }
            catch { }
            try { _notificationEnumerator.Dispose(); } catch { }
            _notificationEnumerator = null;
            _notificationClient = null;
        }
    }

    public static void ResetDeviceCache() => InvalidateEndpoints(clearAllProperties: true);

    private static void InvalidateEndpoints(string? changedId = null, bool clearAllProperties = false)
    {
        lock (_resolutionLock)
        {
            if (changedId != null) ChangedEndpointProperties.Add(changedId);
            _clearEndpointProperties |= clearAllProperties;
            Interlocked.Increment(ref _endpointVersion);
            if (_prewarmEnabled) _ = ResolveEndpointsAsync();
        }
    }

    private static Task<EndpointResolution> ResolveEndpointsAsync()
    {
        lock (_resolutionLock)
        {
            if (IsCurrent(_resolved)) return Task.FromResult(_resolved!);
            return _resolving ??= Task.Run(ResolveEndpoints);
        }
    }

    private static bool IsCurrent(EndpointResolution? resolved) =>
        resolved != null && resolved.Version == Volatile.Read(ref _endpointVersion) &&
        resolved.Preference == PreferredDriver &&
        ((resolved.Input != null && resolved.Output is { State: DeviceState.Active }) ||
            DateTime.UtcNow - resolved.ResolvedAt < CacheTtl);

    private static EndpointResolution ResolveEndpoints()
    {
        EnsureEndpointNotificationRegistered();
        while (true)
        {
            int version;
            VirtualAudioDriverPreference preference;
            lock (_resolutionLock)
            {
                version = _endpointVersion;
                preference = PreferredDriver;
                if (_clearEndpointProperties) EndpointProperties.Clear();
                foreach (string id in ChangedEndpointProperties) EndpointProperties.Remove(id);
                _clearEndpointProperties = false;
                ChangedEndpointProperties.Clear();
            }
            var resolved = ScanEndpoints(version, preference);
            lock (_resolutionLock)
            {
                if (_prewarmEnabled && (version != _endpointVersion || preference != PreferredDriver)) continue;
                Volatile.Write(ref _resolved, resolved);
                _resolving = null;
                return resolved;
            }
        }
    }

    private static EndpointResolution ScanEndpoints(int version, VirtualAudioDriverPreference preference)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var enumeratedIds = new HashSet<string>(StringComparer.Ordinal);
            var inputs = ReadCableEndpoints(enumerator, DataFlow.Render, enumeratedIds);
            var outputs = ReadCableEndpoints(enumerator, DataFlow.Capture, enumeratedIds);
            foreach (string id in EndpointProperties.Keys.Where(id => !enumeratedIds.Contains(id)).ToArray())
                EndpointProperties.Remove(id);
            var selection = SelectPreferredEndpointsWithFallback(inputs, outputs, preference);
            return new EndpointResolution(
                version,
                preference,
                selection.Backend,
                selection.Input,
                selection.Output,
                selection.UnavailableStatus,
                DateTime.UtcNow,
                selection.FallbackBackend,
                selection.FallbackInput,
                selection.FallbackOutput);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Virtual audio endpoint resolution failed (preference={preference}): {ex.Message}", "VirtualAudioAuditor");
            return new EndpointResolution(version, preference, VirtualAudioBackend.None, null, null, DriverReadinessStatus.InitializationFailed, DateTime.UtcNow);
        }
    }

    public static DriverReadinessStatus AuditCableInputDevice(bool forceRefresh = false)
    {
        lock (_auditLock)
        {
            if (StatusOverride is { } overridden) return overridden;
            var previous = Volatile.Read(ref _lastAudit);
            if (!forceRefresh && previous != null && IsCurrent(previous.Resolution) &&
                DateTime.UtcNow - previous.AuditedAt < CacheTtl)
                return previous.Status;

            var resolution = ResolveEndpointsAsync().GetAwaiter().GetResult();
            var status = RunAudit(resolution, out var output, out var activeBackend, out var effectiveResolution);
            if (!ReferenceEquals(effectiveResolution, resolution))
            {
                lock (_resolutionLock)
                {
                    if (_resolved == resolution)
                        Volatile.Write(ref _resolved, effectiveResolution);
                }
            }
            Volatile.Write(ref _lastAudit, new AuditSnapshot(effectiveResolution, status, output, activeBackend, DateTime.UtcNow));
            return status;
        }
    }

    public static DriverReadinessStatus AuditBackendDevice(VirtualAudioBackend backend)
    {
        if (StatusOverride is { } overridden) return overridden;
        if (backend == VirtualAudioBackend.None) return DriverReadinessStatus.NotInstalled;

        lock (_auditLock)
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var inputs = ReadEndpointsUncached(enumerator, DataFlow.Render, backend);
                var outputs = ReadEndpointsUncached(enumerator, DataFlow.Capture, backend);
                var pair = SelectBackendPair(backend, inputs, outputs);
                var unavailable = ComputeBackendUnavailableStatus(backend, inputs);
                if (pair.Input is not { } input)
                {
                    AppLogger.Warn($"{GetBackendDisplayName(backend)} backend audit result: {unavailable} (active render endpoint not found)", "VirtualAudioAuditor");
                    return unavailable;
                }

                var outputStatus = pair.Output?.State switch
                {
                    DeviceState.Active => CableOutputReadiness.Active,
                    DeviceState.Disabled => CableOutputReadiness.Disabled,
                    _ => CableOutputReadiness.Missing
                };

                WaveFormat? mixFormat = null;
                using var device = enumerator.GetDevice(input.Id);
                return TestCableInput(backend, device, outputStatus, ref mixFormat);
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"{GetBackendDisplayName(backend)} backend audit failed (HResult=0x{ex.HResult:X8}): {ex.Message}", "VirtualAudioAuditor");
                return DriverReadinessStatus.InitializationFailed;
            }
        }
    }

    public static DriverReadinessStatus GetCachedStatus()
    {
        if (StatusOverride is { } overridden) return overridden;
        var previous = Volatile.Read(ref _lastAudit);
        return previous != null && IsCurrent(previous.Resolution)
            ? previous.Status
            : AuditCableInputDevice();
    }

    public static bool TryGetCachedStatus(out DriverReadinessStatus status, out CableOutputReadiness cableOutput) =>
        TryGetCachedStatus(out status, out cableOutput, out _);

    public static bool TryGetCachedStatus(
        out DriverReadinessStatus status,
        out CableOutputReadiness cableOutput,
        out VirtualAudioBackend backend)
    {
        if (StatusOverride is { } overridden)
        {
            status = overridden;
            cableOutput = CableOutputOverride ?? GetOverrideOutput(overridden);
            backend = GetOverrideBackend(overridden);
            return true;
        }

        var snapshot = Volatile.Read(ref _lastAudit);
        status = snapshot?.Status ?? DriverReadinessStatus.NotInstalled;
        cableOutput = CableOutputOverride ?? snapshot?.Output ?? CableOutputReadiness.Unknown;
        backend = ActiveBackendOverride ?? snapshot?.Backend ?? VirtualAudioBackend.None;
        return snapshot != null;
    }

    internal static string DescribeMixFormat(WaveFormat? mixFormat) => mixFormat == null
        ? "unknown"
        : $"{mixFormat.SampleRate}Hz {mixFormat.BitsPerSample}-bit {mixFormat.Channels}ch {mixFormat.Encoding}";

    private static CableOutputReadiness MapOutputState(CableEndpoint? input, CableEndpoint? output) =>
        input == null ? CableOutputReadiness.Unknown : output?.State switch
        {
            DeviceState.Active => CableOutputReadiness.Active,
            DeviceState.Disabled => CableOutputReadiness.Disabled,
            _ => CableOutputReadiness.Missing
        };

    private static DriverReadinessStatus RunAudit(
        EndpointResolution resolution,
        out CableOutputReadiness outputStatus,
        out VirtualAudioBackend activeBackend,
        out EndpointResolution effectiveResolution)
    {
        effectiveResolution = resolution;
        activeBackend = resolution.Backend;
        outputStatus = MapOutputState(resolution.Input, resolution.Output);
        if (resolution.Input is not { } input)
        {
            AppLogger.Warn($"Virtual audio audit result: {resolution.UnavailableStatus} (preference={resolution.Preference}, active render endpoint not found)", "VirtualAudioAuditor");
            return resolution.UnavailableStatus;
        }

        if (outputStatus != CableOutputReadiness.Active)
            AppLogger.Warn($"{GetBackendDisplayName(activeBackend)} paired recording endpoint: {outputStatus}", "VirtualAudioAuditor");

        var primaryResult = AuditResolvedCandidate(activeBackend, input, outputStatus);
        if (primaryResult == DriverReadinessStatus.Ready)
            return DriverReadinessStatus.Ready;

        if (resolution.Preference == VirtualAudioDriverPreference.Auto &&
            resolution.FallbackBackend != VirtualAudioBackend.None &&
            resolution.FallbackInput is { } fallbackInput)
        {
            var fallbackOutputStatus = MapOutputState(fallbackInput, resolution.FallbackOutput);
            AppLogger.Warn($"{GetBackendDisplayName(activeBackend)} audit failed ({primaryResult}); trying fallback backend {GetBackendDisplayName(resolution.FallbackBackend)}", "VirtualAudioAuditor");
            var fallbackResult = AuditResolvedCandidate(resolution.FallbackBackend, fallbackInput, fallbackOutputStatus);
            if (fallbackResult == DriverReadinessStatus.Ready)
            {
                activeBackend = resolution.FallbackBackend;
                outputStatus = fallbackOutputStatus;
                effectiveResolution = resolution with
                {
                    Backend = resolution.FallbackBackend,
                    Input = fallbackInput,
                    Output = resolution.FallbackOutput,
                    FallbackBackend = VirtualAudioBackend.None,
                    FallbackInput = null,
                    FallbackOutput = null
                };
                return DriverReadinessStatus.Ready;
            }
        }

        return primaryResult;
    }

    private static DriverReadinessStatus AuditResolvedCandidate(
        VirtualAudioBackend backend,
        CableEndpoint input,
        CableOutputReadiness outputStatus)
    {
        WaveFormat? mixFormat = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var renderDevice = enumerator.GetDevice(input.Id);
            return TestCableInput(backend, renderDevice, outputStatus, ref mixFormat);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"{GetBackendDisplayName(backend)} audit failed (HResult=0x{ex.HResult:X8}, MixFormat={DescribeMixFormat(mixFormat)}): {ex.Message}", "VirtualAudioAuditor");
            return DriverReadinessStatus.InitializationFailed;
        }
    }

    private static DriverReadinessStatus TestCableInput(
        VirtualAudioBackend backend,
        MMDevice cableInput,
        CableOutputReadiness outputStatus,
        ref WaveFormat? mixFormat)
    {
        string backendName = GetBackendDisplayName(backend);
        try
        {
            using var client = cableInput.AudioClient;
            mixFormat = client.MixFormat;
        }
        catch { }
        if (mixFormat != null && (mixFormat.SampleRate != 16000 || mixFormat.Channels != 1 || mixFormat.BitsPerSample != 16))
        {
            AppLogger.Debug($"{backendName} native MixFormat ({DescribeMixFormat(mixFormat)}) differs from 16kHz 16-bit Mono; relying on WASAPI shared-mode resampler", "VirtualAudioAuditor");
        }

        // Real WASAPI test open
        using var testOut = new WasapiOut(cableInput, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
        IWaveProvider dummyProvider = new BufferedWaveProvider(new WaveFormat(16000, 16, 1));
        testOut.Init(dummyProvider);
        AppLogger.Info($"{backendName} audit result: Ready (WASAPI test open succeeded, Endpoint={cableInput.FriendlyName}, Output={outputStatus}, MixFormat: {DescribeMixFormat(mixFormat)})", "VirtualAudioAuditor");
        return DriverReadinessStatus.Ready;
    }

    private static List<CableEndpoint> ReadCableEndpoints(MMDeviceEnumerator enumerator, DataFlow flow, HashSet<string> enumeratedIds)
    {
        var result = new List<CableEndpoint>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.All))
        {
            using (device)
            {
                try
                {
                    string id = device.ID;
                    enumeratedIds.Add(id);
                    if (!EndpointProperties.TryGetValue(id, out var metadata))
                    {
                        metadata = ReadEndpointMetadata(device);
                        EndpointProperties[id] = metadata;
                    }
                    if (IdentifyBackend(metadata.AdapterName) != VirtualAudioBackend.None)
                        result.Add(new(id, metadata.AdapterName, metadata.ContainerId, device.State, metadata.FriendlyName));
                }
                catch (COMException) { }
            }
        }
        return result;
    }

    private static List<CableEndpoint> ReadEndpointsUncached(
        MMDeviceEnumerator enumerator,
        DataFlow flow,
        VirtualAudioBackend backend)
    {
        var result = new List<CableEndpoint>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.All))
        {
            using (device)
            {
                try
                {
                    var metadata = ReadEndpointMetadata(device);
                    if (IdentifyBackend(metadata.AdapterName) == backend)
                        result.Add(new(device.ID, metadata.AdapterName, metadata.ContainerId, device.State, metadata.FriendlyName));
                }
                catch (COMException) { }
            }
        }
        return result;
    }

    private static EndpointMetadata ReadEndpointMetadata(MMDevice device)
    {
        string adapter = device.DeviceFriendlyName;
        if (IdentifyBackend(adapter) == VirtualAudioBackend.None)
            return new EndpointMetadata(adapter, string.Empty, null);

        string friendlyName = device.FriendlyName;
        Guid? containerId = null;
        try
        {
            var properties = device.Properties;
            if (properties.Contains(ContainerIdKey) &&
                Guid.TryParse(properties[ContainerIdKey].Value?.ToString(), out Guid id) && id != Guid.Empty)
                containerId = id;
        }
        catch (Exception ex) when (ex is COMException or NotSupportedException or NotImplementedException)
        {
            AppLogger.Debug($"Audio endpoint does not provide a container ID: {ex.Message}", "VirtualAudioAuditor");
        }
        return new EndpointMetadata(adapter, friendlyName, containerId);
    }

    private static bool HasEndpointName(CableEndpoint endpoint, string name) =>
        endpoint.FriendlyName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
        endpoint.FriendlyName.StartsWith(name + " (", StringComparison.OrdinalIgnoreCase);

    private static CableEndpoint[] GetBackendRenderCandidates(VirtualAudioBackend backend, IReadOnlyList<CableEndpoint> renders)
    {
        var scoped = renders.Where(endpoint => IdentifyBackend(endpoint.AdapterName) == backend);
        if (backend != VirtualAudioBackend.VbCable)
            return scoped.ToArray();

        // Pack 46 exposes a second render on the same adapter. Prefer a known
        // CABLE Input within its container, even if the auxiliary was renamed.
        // With no known primary, keep renamed candidates subject to the usual uniqueness checks.
        return scoped
            .Where(endpoint => !HasEndpointName(endpoint, "CABLE In 16ch"))
            .GroupBy(endpoint => endpoint.ContainerId)
            .SelectMany(group => group.Key.HasValue && group.Any(endpoint => HasEndpointName(endpoint, "CABLE Input"))
                ? group.Where(endpoint => HasEndpointName(endpoint, "CABLE Input"))
                : group)
            .ToArray();
    }

    private static DriverReadinessStatus ComputeBackendUnavailableStatus(
        VirtualAudioBackend backend,
        IReadOnlyList<CableEndpoint> renders)
    {
        var renderCandidates = GetBackendRenderCandidates(backend, renders);
        return renderCandidates.Any(device => device.State == DeviceState.Disabled)
            ? DriverReadinessStatus.Disabled
            : renderCandidates.Any(device => device.State is DeviceState.NotPresent or DeviceState.Unplugged)
                ? DriverReadinessStatus.RebootRequired
                : DriverReadinessStatus.NotInstalled;
    }

    private static (CableEndpoint? Input, CableEndpoint? Output) SelectBackendPair(
        VirtualAudioBackend backend,
        IReadOnlyList<CableEndpoint> renders,
        IReadOnlyList<CableEndpoint> captures)
    {
        var allInputs = GetBackendRenderCandidates(backend, renders);
        // Strictly scope capture endpoints to the same backend so devices sharing
        // the root container GUID (00000000-0000-0000-ffff-ffffffffffff) never cross-pair.
        var allOutputs = captures.Where(endpoint => IdentifyBackend(endpoint.AdapterName) == backend).ToArray();
        var candidates = new List<(CableEndpoint Input, CableEndpoint? Output)>();
        foreach (var input in allInputs.Where(endpoint => endpoint.State == DeviceState.Active))
        {
            CableEndpoint? output = null;
            if (input.ContainerId is { } containerId &&
                allInputs.Count(endpoint => endpoint.ContainerId == containerId) == 1)
            {
                var matches = allOutputs.Where(endpoint => endpoint.ContainerId == containerId).ToArray();
                if (matches.Length == 1) output = matches[0];
            }

            // Some releases of the driver lack container metadata. The adapter
            // identifies a pair only when both directions are unambiguous.
            if (output == null && allInputs.Length == 1 && allOutputs.Length == 1 &&
                (input.ContainerId == null || allOutputs[0].ContainerId == null))
            {
                output = allOutputs[0];
            }
            candidates.Add((input, output));
        }

        return candidates.Count == 0 ? (null, null) : candidates
            .OrderByDescending(candidate => candidate.Output?.State == DeviceState.Active)
            .ThenByDescending(candidate => candidate.Output?.State == DeviceState.Disabled)
            .ThenBy(candidate => candidate.Input.Id, StringComparer.Ordinal)
            .First();
    }

    private static int GetUnavailablePriority(DriverReadinessStatus status) => status switch
    {
        DriverReadinessStatus.Disabled => 3,
        DriverReadinessStatus.RebootRequired => 2,
        DriverReadinessStatus.NotInstalled => 1,
        _ => 0
    };

    private static (
        VirtualAudioBackend Backend,
        CableEndpoint? Input,
        CableEndpoint? Output,
        DriverReadinessStatus UnavailableStatus,
        VirtualAudioBackend FallbackBackend,
        CableEndpoint? FallbackInput,
        CableEndpoint? FallbackOutput)
        SelectPreferredEndpointsWithFallback(
            IReadOnlyList<CableEndpoint> renders,
            IReadOnlyList<CableEndpoint> captures,
            VirtualAudioDriverPreference preference)
    {
        if (preference == VirtualAudioDriverPreference.VbCable)
        {
            var vb = SelectBackendPair(VirtualAudioBackend.VbCable, renders, captures);
            var vbUnavailable = ComputeBackendUnavailableStatus(VirtualAudioBackend.VbCable, renders);
            return (vb.Input != null ? VirtualAudioBackend.VbCable : VirtualAudioBackend.None, vb.Input, vb.Output, vbUnavailable, VirtualAudioBackend.None, null, null);
        }

        if (preference == VirtualAudioDriverPreference.SteamStreamingMicrophone)
        {
            var steam = SelectBackendPair(VirtualAudioBackend.SteamStreamingMicrophone, renders, captures);
            var steamUnavailable = ComputeBackendUnavailableStatus(VirtualAudioBackend.SteamStreamingMicrophone, renders);
            return (steam.Input != null ? VirtualAudioBackend.SteamStreamingMicrophone : VirtualAudioBackend.None, steam.Input, steam.Output, steamUnavailable, VirtualAudioBackend.None, null, null);
        }

        var vbPair = SelectBackendPair(VirtualAudioBackend.VbCable, renders, captures);
        var steamPair = SelectBackendPair(VirtualAudioBackend.SteamStreamingMicrophone, renders, captures);
        bool vbComplete = vbPair.Input != null && vbPair.Output is { State: DeviceState.Active };
        bool steamComplete = steamPair.Input != null && steamPair.Output is { State: DeviceState.Active };

        if (vbComplete)
        {
            return (
                VirtualAudioBackend.VbCable,
                vbPair.Input,
                vbPair.Output,
                DriverReadinessStatus.NotInstalled,
                steamPair.Input != null ? VirtualAudioBackend.SteamStreamingMicrophone : VirtualAudioBackend.None,
                steamPair.Input,
                steamPair.Output);
        }

        if (steamComplete)
        {
            return (
                VirtualAudioBackend.SteamStreamingMicrophone,
                steamPair.Input,
                steamPair.Output,
                DriverReadinessStatus.NotInstalled,
                vbPair.Input != null ? VirtualAudioBackend.VbCable : VirtualAudioBackend.None,
                vbPair.Input,
                vbPair.Output);
        }

        if (vbPair.Input != null)
        {
            return (
                VirtualAudioBackend.VbCable,
                vbPair.Input,
                vbPair.Output,
                DriverReadinessStatus.NotInstalled,
                steamPair.Input != null ? VirtualAudioBackend.SteamStreamingMicrophone : VirtualAudioBackend.None,
                steamPair.Input,
                steamPair.Output);
        }

        if (steamPair.Input != null)
        {
            return (
                VirtualAudioBackend.SteamStreamingMicrophone,
                steamPair.Input,
                steamPair.Output,
                DriverReadinessStatus.NotInstalled,
                VirtualAudioBackend.None,
                null,
                null);
        }

        var vbUnavail = ComputeBackendUnavailableStatus(VirtualAudioBackend.VbCable, renders);
        var steamUnavail = ComputeBackendUnavailableStatus(VirtualAudioBackend.SteamStreamingMicrophone, renders);
        if (GetUnavailablePriority(steamUnavail) > GetUnavailablePriority(vbUnavail))
        {
            return (VirtualAudioBackend.SteamStreamingMicrophone, null, null, steamUnavail, VirtualAudioBackend.None, null, null);
        }
        return (
            vbUnavail == DriverReadinessStatus.NotInstalled ? VirtualAudioBackend.None : VirtualAudioBackend.VbCable,
            null,
            null,
            vbUnavail,
            VirtualAudioBackend.None,
            null,
            null);
    }

    internal static (
        VirtualAudioBackend Backend,
        CableEndpoint? Input,
        CableEndpoint? Output,
        DriverReadinessStatus UnavailableStatus)
        SelectPreferredEndpoints(
            IReadOnlyList<CableEndpoint> renders,
            IReadOnlyList<CableEndpoint> captures,
            VirtualAudioDriverPreference preference)
    {
        var result = SelectPreferredEndpointsWithFallback(renders, captures, preference);
        return (result.Backend, result.Input, result.Output, result.UnavailableStatus);
    }

    internal static (CableEndpoint? Input, CableEndpoint? Output) SelectCableEndpoints(
        IReadOnlyList<CableEndpoint> renders, IReadOnlyList<CableEndpoint> captures)
    {
        var selected = SelectPreferredEndpoints(renders, captures, VirtualAudioDriverPreference.Auto);
        return (selected.Input, selected.Output);
    }

    internal static (MMDevice? Input, MMDevice? Output) GetActiveCableEndpoints()
    {
        var resolution = ResolveEndpointsAsync().GetAwaiter().GetResult();
        if (resolution.Input is not { } render || resolution.Output is not { State: DeviceState.Active } capture)
            return (null, null);

        MMDevice? input = null;
        MMDevice? output = null;
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            input = enumerator.GetDevice(render.Id);
            output = enumerator.GetDevice(capture.Id);
            if (input.State == DeviceState.Active && output.State == DeviceState.Active &&
                resolution.Version == Volatile.Read(ref _endpointVersion))
                return (input, output);
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"Could not open virtual audio endpoint pair ({GetBackendDisplayName(resolution.Backend)}): {ex.Message}", "VirtualAudioAuditor");
        }

        output?.Dispose();
        input?.Dispose();
        if (resolution.Version == Volatile.Read(ref _endpointVersion)) InvalidateEndpoints();
        return (null, null);
    }

    public static MMDevice? GetCableInputDevice()
    {
        var (input, output) = GetActiveCableEndpoints();
        output?.Dispose();
        return input;
    }
}

/// <summary>
/// Holds output in silence until enough PCM bytes accumulate (~50ms) so WASAPI shared-mode
/// playback starts with a jitter cushion instead of underrunning on initial BLE intervals.
/// </summary>
internal sealed class PreRollWaveProvider : IWaveProvider
{
    private readonly BufferedWaveProvider _inner;
    private readonly int _preRollBytes;
    private readonly object _gateLock = new();
    private bool _released;
    private bool _dispatchAllowed;

    public PreRollWaveProvider(BufferedWaveProvider inner, int preRollBytes = 1600, bool dispatchAllowed = true)
    {
        _inner = inner;
        _preRollBytes = Math.Max(0, preRollBytes);
        _released = _preRollBytes == 0;
        _dispatchAllowed = dispatchAllowed;
    }

    public WaveFormat WaveFormat => _inner.WaveFormat;

    public bool IsReleased
    {
        get { lock (_gateLock) return _released; }
    }

    public void AllowDispatch()
    {
        lock (_gateLock) _dispatchAllowed = true;
    }

    public void ReleasePreRoll()
    {
        lock (_gateLock) _released = true;
    }

    public void Reset(bool dispatchAllowed = true)
    {
        lock (_gateLock)
        {
            _dispatchAllowed = dispatchAllowed;
            _inner.ClearBuffer();
            _released = _preRollBytes == 0;
        }
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        bool allowRead;
        lock (_gateLock)
        {
            if (!_released && _inner.BufferedBytes >= _preRollBytes)
            {
                _released = true;
            }
            allowRead = _dispatchAllowed && _released;
        }

        if (!allowRead)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        return _inner.Read(buffer, offset, count);
    }
}

public sealed class WasapiAudioPlayer : IDisposable
{
    private const int DefaultPreRollBytes = 1600; // 50ms at 16kHz 16-bit mono (32,000 bytes/sec)
    private const int MaxRecoveryAttempts = 2;

    private WasapiOut? _wasapiOut;
    private MMDevice? _ownedDevice;
    private Timer? _muteGuard;
    private bool _reportedSessionUnmute;
    private bool _reportedMuteGuardFailure;
    private BufferedWaveProvider? _waveProvider;
    private PreRollWaveProvider? _preRollProvider;
    private readonly WaveFormat _format = new(16000, 16, 1);
    private byte[] _sampleByteBuffer = new byte[4096];
    private readonly object _lock = new();
    private volatile bool _stopRequested;
    private volatile bool _disposed;
    private int _recoveryAttempts;
    private long _playbackGeneration;
    private bool _dispatchAllowed = true;
    internal long PlaybackGeneration => Volatile.Read(ref _playbackGeneration);

    internal Func<MMDevice?> ResolveDeviceForTest { get; set; } = VirtualAudioAuditor.GetCableInputDevice;

    public event Action<long, string>? PlaybackRecoveryFailed;

    public bool IsActive
    {
        get
        {
            lock (_lock)
            {
                return _wasapiOut != null && _wasapiOut.PlaybackState == PlaybackState.Playing;
            }
        }
    }

    public bool Start(MMDevice? device = null, bool waitForShortcut = false)
    {
        return StartInternal(device, resetRecoveryCount: true, waitForShortcut);
    }

    internal void AllowDispatch(long generation)
    {
        lock (_lock)
        {
            if (generation != PlaybackGeneration || _stopRequested || _disposed) return;
            _dispatchAllowed = true;
            _preRollProvider?.AllowDispatch();
        }
    }

    private bool StartInternal(MMDevice? device, bool resetRecoveryCount, bool waitForShortcut = false)
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (resetRecoveryCount)
            {
                Interlocked.Increment(ref _playbackGeneration);
                _stopRequested = false;
                _dispatchAllowed = !waitForShortcut;
                _recoveryAttempts = 0;
            }
            else if (_stopRequested)
            {
                return false;
            }

            bool ownsDevice = device == null;
            device ??= ResolveDeviceForTest();
            if (device == null)
            {
                AppLogger.Warn($"WasapiAudioPlayer.Start failed: active virtual audio playback and recording pair not found (preference={VirtualAudioAuditor.PreferredDriver})", "WasapiAudioPlayer");
                CleanupStreamLocked();
                return false;
            }

            if (_wasapiOut != null && _waveProvider != null && _wasapiOut.PlaybackState == PlaybackState.Playing)
            {
                if (ownsDevice) device.Dispose();
                _preRollProvider?.Reset(_dispatchAllowed);
                return true;
            }

            CleanupStreamLocked();
            if (ownsDevice) _ownedDevice = device;

            WaveFormat? mixFormat = null;
            try { mixFormat = device.AudioClient.MixFormat; } catch { }

            try
            {
                var wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 20);
                var waveProvider = new BufferedWaveProvider(_format)
                {
                    // Keep extra headroom for focus and shortcut dispatch. The read
                    // provider still releases playback at its usual pre-roll threshold.
                    BufferDuration = TimeSpan.FromMilliseconds(_dispatchAllowed ? 500 : 750),
                    DiscardOnBufferOverflow = true
                };
                var preRollProvider = new PreRollWaveProvider(waveProvider, DefaultPreRollBytes, _dispatchAllowed);

                VbCableLoopbackProbe.BeginVoicePlayback();
                _wasapiOut = wasapiOut;
                wasapiOut.PlaybackStopped += OnPlaybackStopped;
                wasapiOut.Init(preRollProvider);
                wasapiOut.Play();

                _waveProvider = waveProvider;
                _preRollProvider = preRollProvider;
                _muteGuard = new Timer(_ => CheckPlaybackSessionMute(wasapiOut, device), null, 0, 50);
                AppLogger.Info($"WasapiAudioPlayer started playback to {device.FriendlyName} (Source: 16kHz 16-bit Mono, Native: {VirtualAudioAuditor.DescribeMixFormat(mixFormat)})", "WasapiAudioPlayer");
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Error($"WasapiAudioPlayer failed to initialize WASAPI stream (HResult=0x{ex.HResult:X8}, MixFormat={VirtualAudioAuditor.DescribeMixFormat(mixFormat)})", ex, "WasapiAudioPlayer");
                CleanupStreamLocked();
                return false;
            }
        }
    }

    private void CheckPlaybackSessionMute(WasapiOut playback, MMDevice device)
    {
        lock (_lock)
        {
            if (_stopRequested || _disposed || !ReferenceEquals(playback, _wasapiOut) ||
                playback.PlaybackState != PlaybackState.Playing)
            {
                return;
            }

            try
            {
                // WasapiOut uses the process-specific default session on this render endpoint.
                var volume = device.AudioSessionManager.SimpleAudioVolume;
                if (!volume.Mute) return;
                volume.Mute = false;
                if (!_reportedSessionUnmute)
                {
                    _reportedSessionUnmute = true;
                    AppLogger.Info($"Unmuted Remote Buddy's {device.FriendlyName} playback session", "WasapiAudioPlayer");
                }
            }
            catch (Exception ex)
            {
                if (!_reportedMuteGuardFailure)
                {
                    _reportedMuteGuardFailure = true;
                    AppLogger.Debug($"{device.FriendlyName} session mute check failed (HResult=0x{ex.HResult:X8}): {ex.Message}", "WasapiAudioPlayer");
                }
            }
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_stopRequested || _disposed) return;

        bool shouldRecover;
        long generation;
        lock (_lock)
        {
            if (_stopRequested || _disposed || !ReferenceEquals(sender, _wasapiOut)) return;
            generation = PlaybackGeneration;
            if (_recoveryAttempts >= MaxRecoveryAttempts)
            {
                shouldRecover = false;
            }
            else
            {
                _recoveryAttempts++;
                shouldRecover = true;
            }
        }

        if (e.Exception != null)
        {
            AppLogger.Warn($"WASAPI playback stopped unexpectedly (HResult=0x{e.Exception.HResult:X8}): {e.Exception.Message}", "WasapiAudioPlayer");
        }
        else
        {
            AppLogger.Warn("WASAPI playback stopped unexpectedly without exception", "WasapiAudioPlayer");
        }

        // Recover off the playback callback thread to avoid Dispose() self-join deadlocks.
        _ = Task.Run(() => RunRecoveryAttempt(generation, sender, shouldRecover));
    }

    internal void RunRecoveryAttempt(long generation, object? stoppedPlayback, bool shouldRecover = true)
    {
        string reason;
        lock (_lock)
        {
            if (_disposed || _stopRequested || generation != PlaybackGeneration ||
                !ReferenceEquals(stoppedPlayback, _wasapiOut)) return;

            if (shouldRecover)
            {
                VirtualAudioAuditor.ResetDeviceCache();
                AppLogger.Info("Attempting automatic WASAPI stream recovery...", "WasapiAudioPlayer");
                if (StartInternal(device: null, resetRecoveryCount: false)) return;
                reason = AppLocalization.Get("Platform_Audio_AutoRecoverFailed");
            }
            else
            {
                reason = AppLocalization.Get("Platform_Audio_RetriesExhausted");
            }
        }

        // The caller also validates the generation against its current voice session.
        if (!_disposed && !_stopRequested && generation == PlaybackGeneration)
            PlaybackRecoveryFailed?.Invoke(generation, reason);
    }

    internal bool TryWriteSamples(long generation, ReadOnlySpan<short> samples)
    {
        lock (_lock)
        {
            if (generation != PlaybackGeneration || _disposed) return false;
            if (samples.IsEmpty || _waveProvider == null) return true;

            int byteCount = samples.Length * 2;
            if (_sampleByteBuffer.Length < byteCount)
            {
                Array.Resize(ref _sampleByteBuffer, Math.Max(byteCount, _sampleByteBuffer.Length * 2));
            }

            MemoryMarshal.AsBytes(samples).CopyTo(_sampleByteBuffer);
            _waveProvider.AddSamples(_sampleByteBuffer, 0, byteCount);
            return true;
        }
    }

    public Task DrainAsync(int maxTimeoutMs = 450, CancellationToken ct = default) =>
        DrainAsync(PlaybackGeneration, maxTimeoutMs, ct);

    internal async Task DrainAsync(long generation, int maxTimeoutMs, CancellationToken ct)
    {
        lock (_lock)
        {
            if (generation != PlaybackGeneration || ct.IsCancellationRequested || !_dispatchAllowed) return;
            _preRollProvider?.ReleasePreRoll();
        }

        int timeoutMs = Math.Max(maxTimeoutMs, 20);
        var sw = Stopwatch.StartNew();

        while (sw.ElapsedMilliseconds < timeoutMs && !ct.IsCancellationRequested)
        {
            int bytesLeft;
            bool playing;
            lock (_lock)
            {
                if (generation != PlaybackGeneration) return;
                playing = _wasapiOut != null && _wasapiOut.PlaybackState == PlaybackState.Playing;
                bytesLeft = _waveProvider?.BufferedBytes ?? 0;
            }

            if (!playing) return;
            if (bytesLeft == 0) break;

            int remaining = timeoutMs - (int)sw.ElapsedMilliseconds;
            if (remaining <= 0) break;

            try
            {
                await Task.Delay(Math.Min(12, remaining), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        bool stillPlaying;
        lock (_lock)
        {
            stillPlaying = generation == PlaybackGeneration &&
                _wasapiOut != null && _wasapiOut.PlaybackState == PlaybackState.Playing;
        }
        if (stillPlaying && !ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(45, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }
    }

    public void Stop() => StopInternal(resetRecoveryCount: true);

    private void StopInternal(bool resetRecoveryCount)
    {
        _stopRequested = true;
        lock (_lock)
        {
            Interlocked.Increment(ref _playbackGeneration);
            _stopRequested = true;
            if (resetRecoveryCount)
            {
                _recoveryAttempts = 0;
            }
            CleanupStreamLocked();
        }
    }

    private void CleanupStreamLocked()
    {
        _muteGuard?.Dispose();
        _muteGuard = null;
        _reportedSessionUnmute = false;
        _reportedMuteGuardFailure = false;
        if (_wasapiOut != null)
        {
            var playback = _wasapiOut;
            _wasapiOut = null;
            playback.PlaybackStopped -= OnPlaybackStopped;
            try { playback.Stop(); }
            catch { }
            try { playback.Dispose(); }
            finally { VbCableLoopbackProbe.EndVoicePlayback(); }
        }
        _ownedDevice?.Dispose();
        _ownedDevice = null;
        _waveProvider = null;
        _preRollProvider = null;
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
