using Microsoft.VisualStudio.Extensibility.UI;
using System.Runtime.Serialization;

namespace WirelessADBManagerVSExtension.Models;

file static class DeviceIconUris
{
    // AppContext.BaseDirectory points to the service host, not the extension DLL.
    // Assembly.Location is guaranteed to be the extension's output directory.
    private static readonly string _resourcesDir =
        Path.Combine(Path.GetDirectoryName(typeof(DeviceInfo).Assembly.Location)!, "Resources");

    public static readonly string Wireless =
        new Uri(Path.Combine(_resourcesDir, "WirelessADBManager_Device_Icon.png")).AbsoluteUri;

    public static readonly string Usb =
        new Uri(Path.Combine(_resourcesDir, "WirelessADBManager_USB_Device_Icon.png")).AbsoluteUri;
}

[DataContract]
public class DeviceInfo : NotifyPropertyChangedObject
{
    internal const string ModelPlaceholder = "No Model Info";

    internal const string NotPairedTooltip =
        "This device isn't paired with this PC. Scan the QR code, or use \"Pair device with pairing code\" in the phone's Wireless debugging settings.";
    internal const string OfflineTooltip =
        "This device is no longer reachable. It becomes available again once it reappears on the network.";
    internal const string WirelessOnTooltip =
        "Wireless ADB is on and connected. Use the wireless entry to disconnect or turn it off.";

    public DeviceInfo() => UpdatePresentation();

    private string _model = ModelPlaceholder;

    [DataMember]
    public string Model
    {
        get => _model;
        set => SetProperty(ref _model, value);
    }

    private string _ip = string.Empty;

    [DataMember]
    public string Ip
    {
        get => _ip;
        set => SetProperty(ref _ip, value);
    }

    private string? _adbSerial;

    /// <summary>
    /// The exact serial ADB uses for this device. Used by the service for connect/disconnect
    /// operations. Not data-bound to the remote UI.
    /// </summary>
    public string? AdbSerial
    {
        get => _adbSerial;
        set => SetProperty(ref _adbSerial, value);
    }

    private string? _usbSerial;

