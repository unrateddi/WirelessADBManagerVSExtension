using AdvancedSharpAdbClient.Models;
using Makaretu.Dns;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using WirelessADBManagerVSExtension.Models;
using WirelessADBManagerVSExtension.Utils;

namespace WirelessADBManagerVSExtension.Services;

public sealed class WirelessAdbManagerService(AdbService _adbService) : IDisposable
{
    #region Constants

    const string ConnectService = "_adb-tls-connect._tcp.local.";
    const string PairingService = "_adb-tls-pairing._tcp.local.";
    const int PairingKeySize = 5;
    const int PasswordKeySize = 12;
    const int AdbOperationTimeoutSeconds = 10;

    // While the tool window is visible, nearby devices are asked to re-announce themselves this often.
    internal static readonly TimeSpan RequeryInterval = TimeSpan.FromSeconds(15);
    // A pairing-code offer is trusted this long after its last announcement. Longer than two
    // re-query rounds so a phone that's still showing its pairing code never flickers out.
    internal static readonly TimeSpan PairingFreshnessWindow = TimeSpan.FromSeconds(40);
    // A device that hasn't answered for this long (about three re-query rounds) is shown as offline.
    internal static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(50);
    // Repeated announcements of the same QR pairing session (mDNS announces several times) must not
    // start new pairing attempts; a rescan opens a new session on a new port.
    internal static readonly TimeSpan QrRetryAfter = TimeSpan.FromSeconds(60);
    // After pairing, how long to wait for the connect service to show up before giving up.
    internal static readonly TimeSpan PendingAutoConnectTimeout = TimeSpan.FromSeconds(20);
    static readonly TimeSpan TrackDevicesRetryDelay = TimeSpan.FromSeconds(3);

    #endregion

    #region Fields

    readonly AdbService _adbService = _adbService;
    readonly Dictionary<string, DiscoveredDevice> _devices = [];
    readonly object _devicesLock = new();
    readonly string _pairingKey = $"ADB_WIFI_{KeyGenerator.GetUniqueKey(PairingKeySize)}";
    readonly string _password = KeyGenerator.GetUniqueKey(PasswordKeySize);
    internal string QrData => $"WIFI:T:ADB;S:{_pairingKey};P:{_password};;";

    // VS-lifetime passive mDNS listener — started once, runs until VS closes.
    private MulticastService? _multicast;
    private ServiceDiscovery? _sd;
    private readonly object _listenerLock = new();
    private bool _listenerStarted;

    // Per-session subscriber channels — one per running discovery session.
    private readonly List<ChannelWriter<DiscoveryEvent>> _subscribers = [];
    private readonly object _subscribersLock = new();

    // mDNS adb serials ("adb-XYZ._adb-tls-connect._tcp") already resolved to an address, and models
    // already read per adb serial, so device-list updates don't repeat slow lookups.
    private readonly Dictionary<string, (string Ip, int Port)> _resolvedMdnsSerials = [];
    private readonly Dictionary<string, string> _modelsBySerial = [];
    private readonly object _lookupCacheLock = new();

    #endregion

    #region Discovery session

    private abstract record DiscoveryEvent;
    private sealed record ServiceAnnouncedEvent(DiscoveredService Service) : DiscoveryEvent;
    private sealed record ServiceGoodbyeEvent(string InstanceId) : DiscoveryEvent;
    private sealed record AdbSnapshotEvent(
        IReadOnlyList<WirelessTransport> Wireless,
        IReadOnlyList<DeviceInfo> UsbDevices,
        IReadOnlySet<string> PresentUsbSerials) : DiscoveryEvent;
    private sealed record TickEvent : DiscoveryEvent;

    private sealed record WirelessTransport(string Serial, string Ip, int Port, DeviceState State, bool IsMdnsSerial, string? Model);

    /// <summary>
    /// Runs one discovery session until <paramref name="cancellationToken"/> is cancelled (the tool
    /// window is hidden or closed). Starts from a clean slate, so each session shows the current
    /// picture. All device state changes — mDNS announcements, adb's device list, periodic
    /// re-checks — are processed one at a time on this single stream.
    /// </summary>
    internal async IAsyncEnumerable<DiscoveryUpdate> RunDiscoveryAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        lock (_devicesLock)
            _devices.Clear();

        StartListenerIfNeeded();

        var sessionChannel = Channel.CreateUnbounded<DiscoveryEvent>(
            new UnboundedChannelOptions { SingleWriter = false, SingleReader = true });

        lock (_subscribersLock)
            _subscribers.Add(sessionChannel.Writer);

        using var producersCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var trackTask = Task.Run(() => ProduceAdbSnapshotsAsync(sessionChannel.Writer, producersCts.Token), CancellationToken.None);
        var tickTask = Task.Run(() => ProduceTicksAsync(sessionChannel.Writer, producersCts.Token), CancellationToken.None);

