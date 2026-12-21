namespace WirelessADBManagerVSExtension.Models;

public enum DeviceStates
{
    ManualPair,
    Pairing,
    Connecting,
    Connected,
    Disconnected,
    /// <summary>USB-connected device that can be switched to TCP/IP wireless mode.</summary>
    UsbTcpip,
    /// <summary>Device paired successfully but the subsequent ADB connect failed.</summary>
    ConnectionFailed,
    /// <summary>Device is visible on the network but isn't paired with this PC and isn't currently offering a pairing code — no action is possible until the phone scans the QR code or opens the pairing-code screen.</summary>
    NotPaired,
    /// <summary>Device was seen earlier in this session but is no longer reachable (connect service went away, it stopped answering, or adb lists its transport as offline).</summary>
    Offline
}

public enum ConnectionType
{
    Wireless,
    Usb
}
