namespace WirelessADBManagerVSExtension.Models;

/// <summary>One change for the tool window to apply, produced by a discovery session.</summary>
internal abstract record DiscoveryUpdate;

/// <summary>New or changed state for one wireless device row, matched by <see cref="DeviceInfo.Ip"/>.</summary>
internal sealed record DeviceUpdate(DeviceInfo Device) : DiscoveryUpdate;

/// <summary>
/// The current USB devices. <paramref name="Devices"/> holds the online ones (rows to add or update);
/// <paramref name="PresentSerials"/> also includes devices listed but not online right now (e.g. while
/// adbd restarts), whose rows are kept as they are. Rows for any other USB serial are removed.
/// </summary>
internal sealed record UsbDevicesUpdate(IReadOnlyList<DeviceInfo> Devices, IReadOnlySet<string> PresentSerials) : DiscoveryUpdate;