        try
        {
            // Ask nearby devices to announce themselves now; answers arrive through the listener.
            QueryAllServices();

            await foreach (var discoveryEvent in sessionChannel.Reader.ReadAllAsync(cancellationToken))
            {
                switch (discoveryEvent)
                {
                    case ServiceAnnouncedEvent { Service: var service }:
                        await foreach (var info in HandleAnnouncementAsync(service, cancellationToken))
                            yield return new DeviceUpdate(info);
                        break;

                    case ServiceGoodbyeEvent { InstanceId: var instanceId }:
                        if (HandleConnectServiceGoodbye(instanceId) is { } goodbyeInfo)
                            yield return new DeviceUpdate(goodbyeInfo);
                        break;

                    case AdbSnapshotEvent snapshot:
                        yield return new UsbDevicesUpdate(snapshot.UsbDevices, snapshot.PresentUsbSerials);
                        foreach (var info in ApplyAdbSnapshot(snapshot.Wireless))
                            yield return new DeviceUpdate(info);
                        break;

                    case TickEvent:
                        QueryAllServices();
                        foreach (var info in Reevaluate(DateTime.UtcNow))
                            yield return new DeviceUpdate(info);
                        break;
                }
            }
        }
        finally
        {
            lock (_subscribersLock)
                _subscribers.Remove(sessionChannel.Writer);
            sessionChannel.Writer.TryComplete();
            await producersCts.CancelAsync();
            try { await Task.WhenAll(trackTask, tickTask); }
            catch { /* producers end on cancellation; nothing left to report */ }
        }
    }

    private async Task ProduceTicksAsync(ChannelWriter<DiscoveryEvent> writer, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RequeryInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                writer.TryWrite(new TickEvent());
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Streams adb's device list (host:track-devices). Each snapshot feeds both the USB rows and the
    /// wireless rows, so connections made or lost outside this window (adb's own mDNS auto-connect,
    /// a terminal, the phone going away) show up in the list.
    /// </summary>
    private async Task ProduceAdbSnapshotsAsync(ChannelWriter<DiscoveryEvent> writer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await foreach (var snapshot in _adbService.TrackDevicesAsync(cancellationToken))
                    writer.TryWrite(await BuildSnapshotEventAsync(snapshot, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Tracking adb devices failed: {ex.Message}");
            }

            try { await Task.Delay(TrackDevicesRetryDelay, cancellationToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<AdbSnapshotEvent> BuildSnapshotEventAsync(IReadOnlyList<DeviceData> snapshot, CancellationToken cancellationToken)
    {
        var usbAll = snapshot.Where(IsUsbDevice).ToList();
        var usbOnline = usbAll.Where(d => d.State == DeviceState.Online).ToList();

        var usbDevices = await Task.WhenAll(usbOnline.Select(d => BuildUsbDeviceInfoAsync(d, snapshot, cancellationToken)));

        var wireless = new List<WirelessTransport>();
        foreach (var device in snapshot.Where(d => !IsUsbDevice(d)))
        {
            var transport = await ToWirelessTransportAsync(device, cancellationToken);
            if (transport is not null)
                wireless.Add(transport);
        }

        return new AdbSnapshotEvent(
            wireless,
            usbDevices,
            usbAll.Select(d => d.Serial).ToHashSet(StringComparer.Ordinal));
    }

    private async Task<DeviceInfo> BuildUsbDeviceInfoAsync(DeviceData device, IReadOnlyList<DeviceData> snapshot, CancellationToken cancellationToken)
    {
        var modelTask = GetModelCachedAsync(device.Serial, cancellationToken);
        var port = await _adbService.GetWirelessAdbPortAsync(device.Serial, cancellationToken);
        var wifiIp = port > 0 ? await _adbService.GetWifiIpAsync(device.Serial, cancellationToken) : null;
        var model = await modelTask;

        var wirelessSerial = wifiIp is null ? null : $"{wifiIp}:{port}";
        return new DeviceInfo
        {
            Model = model ?? DeviceInfo.ModelPlaceholder,
            Ip = device.Serial, // USB devices have no IP — use serial as unique key in the list
            UsbSerial = device.Serial,
            AdbSerial = device.Serial,
            WirelessAdbPort = Math.Max(port, 0),
            WifiIp = wifiIp,
            IsWirelessConnected = wirelessSerial is not null
                && snapshot.Any(d => d.Serial == wirelessSerial && d.State == DeviceState.Online),
            IsWirelessAdbEnabled = port > 0,
            State = DeviceStates.UsbTcpip
        };
    }

    private async Task<WirelessTransport?> ToWirelessTransportAsync(DeviceData device, CancellationToken cancellationToken)
    {
        string ip;
        int port;
        bool isMdns;

        if (TryParseIpAndPortFromSerial(device.Serial, out var parsed))
        {
            (ip, port, isMdns) = (parsed.Ip, parsed.Port, false);
        }
        else if (device.Serial.Contains("._adb-tls-connect", StringComparison.Ordinal))
        {
            var resolved = await ResolveMdnsSerialCachedAsync(device.Serial, cancellationToken);
            if (resolved is null)
                return null;
            (ip, port, isMdns) = (resolved.Value.Ip, resolved.Value.Port, true);
        }
        else
        {
            return null; // emulators and anything else that isn't a network device
        }

        var model = device.State == DeviceState.Online
            ? await GetModelCachedAsync(device.Serial, cancellationToken)
            : null;

        return new WirelessTransport(device.Serial, ip, port, device.State, isMdns, model);
    }

    private async Task<string?> GetModelCachedAsync(string serial, CancellationToken cancellationToken)
    {
        lock (_lookupCacheLock)
            if (_modelsBySerial.TryGetValue(serial, out var known))
                return known;

        // getprop gives the marketing model exactly ("LMU-LX9"); adb's "model:" field replaces
        // punctuation with underscores ("LMU_LX9"), so it's only a fallback.
        var model = await _adbService.GetModelAsync(serial, cancellationToken);
        if (!string.IsNullOrEmpty(model))
            lock (_lookupCacheLock)
                _modelsBySerial[serial] = model;
        return model;
    }

    private async Task<(string Ip, int Port)?> ResolveMdnsSerialCachedAsync(string serial, CancellationToken cancellationToken)
    {
        lock (_lookupCacheLock)
            if (_resolvedMdnsSerials.TryGetValue(serial, out var known))
                return known;

        // A device already discovered through its connect service needs no network query.
        var guid = AdbKnownHosts.GuidFromConnectServiceInstance(serial);
        lock (_devicesLock)
        {
            var match = _devices.Values.FirstOrDefault(d =>
                guid is not null && AdbKnownHosts.GuidFromConnectServiceInstance(d.ConnectServiceId) == guid);
            if (match is not null && match.ConnectPort > 0)
                return (match.Ip, match.ConnectPort);
        }

        var resolved = await TryResolveMdnsSerialAsync(serial, cancellationToken);
        if (resolved is not null)
            lock (_lookupCacheLock)
                _resolvedMdnsSerials[serial] = resolved.Value;
        return resolved;
    }

    #endregion

    #region Passive mDNS listener

    private void StartListenerIfNeeded()
    {
        if (_listenerStarted) return;

        lock (_listenerLock)
        {
            if (_listenerStarted) return;

            _multicast = new MulticastService();
            _sd = new ServiceDiscovery(_multicast);

            _sd.ServiceInstanceDiscovered += OnServiceInstanceDiscovered;
            _sd.ServiceInstanceShutdown += OnServiceInstanceShutdown;

            _multicast.Start();
            _listenerStarted = true;
        }
    }

    private void QueryAllServices()
    {
        _sd?.QueryServiceInstances(new DomainName("_adb-tls-connect._tcp"));
        _sd?.QueryServiceInstances(new DomainName("_adb-tls-pairing._tcp"));
    }

    private void QueryConnectServices() =>
        _sd?.QueryServiceInstances(new DomainName("_adb-tls-connect._tcp"));

    private void OnServiceInstanceDiscovered(object? sender, ServiceInstanceDiscoveryEventArgs e)
    {
        // The event message should contain SRV + A records in Answers or AdditionalRecords.
        var allRecords = e.Message.Answers.Concat(e.Message.AdditionalRecords);

        var srv = allRecords.OfType<SRVRecord>()
            .FirstOrDefault(r => r.Name == e.ServiceInstanceName);
        if (srv is null) return;

        var aRecord = allRecords.OfType<ARecord>()
            .FirstOrDefault(r => r.Name == srv.Target);
        if (aRecord is null) return;

        // IPv4 only — mirrors the original IsIPv4Address filter.
        if (aRecord.Address.AddressFamily != AddressFamily.InterNetwork) return;

        var ip = aRecord.Address.ToString();
        var port = srv.Port;
        var serviceType = InstanceNameToTypeString(e.ServiceInstanceName);

        if (string.IsNullOrEmpty(serviceType)) return;

        Broadcast(new ServiceAnnouncedEvent(new DiscoveredService(ip, port, serviceType)));
    }

    private void OnServiceInstanceShutdown(object? sender, ServiceInstanceShutdownEventArgs e)
    {
        var instanceId = InstanceNameToTypeString(e.ServiceInstanceName);

        // Pairing-service shutdown notifications are unreliable (phones fire them routinely even while
        // still offering pairing), so pairing offers simply expire (PairingFreshnessWindow). A
        // connect-service shutdown means Wireless debugging went away: the device is shown as offline.
        if (ClassifyServiceType(instanceId) == ServiceClass.Connect)
            Broadcast(new ServiceGoodbyeEvent(instanceId));
    }

    private void Broadcast(DiscoveryEvent discoveryEvent)
    {
        lock (_subscribersLock)
            foreach (var writer in _subscribers)
                writer.TryWrite(discoveryEvent);
    }

    // Converts a fully-qualified mDNS instance name DomainName to the string format used
    // internally (e.g. "ADB_WIFI_XYZ._adb-tls-pairing._tcp.local." with trailing dot).
    // DomainName.ToString() includes the trailing dot on most Makaretu versions; we ensure it.
    private static string InstanceNameToTypeString(DomainName instanceName)
    {
        var s = instanceName.ToString();
        return s.EndsWith('.') ? s : s + ".";
    }

    #endregion

    #region State

    /// <summary>
    /// The single place that decides what a wireless row shows. Explicit outcomes (connected, a
    /// failed connect, pairing succeeded) are stored as facts on the device, so later mDNS
    /// re-announcements can't turn an actionable row back into a dead one.
    /// </summary>
    /// <param name="knownHost">Whether adb's paired-devices list contains this device (null: unknown).</param>
    internal static DeviceStates ResolveState(DiscoveredDevice device, DateTime nowUtc, bool? knownHost)
    {
        if (device.IsConnected) return DeviceStates.Connected;
        if (device.IsOffline) return DeviceStates.Offline;
        if (device.PendingAutoConnect) return DeviceStates.Connecting;
        if (nowUtc - device.LastManualPairingSeenUtc < PairingFreshnessWindow) return DeviceStates.ManualPair;
        if (!IsPaired(device, knownHost)) return DeviceStates.NotPaired;
        return device.LastConnectFailed ? DeviceStates.ConnectionFailed : DeviceStates.Disconnected;
    }

    /// <summary>
    /// A device counts as paired if it paired or connected during this session, or if it advertises a
    /// connect service and adb's paired-devices list doesn't rule it out. When that list can't be read,
    /// the device is given the benefit of the doubt: a failed Connect explains itself, whereas a
    /// disabled button on a paired phone would leave the user stuck.
    /// </summary>
    internal static bool IsPaired(DiscoveredDevice device, bool? knownHost) =>
        device.IsPaired || (device.ConnectServiceId is not null && knownHost != false);

    private DeviceInfo Report(DiscoveredDevice device, string? failureReason = null, string? failedOperation = null, DateTime? nowUtc = null) =>
        Report(device, ResolveState(device, nowUtc ?? DateTime.UtcNow, AdbKnownHosts.IsKnown(device.ConnectServiceId)), failureReason, failedOperation);

    private DeviceInfo Report(DiscoveredDevice device, DeviceStates state, string? failureReason = null, string? failedOperation = null)
    {
        DeviceInfo info;
        lock (_devicesLock)
        {
            device.LastReportedState = state;
            info = new DeviceInfo
            {
                Model = device.Model,
                Ip = device.Ip,
                AdbSerial = device.AdbSerial,
                IsConnected = device.IsConnected,
                IsPaired = IsPaired(device, AdbKnownHosts.IsKnown(device.ConnectServiceId)),
                // A device reached through classic "adb tcpip" mode has wireless ADB on by definition,
                // so disconnecting it offers to turn that off as well.
                IsWirelessAdbEnabled = device.IsTcpIpOnly,
                FailureReason = failureReason,
                FailedOperation = failedOperation,
                State = state
            };
        }
        return info;
    }

    // Reports the device only if what the row shows would change (or the caller says it must).
    private DeviceInfo? ReportIfChanged(DiscoveredDevice device, bool force = false, DateTime? nowUtc = null)
    {
        var state = ResolveState(device, nowUtc ?? DateTime.UtcNow, AdbKnownHosts.IsKnown(device.ConnectServiceId));
        return force || state != device.LastReportedState ? Report(device, state) : null;
    }

    #endregion

    #region Discovery pipeline

    private async IAsyncEnumerable<DeviceInfo> HandleAnnouncementAsync(
        DiscoveredService service,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var serviceClass = ClassifyServiceType(service.ServiceType);
        if (serviceClass == ServiceClass.Unknown)
            yield break;

        DiscoveredDevice? cached;
        var wasOffline = false;
        lock (_devicesLock)
        {
            _devices.TryGetValue(service.Ip, out cached);
            if (cached is not null)
            {
                cached.LastSeenUtc = service.AnnouncementTimeUtc;
                wasOffline = cached.IsOffline;
                cached.IsOffline = false; // seen again
            }
        }

        switch (serviceClass)
        {
            case ServiceClass.QrPairing:
                await foreach (var info in HandleQrPairingServiceAsync(cached, service, wasOffline, cancellationToken))
                    yield return info;
                break;

            case ServiceClass.Connect:
                await foreach (var info in HandleConnectServiceAsync(cached, service, wasOffline, cancellationToken))
                    yield return info;
                break;

            case ServiceClass.ManualPairing:
                if (HandleManualPairingService(cached, service, wasOffline) is { } pairInfo)
                    yield return pairInfo;
                break;
        }
    }

    private async IAsyncEnumerable<DeviceInfo> HandleQrPairingServiceAsync(
        DiscoveredDevice? cached,
        DiscoveredService service,
        bool wasOffline,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var now = service.AnnouncementTimeUtc;
        bool isRepeat;
        lock (_devicesLock)
        {
            if (cached is null)
            {
                cached = new DiscoveredDevice(service.Ip) { LastSeenUtc = now };
                _devices[service.Ip] = cached;
            }
            cached.PairingPort = service.Port;
            cached.PairingServiceId = service.ServiceType;

            // mDNS announces the same QR session several times; only the first starts an attempt.
            isRepeat = cached.LastQrAttemptPort == service.Port && now - cached.LastQrAttemptUtc < QrRetryAfter;
            if (!isRepeat && !cached.IsConnected)
            {
                cached.LastQrAttemptPort = service.Port;
                cached.LastQrAttemptUtc = now;
            }
        }

        if (cached.IsConnected || isRepeat)
        {
            if (wasOffline && ReportIfChanged(cached, force: true) is { } refreshed)
                yield return refreshed;
            yield break;
        }

        yield return Report(cached, DeviceStates.Pairing);

        var pairResult = await PairWithTimeoutHandlingAsync(cached.Ip, cached.PairingPort, _password, cancellationToken);

        if (!pairResult.Success)
        {
            // Our own QR pairing service showed up, so the phone did scan this window's code and the
            // failure is ours to explain. The row then goes back to whatever the device's facts say
            // (normally Not Paired: the user can scan again, or use a pairing code).
            yield return Report(cached, BuildQrPairingFailureMessage(pairResult.Message), "Pairing");
            yield break;
        }

        lock (_devicesLock)
        {
            cached.IsPaired = true;
            cached.LastConnectFailed = false;
        }

        if (cached.ConnectPort <= 0)
        {
            // Pairing doesn't need the connect port, but connecting does: connect as soon as the
            // phone's connect service is seen (HandleConnectServiceAsync), and ask for it now.
            lock (_devicesLock)
            {
                cached.PendingAutoConnect = true;
                cached.PendingAutoConnectSinceUtc = DateTime.UtcNow;
            }
            QueryConnectServices();
            yield return Report(cached);
            yield break;
        }

        yield return Report(cached, DeviceStates.Connecting);
        yield return await ConnectAndReportAsync(cached, cached.ConnectPort, cancellationToken);
    }

    private async IAsyncEnumerable<DeviceInfo> HandleConnectServiceAsync(
        DiscoveredDevice? cached,
        DiscoveredService service,
        bool wasOffline,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var isNew = false;
        lock (_devicesLock)
        {
            if (cached is null)
            {
                cached = new DiscoveredDevice(service.Ip) { LastSeenUtc = service.AnnouncementTimeUtc };
                _devices[service.Ip] = cached;
                isNew = true;
            }
            cached.ConnectPort = service.Port;
            cached.ConnectServiceId = service.ServiceType;
            cached.IsTcpIpOnly = false;
        }

        // The phone keeps re-announcing its connect service; while connected that carries no news.
        if (cached.IsConnected)
            yield break;

        if (cached.PendingAutoConnect && cached.IsPaired)
        {
            yield return await ConnectAndReportAsync(cached, cached.ConnectPort, cancellationToken);
            yield break;
        }

        if (ReportIfChanged(cached, force: isNew || wasOffline) is { } info)
            yield return info;
    }

    private DeviceInfo? HandleManualPairingService(DiscoveredDevice? cached, DiscoveredService service, bool wasOffline)
    {
        var isNew = false;
        lock (_devicesLock)
        {
            if (cached is null)
            {
                cached = new DiscoveredDevice(service.Ip) { LastSeenUtc = service.AnnouncementTimeUtc };
                _devices[service.Ip] = cached;
                isNew = true;
            }
            cached.PairingPort = service.Port;
            cached.PairingServiceId = service.ServiceType;
            cached.LastManualPairingSeenUtc = service.AnnouncementTimeUtc;
        }

        if (cached.IsConnected)
            return null;

        return ReportIfChanged(cached, force: isNew || wasOffline);
    }

    private DeviceInfo? HandleConnectServiceGoodbye(string instanceId)
    {
        DiscoveredDevice? cached;
        lock (_devicesLock)
        {
            cached = _devices.Values.FirstOrDefault(d => d.ConnectServiceId == instanceId);
            if (cached is null)
                return null;
            // Recorded even while connected: if adb's connection drops next, the row reads Offline.
            cached.IsOffline = true;
        }
        return cached.IsConnected ? null : ReportIfChanged(cached);
    }

    /// <summary>Brings the wireless rows in line with adb's own list of connections.</summary>
    private List<DeviceInfo> ApplyAdbSnapshot(IReadOnlyList<WirelessTransport> transports)
    {
        var changed = new List<DiscoveredDevice>();
        lock (_devicesLock)
        {
            foreach (var group in transports.GroupBy(t => t.Ip))
            {
                // One phone can have several entries (mDNS and IP:Port); any online one counts.
                var best = group.FirstOrDefault(t => t.State == DeviceState.Online) ?? group.First();
                var isNew = !_devices.TryGetValue(group.Key, out var cached);
                if (isNew)
                {
                    cached = new DiscoveredDevice(group.Key) { ConnectPort = best.Port, IsTcpIpOnly = !best.IsMdnsSerial, IsPaired = true };
                    _devices[group.Key] = cached;
                }

                switch (best.State)
                {
                    case DeviceState.Online:
                        if (!cached!.IsConnected || isNew)
                        {
                            cached.IsOffline = false;
                            cached.IsConnected = true;
                            cached.IsPaired = true;
                            cached.LastConnectFailed = false;
                            cached.PendingAutoConnect = false;
                            changed.Add(cached);
                        }
                        cached.AdbSerial = best.Serial;
                        if (best.Model is not null) cached.Model = best.Model;
                        break;

                    case DeviceState.Offline:
                        // adb keeps a dead connection listed as offline until it's disconnected.
                        if (cached!.IsConnected || isNew || !cached.IsOffline)
                        {
                            cached.IsConnected = false;
                            cached.IsOffline = true;
                            cached.AdbSerial = best.Serial;
                            changed.Add(cached);
                        }
                        break;

                    default:
                        // unauthorized / authorizing / connecting: in progress, nothing to show yet.
                        if (isNew) _devices.Remove(group.Key);
                        break;
                }
            }

            // Connections that disappeared from adb's list (disconnected here, in a terminal, or by the phone).
            var listedIps = transports.Select(t => t.Ip).ToHashSet(StringComparer.Ordinal);
            foreach (var cached in _devices.Values.Where(d => d.IsConnected && !listedIps.Contains(d.Ip)))
            {
                cached.IsConnected = false;
                cached.AdbSerial = null;
                changed.Add(cached);
            }
        }

        return changed.Distinct().Select(d => Report(d)).ToList();
    }

    /// <summary>Periodic re-check while the window is visible: expire stale offers and silent devices.</summary>
    private List<DeviceInfo> Reevaluate(DateTime nowUtc)
    {
        var updates = new List<DeviceInfo>();
        List<DiscoveredDevice> devices;
        lock (_devicesLock)
            devices = [.. _devices.Values];

        foreach (var device in devices)
        {
            string? failure = null;
            lock (_devicesLock)
            {
                if (device.IsConnected)
                    continue;

                if (device.PendingAutoConnect && nowUtc - device.PendingAutoConnectSinceUtc > PendingAutoConnectTimeout)
                {
                    device.PendingAutoConnect = false;
                    device.LastConnectFailed = true;
                    failure = "Paired successfully, but the device's connection service didn't show up. Make sure Wireless debugging is still on, then click Connect.";
                }

                // Only mDNS-discovered devices are expected to keep answering queries.
                if (!device.IsOffline && !device.IsTcpIpOnly && device.LastSeenUtc != default && nowUtc - device.LastSeenUtc > OfflineAfter)
                    device.IsOffline = true;
            }

            if (failure is not null)
                updates.Add(Report(device, failure, "Connection", nowUtc));
            else if (ReportIfChanged(device, nowUtc: nowUtc) is { } info)
                updates.Add(info);
        }

        return updates;
    }

    #endregion

    #region User actions

    internal async Task<DeviceInfo> ConnectDeviceAsync(DeviceInfo deviceInfo, CancellationToken cancellationToken)
    {
        DiscoveredDevice? cached;
        lock (_devicesLock) { _devices.TryGetValue(deviceInfo.Ip, out cached); }

        if (cached is null)
        {
            return new DeviceInfo
            {
                Model = deviceInfo.Model,
                Ip = deviceInfo.Ip,
                AdbSerial = deviceInfo.AdbSerial,
                FailureReason = "This device is no longer known in this session. It will reappear once it's discovered again.",
                FailedOperation = "Connection",
                State = DeviceStates.Offline
            };
        }

        if (cached.ConnectPort <= 0)
        {
            lock (_devicesLock) { cached.LastConnectFailed = true; }
            QueryConnectServices();
            return Report(cached, "The device's connection port isn't known yet. Make sure Wireless debugging is on, wait a few seconds, then try again.", "Connection");
        }

        return await ConnectAndReportAsync(cached, cached.ConnectPort, cancellationToken);
    }

    /// <param name="turnedOffWirelessAdb">The user just turned wireless ADB off on the device, so a classic
    /// tcpip-only device can't be reached any more.</param>
    internal async Task<DeviceInfo> DisconnectDeviceAsync(DeviceInfo deviceInfo, bool turnedOffWirelessAdb, CancellationToken cancellationToken)
    {
        DiscoveredDevice? cached;
        lock (_devicesLock) { _devices.TryGetValue(deviceInfo.Ip, out cached); }

        if (cached is null)
            return new DeviceInfo { Model = deviceInfo.Model, Ip = deviceInfo.Ip, AdbSerial = deviceInfo.AdbSerial, State = DeviceStates.Offline };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(AdbOperationTimeoutSeconds));

        // Prefer the exact ADB serial for disconnect — it handles both mDNS instance names
        // (auto-connected devices) and legacy IP:Port serials transparently.
        // Fall back to IP:Port construction only if no serial has been recorded yet.
        bool disconnectedSuccessfully;
        var serial = cached.AdbSerial;
        if (serial is not null)
            disconnectedSuccessfully = await _adbService.AdbDisconnectBySerialAsync(serial, cts.Token);
        else if (cached.ConnectPort > 0)
            disconnectedSuccessfully = await _adbService.AdbDisconnectAsync(cached.Ip, cached.ConnectPort, cts.Token);
        else
            disconnectedSuccessfully = false;

        if (!disconnectedSuccessfully)
            return Report(cached, "adb couldn't disconnect the device. Try again, or run \"adb disconnect\" in a terminal.", "Disconnect");

        lock (_devicesLock)
        {
            cached.IsConnected = false;
            cached.LastConnectFailed = false;
            if (turnedOffWirelessAdb && cached.IsTcpIpOnly)
                cached.IsOffline = true;
        }
        return Report(cached);
    }

    internal async Task<DeviceInfo> ManualPairDeviceAsync(DeviceInfo deviceInfo, string password, CancellationToken cancellationToken)
    {
        DiscoveredDevice? cached;
        lock (_devicesLock) { _devices.TryGetValue(deviceInfo.Ip, out cached); }

        if (cached is null)
        {
            return new DeviceInfo
            {
                Model = deviceInfo.Model,
                Ip = deviceInfo.Ip,
                FailureReason = "This device is no longer known in this session. Open the pairing-code screen on the phone again.",
                FailedOperation = "Pairing",
                State = DeviceStates.Offline
            };
        }

        var pairResult = await PairWithTimeoutHandlingAsync(cached.Ip, cached.PairingPort, password, cancellationToken);

        // On failure the offer is still fresh, so the row stays on "Pair" for a retry with a new code.
        if (!pairResult.Success)
            return Report(cached, BuildFailureMessage(pairResult.FailureKind, pairResult.Message), "Pairing");

        lock (_devicesLock)
        {
            cached.IsPaired = true;
            cached.LastConnectFailed = false;
            // The offer has been used: a failed connect must now offer Connect, not ask for a code again.
            cached.LastManualPairingSeenUtc = DateTime.MinValue;
        }

        if (cached.ConnectPort <= 0)
        {
            lock (_devicesLock)
            {
                cached.PendingAutoConnect = true;
                cached.PendingAutoConnectSinceUtc = DateTime.UtcNow;
            }
            QueryConnectServices();
            return Report(cached);
        }

        return await ConnectAndReportAsync(cached, cached.ConnectPort, cancellationToken);
    }

    private async Task<DeviceInfo> ConnectAndReportAsync(DiscoveredDevice cached, int port, CancellationToken cancellationToken)
    {
        lock (_devicesLock) { cached.PendingAutoConnect = false; }

        var connectResult = await ConnectWithTimeoutHandlingAsync(cached.Ip, port, cancellationToken);

        if (!connectResult.Success || connectResult.ConnectedDevice is null)
        {
            lock (_devicesLock) { cached.LastConnectFailed = true; }
            return Report(cached, BuildFailureMessage(connectResult.FailureKind, connectResult.Message), "Connection");
        }

        // After an explicit IP:Port connect the ADB serial is always "IP:Port".
        var serial = $"{cached.Ip}:{port}";
        var model = await GetModelCachedAsync(serial, cancellationToken) ?? connectResult.ConnectedDevice.Model;

        lock (_devicesLock)
        {
            cached.IsConnected = true;
            cached.IsPaired = true;
            cached.IsOffline = false;
            cached.LastConnectFailed = false;
            cached.AdbSerial = serial;
            if (!string.IsNullOrEmpty(model)) cached.Model = model;
        }
        return Report(cached);
    }

    /// <summary>
    /// Enables TCP/IP wireless ADB mode on a USB-connected device and connects to it over Wi-Fi.
    /// Returns the new wireless <see cref="DeviceInfo"/>, or null if it failed.
    /// </summary>
    internal async Task<DeviceInfo?> EnableTcpIpModeAsync(
        DeviceInfo usbDeviceInfo,
        string deviceIp,
        int port,
        CancellationToken cancellationToken)
    {
        var usbSerial = usbDeviceInfo.UsbSerial;
        if (string.IsNullOrEmpty(usbSerial) || string.IsNullOrEmpty(deviceIp))
            return null;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(AdbOperationTimeoutSeconds * 3)); // 30 s: tcpip + connect

        var (success, connectedDevice) = await _adbService.EnableTcpIpModeAsync(usbSerial, deviceIp, port, cts.Token);

        if (!success || connectedDevice is null)
            return null;

        return RegisterTcpIpConnection(deviceIp, port, usbDeviceInfo.Model);
    }

    /// <summary>
    /// Connects to a device whose wireless ADB (tcpip) mode is already on, using the Wi-Fi IP and port
    /// read over USB — no need to turn it off and on again.
    /// </summary>
    internal async Task<(DeviceInfo? Device, string? FailureReason)> ConnectTcpIpAsync(DeviceInfo usbDeviceInfo, CancellationToken cancellationToken)
    {
        var usbSerial = usbDeviceInfo.UsbSerial;
        var port = usbDeviceInfo.WirelessAdbPort;
        if (string.IsNullOrEmpty(usbSerial) || port <= 0)
            return (null, "Wireless ADB doesn't appear to be on for this device any more.");

        var ip = usbDeviceInfo.WifiIp ?? await _adbService.GetWifiIpAsync(usbSerial, cancellationToken);
        if (string.IsNullOrEmpty(ip))
            return (null, "Couldn't read the device's Wi-Fi IP address. Make sure it's connected to Wi-Fi.");

        var result = await ConnectWithTimeoutHandlingAsync(ip, port, cancellationToken);
        if (!result.Success || result.ConnectedDevice is null)
            return (null, BuildFailureMessage(result.FailureKind, result.Message));

        return (RegisterTcpIpConnection(ip, port, usbDeviceInfo.Model), null);
    }

    private DeviceInfo RegisterTcpIpConnection(string ip, int port, string fallbackModel)
    {
        DiscoveredDevice cached;
        lock (_devicesLock)
        {
            if (!_devices.TryGetValue(ip, out cached!))
            {
                cached = new DiscoveredDevice(ip) { ConnectPort = port, IsTcpIpOnly = true };
                _devices[ip] = cached;
            }
            cached.IsConnected = true;
            cached.IsPaired = true;
            cached.IsOffline = false;
            cached.LastConnectFailed = false;
            cached.AdbSerial = $"{ip}:{port}";
            if (cached.IsTcpIpOnly) cached.ConnectPort = port;
            if (cached.Model == DeviceInfo.ModelPlaceholder && !string.IsNullOrEmpty(fallbackModel))
                cached.Model = fallbackModel;
        }

        return Report(cached);
    }

    /// <summary>
    /// Turns off wireless ADB (tcpip mode) through the USB connection. Also drops adb's now-dead
    /// IP:Port connection, so the wireless entry doesn't linger as "offline" in adb. Returns whether it
    /// worked and, if a wireless row is affected, its new state.
    /// </summary>
    internal async Task<(bool Success, DeviceInfo? WirelessUpdate)> TurnOffWirelessAdbFromUsbAsync(DeviceInfo usbDeviceInfo, CancellationToken cancellationToken)
    {
        var usbSerial = usbDeviceInfo.UsbSerial;
        if (string.IsNullOrEmpty(usbSerial))
            return (false, null);

        if (!await _adbService.DisableWirelessAdbAsync(usbSerial, cancellationToken))
            return (false, null);

        var ip = usbDeviceInfo.WifiIp;
        var port = usbDeviceInfo.WirelessAdbPort;
        if (string.IsNullOrEmpty(ip) || port <= 0)
            return (true, null);

        await _adbService.AdbDisconnectBySerialAsync($"{ip}:{port}", cancellationToken);

        DiscoveredDevice? cached;
        lock (_devicesLock)
        {
            if (!_devices.TryGetValue(ip, out cached))
                return (true, null);
            if (cached.AdbSerial == $"{ip}:{port}")
            {
                cached.IsConnected = false;
                cached.AdbSerial = null;
            }
            if (cached.IsTcpIpOnly)
                cached.IsOffline = true;
        }
        return (true, Report(cached));
    }

    /// <summary>Turns off wireless ADB on the given device (USB or wireless transport).</summary>
    internal Task<bool> DisableWirelessAdbAsync(string serial, CancellationToken cancellationToken)
        => _adbService.DisableWirelessAdbAsync(serial, cancellationToken);

    /// <summary>Thin async wrapper so the ViewModel can pre-check the WiFi IP before prompting.</summary>
    internal Task<string?> TryGetWifiIpForUsbDeviceAsync(string usbSerial, CancellationToken cancellationToken)
        => _adbService.GetWifiIpAsync(usbSerial, cancellationToken);

    /// <summary>Returns the configured TCP/IP port (or a random ephemeral port).</summary>
    internal Task<int> GetTcpIpPortAsync(CancellationToken cancellationToken)
        => _adbService.GetTcpIpPortAsync(cancellationToken);

    #endregion

    #region Failure handling

    /// <summary>
    /// Runs <see cref="AdbService.AdbPairAsync"/> with its own timeout, telling apart that timeout
    /// (reported as a network failure) from an external cancellation (propagated as-is).
    /// </summary>
    private async Task<AdbPairResult> PairWithTimeoutHandlingAsync(string ip, int port, string password, CancellationToken callerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(TimeSpan.FromSeconds(AdbOperationTimeoutSeconds));
        try
        {
            return await _adbService.AdbPairAsync(ip, port, password, cts.Token);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AdbPairResult(false, AdbFailureKind.NetworkUnreachable, "Timed out waiting for the device to respond.");
        }
    }

    /// <summary>Same as <see cref="PairWithTimeoutHandlingAsync"/>, for connect operations (with a timeout of their own).</summary>
    private async Task<AdbConnectResult> ConnectWithTimeoutHandlingAsync(string ip, int port, CancellationToken callerToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        cts.CancelAfter(TimeSpan.FromSeconds(AdbOperationTimeoutSeconds));
        try
        {
            return await _adbService.AdbConnectAsync(ip, port, cts.Token);
        }
        catch (OperationCanceledException) when (callerToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new AdbConnectResult(false, null, AdbFailureKind.NetworkUnreachable, "Timed out waiting for the device to respond.");
        }
    }

    internal const string NetworkFailureHint = "Couldn't reach the device. Check Wi-Fi, firewall, or AP/client isolation settings.";

    internal static string BuildFailureMessage(AdbFailureKind kind, string? detail) => kind switch
    {
        AdbFailureKind.NetworkUnreachable => detail is null ? NetworkFailureHint : $"{NetworkFailureHint} (adb: {detail})",
        AdbFailureKind.Rejected => detail ?? "The device rejected the request.",
        _ => string.IsNullOrWhiteSpace(detail) ? "Operation failed. Please try again." : $"Operation failed: {detail}"
    };

    /// <summary>
    /// QR pairing uses an auto-generated password embedded in the scanned code, so a genuine
    /// credential rejection can't happen here — any failure is effectively a connectivity issue,
    /// regardless of how adb happens to word its response.
    /// </summary>
    internal static string BuildQrPairingFailureMessage(string? detail) =>
        detail is null ? NetworkFailureHint : $"{NetworkFailureHint} (adb: {detail})";

    #endregion

    #region Helpers

    private ServiceClass ClassifyServiceType(string serviceType)
    {
        if (serviceType == $"{_pairingKey}.{PairingService}") return ServiceClass.QrPairing;
        if (serviceType.EndsWith(ConnectService, StringComparison.Ordinal)) return ServiceClass.Connect;
        if (serviceType.EndsWith(PairingService, StringComparison.Ordinal)) return ServiceClass.ManualPairing;
        return ServiceClass.Unknown;
    }

    private static bool IsUsbDevice(DeviceData device)
    {
        var s = device.Serial;
        // USB serials are alphanumeric with no colons, dots, or "adb-"/"emulator-" prefix.
        return !string.IsNullOrEmpty(s)
            && !s.Contains(':')
            && !s.Contains('.')
            && !s.StartsWith("adb-", StringComparison.Ordinal)
            && !s.StartsWith("emulator-", StringComparison.Ordinal);
    }

    internal static bool TryParseIpAndPortFromSerial(string serial, out (string Ip, int Port) address)
    {
        address = default;
        if (string.IsNullOrWhiteSpace(serial))
            return false;

        int portSeparatorIndex;
        if (serial.StartsWith('['))
        {
            // IPv6 format: "[::1]:5555"
            int closingBracket = serial.IndexOf(']');
            if (closingBracket < 0 || closingBracket + 1 >= serial.Length || serial[closingBracket + 1] != ':')
                return false;
            portSeparatorIndex = closingBracket + 1;
        }
        else
        {
            // IPv4 format: "192.168.1.1:5555"
            portSeparatorIndex = serial.LastIndexOf(':');
            if (portSeparatorIndex <= 0)
                return false;
        }

        var ip = serial[..portSeparatorIndex];
        if (!System.Net.IPAddress.TryParse(ip.Trim('[', ']'), out _) ||
            !int.TryParse(serial[(portSeparatorIndex + 1)..], out var port))
            return false;

        address = (ip, port);
        return true;
    }

    private async Task<(string Ip, int Port)?> TryResolveMdnsSerialAsync(string serial, CancellationToken cancellationToken)
    {
        string serviceTypeFqdn;

        if (serial.Contains($".{ConnectService.Replace(".local.", string.Empty)}"))
            serviceTypeFqdn = ConnectService;
        else if (serial.Contains($".{PairingService.Replace(".local.", string.Empty)}"))
            serviceTypeFqdn = PairingService;
        else
            return null;

        // The listener must be running to send a query and receive an answer.
        StartListenerIfNeeded();

        var tcs = new TaskCompletionSource<(string Ip, int Port)?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnAnswer(object? sender, MessageEventArgs e)
        {
            var allRecords = e.Message.Answers.Concat(e.Message.AdditionalRecords);

            var srv = allRecords.OfType<SRVRecord>()
                .FirstOrDefault(r => r.Name.ToString().StartsWith(serial, StringComparison.OrdinalIgnoreCase));
            if (srv is null) return;

            var aRecord = allRecords.OfType<ARecord>()
                .FirstOrDefault(r => r.Name == srv.Target);
            if (aRecord is null || aRecord.Address.AddressFamily != AddressFamily.InterNetwork) return;

            tcs.TrySetResult((aRecord.Address.ToString(), srv.Port));
        }

        _multicast!.AnswerReceived += OnAnswer;
        try
        {
            var query = new Message();
            query.Questions.Add(new Question
            {
                Name = new DomainName(serviceTypeFqdn.TrimEnd('.')),
                Type = DnsType.PTR
            });
            _multicast.SendQuery(query);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(AdbOperationTimeoutSeconds));
            await using var _ = linkedCts.Token.Register(() => tcs.TrySetResult(null));

            return await tcs.Task;
        }
        catch { return null; }
        finally
        {
            _multicast!.AnswerReceived -= OnAnswer;
        }
    }

    private enum ServiceClass { Unknown, QrPairing, Connect, ManualPairing }

    #endregion

    public void Dispose()
    {
        _sd?.Dispose();
        _multicast?.Dispose();
    }
}