    /// <summary>The raw USB serial (e.g. "A54J023318002898"). Populated only for USB-connected devices.</summary>
    [DataMember]
    public string? UsbSerial
    {
        get => _usbSerial;
        set => SetProperty(ref _usbSerial, value);
    }

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        set => SetProperty(ref _isConnected, value);
    }

    private bool _isPaired;
    public bool IsPaired
    {
        get => _isPaired;
        set => SetProperty(ref _isPaired, value);
    }

    private DeviceStates _state;
    public DeviceStates State
    {
        get => _state;
        set
        {
            SetProperty(ref _state, value);
            UpdatePresentation();
        }
    }

    private bool _isWirelessAdbEnabled;

    /// <summary>True when wireless ADB (TCP/IP) mode is currently active on this device.</summary>
    [DataMember]
    public bool IsWirelessAdbEnabled
    {
        get => _isWirelessAdbEnabled;
        set
        {
            SetProperty(ref _isWirelessAdbEnabled, value);
            UpdatePresentation();
        }
    }

    private bool _isWirelessConnected;

    /// <summary>
    /// USB rows only: true when adb currently holds an online wireless (IP:Port) connection to
    /// this device's TCP/IP port, i.e. the wireless entry for the same phone is connected.
    /// </summary>
    public bool IsWirelessConnected
    {
        get => _isWirelessConnected;
        set
        {
            SetProperty(ref _isWirelessConnected, value);
            UpdatePresentation();
        }
    }

    /// <summary>USB rows only: the TCP/IP port wireless ADB is listening on (0 when off).</summary>
    public int WirelessAdbPort { get; set; }

    /// <summary>USB rows only: the phone's Wi-Fi IPv4 address, when known.</summary>
    public string? WifiIp { get; set; }

    private bool _isBusy;

    /// <summary>True while a user-initiated action for this row is running; the buttons are disabled meanwhile.</summary>
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            SetProperty(ref _isBusy, value);
            UpdatePresentation();
        }
    }

    private int _actionRunning;

    /// <summary>Atomically claims this row for one user action; false if another action is already running.</summary>
    internal bool TryBeginAction()
    {
        if (Interlocked.CompareExchange(ref _actionRunning, 1, 0) != 0)
            return false;
        IsBusy = true;
        return true;
    }

    internal void EndAction()
    {
        IsBusy = false;
        Interlocked.Exchange(ref _actionRunning, 0);
    }

    private string _stateText = string.Empty;

    [DataMember]
    public string StateText
    {
        get => _stateText;
        set => SetProperty(ref _stateText, value);
    }

    private bool _isActionEnabled = true;

    /// <summary>False when the action button has nothing valid to do (or an action is already running).</summary>
    [DataMember]
    public bool IsActionEnabled
    {
        get => _isActionEnabled;
        set => SetProperty(ref _isActionEnabled, value);
    }

    private string? _actionTooltip;

    /// <summary>Explains the button's state, mainly when it is disabled. Null shows no tooltip.</summary>
    [DataMember]
    public string? ActionTooltip
    {
        get => _actionTooltip;
        set => SetProperty(ref _actionTooltip, value);
    }

    private bool _isSecondaryActionVisible;

    /// <summary>
    /// USB rows only: shows the secondary "Turn off" button, offered when wireless ADB is on but
    /// not connected (the primary button then offers to connect wirelessly).
    /// </summary>
    [DataMember]
    public bool IsSecondaryActionVisible
    {
        get => _isSecondaryActionVisible;
        set => SetProperty(ref _isSecondaryActionVisible, value);
    }

    private bool _isSecondaryActionEnabled;

    [DataMember]
    public bool IsSecondaryActionEnabled
    {
        get => _isSecondaryActionEnabled;
        set => SetProperty(ref _isSecondaryActionEnabled, value);
    }

    private double _rowOpacity = 1.0;

    /// <summary>Dims offline devices so they read as unavailable while staying in the list.</summary>
    [DataMember]
    public double RowOpacity
    {
        get => _rowOpacity;
        set => SetProperty(ref _rowOpacity, value);
    }

    private string _deviceIconUri = DeviceIconUris.Wireless;

    [DataMember]
    public string DeviceIconUri
    {
        get => _deviceIconUri;
        set => SetProperty(ref _deviceIconUri, value);
    }

    [DataMember]
    public AsyncCommand? ActionCommand { get; set; }

    [DataMember]
    public AsyncCommand? SecondaryActionCommand { get; set; }

    private string? _failureReason;

    /// <summary>Populated when pairing or connecting fails so the tool window can show a diagnostic dialog.</summary>
    [DataMember]
    public string? FailureReason
    {
        get => _failureReason;
        set => SetProperty(ref _failureReason, value);
    }

    /// <summary>What failed ("Pairing" or "Connection"), used for the failure dialog's title.</summary>
    public string? FailedOperation { get; set; }

    /// <summary>
    /// Recomputes everything the button shows from the row's current state. Called from every
    /// setter it depends on, so the caption can never lag behind the action the click performs,
    /// whatever order the properties are assigned in.
    /// </summary>
    private void UpdatePresentation()
    {
        var usbWirelessConnected = _state == DeviceStates.UsbTcpip && _isWirelessAdbEnabled && _isWirelessConnected;
        var usbWirelessIdle = _state == DeviceStates.UsbTcpip && _isWirelessAdbEnabled && !_isWirelessConnected;

        StateText = _state switch
        {
            DeviceStates.ManualPair => "Pair",
            DeviceStates.Pairing => "Pairing…",
            DeviceStates.Connecting => "Connecting…",
            DeviceStates.Connected => "Disconnect",
            DeviceStates.Disconnected => "Connect",
            DeviceStates.ConnectionFailed => "Connect",
            DeviceStates.NotPaired => "Not Paired",
            DeviceStates.Offline => "Offline",
            DeviceStates.UsbTcpip when usbWirelessConnected => "Wireless on",
            DeviceStates.UsbTcpip when usbWirelessIdle => "Connect wirelessly",
            DeviceStates.UsbTcpip => "Switch to Wireless",
            _ => "Unknown"
        };

        var hasAction = _state switch
        {
            DeviceStates.Pairing or DeviceStates.Connecting or DeviceStates.NotPaired or DeviceStates.Offline => false,
            DeviceStates.UsbTcpip => !usbWirelessConnected,
            _ => true
        };
        IsActionEnabled = hasAction && !_isBusy;

        ActionTooltip = _state switch
        {
            DeviceStates.NotPaired => NotPairedTooltip,
            DeviceStates.Offline => OfflineTooltip,
            DeviceStates.UsbTcpip when usbWirelessConnected => WirelessOnTooltip,
            _ => null
        };

        IsSecondaryActionVisible = usbWirelessIdle;
        IsSecondaryActionEnabled = usbWirelessIdle && !_isBusy;

        RowOpacity = _state == DeviceStates.Offline ? 0.5 : 1.0;

        DeviceIconUri = _state == DeviceStates.UsbTcpip
            ? DeviceIconUris.Usb
            : DeviceIconUris.Wireless;
    }
}
