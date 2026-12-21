namespace WirelessADBManagerVSExtension.Models;

/// <summary>
/// What the service knows about one wireless device during a discovery session. The button
/// state is always derived from these facts (see WirelessAdbManagerService.ResolveState), never
/// stored separately, so every code path agrees on what the row should show.
/// </summary>
internal class DiscoveredDevice(string ip)
{
    internal string Ip { get; private set; } = ip;
    /// <summary>
    /// The exact serial string ADB uses to identify this device — either an mDNS instance name
    /// (e.g. "adb-XYZ._adb-tls-connect._tcp") or an IP:Port string (e.g. "192.168.1.1:5555").
    /// Set from adb's device list or after an explicit connect operation.
    /// </summary>
    internal string? AdbSerial { get; set; }
    /// <summary>
    /// For USB-connected devices only: the raw USB serial (e.g. "A54J023318002898").
    /// Null for wireless/mDNS devices.
    /// </summary>
    internal string? UsbSerial { get; set; }
    internal string Model { get; set; } = DeviceInfo.ModelPlaceholder;
    internal int PairingPort { get; set; }
    internal int ConnectPort { get; set; }
    internal string? PairingServiceId { get; set; }
    internal string? ConnectServiceId { get; set; }
    /// <summary>UTC time the manual-code pairing service was last (re-)announced for this device.</summary>
    internal DateTime LastManualPairingSeenUtc { get; set; }
    /// <summary>Port of the last QR pairing service we attempted, so its repeated announcements don't trigger new attempts.</summary>
    internal int LastQrAttemptPort { get; set; }
    internal DateTime LastQrAttemptUtc { get; set; }
    /// <summary>UTC time of the last mDNS announcement of any kind from this device.</summary>
    internal DateTime LastSeenUtc { get; set; }
    /// <summary>Paired with this PC during this session (pairing succeeded, or adb connected to it).</summary>
    internal bool IsPaired { get; set; }
    internal bool IsConnected { get; set; }
    /// <summary>The device stopped being reachable; cleared as soon as it is seen again.</summary>
    internal bool IsOffline { get; set; }
    /// <summary>The last connect attempt failed; the row offers a retry until something newer happens.</summary>
    internal bool LastConnectFailed { get; set; }
    /// <summary>Pairing succeeded but the connect port isn't known yet; connect as soon as the connect service is seen.</summary>
    internal bool PendingAutoConnect { get; set; }
    internal DateTime PendingAutoConnectSinceUtc { get; set; }
    /// <summary>Known only through adb's "IP:Port" tcpip transport (classic "adb tcpip"), not through mDNS.</summary>
    internal bool IsTcpIpOnly { get; set; }
    /// <summary>The state last reported to the UI, so periodic re-evaluation only reports real changes.</summary>
    internal DeviceStates? LastReportedState { get; set; }
}
