using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.UI;
using QRCoder;
using System.Runtime.Serialization;
using System.Text;
using WirelessADBManagerVSExtension.Models;
using WirelessADBManagerVSExtension.Services;

namespace WirelessADBManagerVSExtension;

/// <summary>
/// ViewModel for the WirelessADBManagerToolWindowContent remote user control.
/// </summary>
[DataContract]
public sealed class WirelessADBManagerToolWindowData : NotifyPropertyChangedObject, IDisposable
{
    private readonly WirelessAdbManagerService _wirelessAdbManagerService;
    private readonly VisualStudioExtensibility _extensibility;

    // Lives as long as the window: cancels user actions and dialogs when it closes.
    private readonly CancellationTokenSource _cancellationTokenSource = new();

    // Guards every change to Devices and its rows: discovery updates and user actions arrive on
    // different thread-pool threads.
    private readonly object _devicesGate = new();

    // Discovery runs only while the window is visible; each session starts from a clean list.
    private readonly object _sessionLock = new();
    private CancellationTokenSource? _sessionCts;
    private Task _sessionTask = Task.CompletedTask;
    private bool _disposed;

    private ObservableList<DeviceInfo> _devices = [];

    [DataMember]
    public ObservableList<DeviceInfo> Devices
    {
        get => this._devices;
        set => SetProperty(ref this._devices, value);
    }

    private string? _qrDataSvg;

    [DataMember]
    public string? QrDataSvg
    {
        get => this._qrDataSvg;
        set => SetProperty(ref this._qrDataSvg, value);
    }

    [DataMember]
    public AsyncCommand DeviceActionCommand;

    [DataMember]
    public AsyncCommand SecondaryActionCommand;

    internal WirelessADBManagerToolWindowData(WirelessAdbManagerService wirelessAdbManagerService, VisualStudioExtensibility extensibility)
    {
        _wirelessAdbManagerService = wirelessAdbManagerService;
        _extensibility = extensibility;

        DeviceActionCommand = new AsyncCommand((parameter, clientContext, cancellationToken) =>
            parameter is DeviceInfo deviceInfo ? RunRowActionAsync(deviceInfo, DecideActionAsync) : Task.CompletedTask);

        SecondaryActionCommand = new AsyncCommand((parameter, clientContext, cancellationToken) =>
            parameter is DeviceInfo deviceInfo ? RunRowActionAsync(deviceInfo, TurnOffWirelessAdbAsync) : Task.CompletedTask);

        QrDataSvg = CreateQrSvgFromData(wirelessAdbManagerService.QrData);
    }

    #region Discovery session

    /// <summary>Starts discovery (USB tracking, mDNS, periodic re-checks) if it isn't running.</summary>
    internal void Resume()
    {
        lock (_sessionLock)
        {
            if (_disposed || _sessionCts is not null)
                return;

            var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(_cancellationTokenSource.Token);
            _sessionCts = sessionCts;
            var previousSession = _sessionTask;
#pragma warning disable VSTHRD003 // The previous session is only awaited to finish before this one clears the list; it never needs the UI thread.
            _sessionTask = Task.Run(() => RunSessionAsync(previousSession, sessionCts), CancellationToken.None);
#pragma warning restore VSTHRD003
        }
    }

    /// <summary>Stops all discovery work while the window isn't visible. Resume starts over from scratch.</summary>
    internal void Pause()
    {
        lock (_sessionLock)
        {
            _sessionCts?.Cancel();
            _sessionCts = null;
        }
    }

    private async Task RunSessionAsync(Task previousSession, CancellationTokenSource sessionCts)
    {
#pragma warning disable VSTHRD003 // See Resume: waiting for the previous session to end.
        try { await previousSession; }
#pragma warning restore VSTHRD003
        catch { /* the previous session already ended */ }

        try
        {
            lock (_devicesGate)
                Devices.Clear();

            await foreach (var update in _wirelessAdbManagerService.RunDiscoveryAsync(sessionCts.Token))
                ApplyUpdate(update);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Device discovery stopped: {ex}");
        }
        finally
        {
            sessionCts.Dispose();
        }
    }

    private void ApplyUpdate(DiscoveryUpdate update)
    {
        switch (update)
        {
            case DeviceUpdate { Device: var device }:
                UpsertWirelessRow(device);
                ShowFailureDialogIfAny(device);
                break;

            case UsbDevicesUpdate usb:
                ApplyUsbDevices(usb);
                break;
        }
    }

    private void ApplyUsbDevices(UsbDevicesUpdate update)
    {
        lock (_devicesGate)
        {
            // Unplugged devices go away. Devices still listed but not online (e.g. while adbd
            // restarts after switching modes) keep their row as it is.
            var unplugged = Devices
                .Where(d => d.UsbSerial is not null && !update.PresentSerials.Contains(d.UsbSerial))
                .ToList();
            foreach (var row in unplugged)
                Devices.Remove(row);

            foreach (var device in update.Devices)
            {
                var existing = Devices.FirstOrDefault(d => d.UsbSerial is not null && d.UsbSerial == device.UsbSerial);
                if (existing is null)
                {
                    device.ActionCommand = DeviceActionCommand;
                    device.SecondaryActionCommand = SecondaryActionCommand;
                    Devices.Add(device);
                    continue;
                }

                existing.Model = device.Model;
                existing.AdbSerial = device.AdbSerial;
                existing.WirelessAdbPort = device.WirelessAdbPort;
                existing.WifiIp = device.WifiIp;
                existing.IsWirelessConnected = device.IsWirelessConnected;
                existing.IsWirelessAdbEnabled = device.IsWirelessAdbEnabled;
                existing.State = device.State;
            }
        }
    }

    /// <summary>Adds the wireless row for <paramref name="device"/>'s IP, or updates it.</summary>
    private DeviceInfo UpsertWirelessRow(DeviceInfo device)
    {
        lock (_devicesGate)
        {
            var existing = Devices.FirstOrDefault(d => d.UsbSerial is null && d.Ip == device.Ip);
            if (existing is null)
            {
                device.ActionCommand = DeviceActionCommand;
                device.SecondaryActionCommand = SecondaryActionCommand;
                Devices.Add(device);
                return device;
            }

            CopyWirelessState(device, existing);
            return existing;
        }
    }

    private static void CopyWirelessState(DeviceInfo from, DeviceInfo to)
    {
        // Don't replace a real model name with the placeholder mDNS-only updates carry.
        if (from.Model != DeviceInfo.ModelPlaceholder || string.IsNullOrEmpty(to.Model))
            to.Model = from.Model;
        // AdbSerial may arrive later (e.g. after auto-connect resolves) — only update when the
        // incoming value is non-null so we never overwrite a known serial.
        if (from.AdbSerial is not null)
            to.AdbSerial = from.AdbSerial;
        to.IsConnected = from.IsConnected;
        to.IsPaired = from.IsPaired;
        to.IsWirelessAdbEnabled = from.IsWirelessAdbEnabled;
        to.FailureReason = from.FailureReason;
        to.FailedOperation = from.FailedOperation;
        to.State = from.State;
    }

    #endregion

    #region Failure dialogs

    // Every failure is shown: each one comes from a distinct attempt (a click, or a QR scan), so a
    // repeated wrong code or a second failed scan must be reported again.
    private void ShowFailureDialogIfAny(DeviceInfo result)
    {
        if (string.IsNullOrWhiteSpace(result.FailureReason))
            return;

        var operation = result.FailedOperation
            ?? (result.State == DeviceStates.ConnectionFailed ? "Connection" : "Pairing");
        QueueFailureDialog(operation, DescribeDevice(result), result.FailureReason);
    }

    private static string DescribeDevice(DeviceInfo deviceInfo) =>
        string.IsNullOrWhiteSpace(deviceInfo.Model) || deviceInfo.Model == DeviceInfo.ModelPlaceholder
            ? deviceInfo.Ip
            : $"{deviceInfo.Model} ({deviceInfo.Ip})";

    private void QueueFailureDialog(string operation, string deviceIdentity, string reason) =>
        _ = ShowFailureDialogAsync(operation, deviceIdentity, reason);

    private async Task ShowFailureDialogAsync(string operation, string deviceIdentity, string reason)
    {
        try
        {
            var options = new Microsoft.VisualStudio.Extensibility.Shell.PromptOptions<bool>
            {
                Title = $"Wireless ADB {operation} Failed"
            };
            options.Choices.Add(new Microsoft.VisualStudio.Extensibility.Shell.ChoiceDescription("OK"), true);

            await _extensibility.Shell().ShowPromptAsync(
                $"{operation} failed for {deviceIdentity}.\n\n{reason}",
                options,
                _cancellationTokenSource.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Showing the failure dialog failed: {ex.Message}");
        }
    }

    #endregion

    #region User actions

    /// <summary>
    /// Runs one action for a row. Remote UI runs command callbacks in parallel, so a second click
    /// while one is in flight is ignored here, and the row's buttons are disabled meanwhile.
    /// </summary>
    private async Task RunRowActionAsync(DeviceInfo row, Func<DeviceInfo, Task> action)
    {
        if (!row.TryBeginAction())
            return;

        try
        {
            await action(row);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Device action failed: {ex}");
            QueueFailureDialog("Operation", DescribeDevice(row), ex.Message);
        }
        finally
        {
            row.EndAction();
        }
    }

    public async Task DecideActionAsync(DeviceInfo deviceInfo)
    {
        switch (deviceInfo.State)
        {
            case DeviceStates.ManualPair:
                await PairDeviceManuallyAsync(deviceInfo);
                break;
            case DeviceStates.Connected:
                await DisconnectDeviceAsync(deviceInfo);
                break;
            case DeviceStates.Disconnected:
            case DeviceStates.ConnectionFailed:
                await ConnectDeviceAsync(deviceInfo);
                break;
            case DeviceStates.UsbTcpip when !deviceInfo.IsWirelessAdbEnabled:
                await SwitchToWirelessAsync(deviceInfo);
                break;
            case DeviceStates.UsbTcpip when !deviceInfo.IsWirelessConnected:
                await ConnectWirelesslyAsync(deviceInfo);
                break;
            // UsbTcpip while connected ("Wireless on"), Pairing, Connecting, NotPaired and Offline
            // have no action; their buttons are disabled.
            default:
                break;
        }
    }

    private void ApplyActionResult(DeviceInfo row, DeviceInfo result)
    {
        lock (_devicesGate)
            CopyWirelessState(result, row);
        ShowFailureDialogIfAny(result);
    }

    private async Task ConnectDeviceAsync(DeviceInfo deviceInfo)
    {
        deviceInfo.State = DeviceStates.Connecting;
        var result = await _wirelessAdbManagerService.ConnectDeviceAsync(deviceInfo, _cancellationTokenSource.Token);
        ApplyActionResult(deviceInfo, result);
    }

    private async Task PairDeviceManuallyAsync(DeviceInfo deviceInfo)
    {
        var pairingCode = await _extensibility.Shell().ShowPromptAsync("Enter the pairing code displayed on your device", new Microsoft.VisualStudio.Extensibility.Shell.InputPromptOptions()
        {
            Title = "Pair Device with Pairing Code",
            DefaultText = "00000"
        }, _cancellationTokenSource.Token);

        if (string.IsNullOrWhiteSpace(pairingCode))
            return;

        deviceInfo.State = DeviceStates.Pairing;
        var result = await _wirelessAdbManagerService.ManualPairDeviceAsync(deviceInfo, pairingCode.Trim(), _cancellationTokenSource.Token);
        ApplyActionResult(deviceInfo, result);
    }

    private async Task DisconnectDeviceAsync(DeviceInfo deviceInfo)
    {
        var turnedOff = false;
        if (deviceInfo.IsWirelessAdbEnabled && !string.IsNullOrEmpty(deviceInfo.AdbSerial))
        {
            var options = new Microsoft.VisualStudio.Extensibility.Shell.PromptOptions<bool>
            {
                Title = "Turn Off Wireless ADB?"
            };
            options.Choices.Add(
                new Microsoft.VisualStudio.Extensibility.Shell.ChoiceDescription("Yes"),
                true);
            options.Choices.Add(
                new Microsoft.VisualStudio.Extensibility.Shell.ChoiceDescription("No"),
                false);

            var turnOff = await _extensibility.Shell().ShowPromptAsync(
                "Would you like to turn off wireless ADB on the device? This can save battery when you no longer need wireless debugging.",
                options,
                _cancellationTokenSource.Token);

            // Disconnecting right after turning it off works: adb still holds the connection.
            if (turnOff)
                turnedOff = await _wirelessAdbManagerService.DisableWirelessAdbAsync(deviceInfo.AdbSerial, _cancellationTokenSource.Token);
        }

        var result = await _wirelessAdbManagerService.DisconnectDeviceAsync(deviceInfo, turnedOff, _cancellationTokenSource.Token);
        ApplyActionResult(deviceInfo, result);
    }

    private async Task SwitchToWirelessAsync(DeviceInfo usbRow)
    {
        // Read port from settings via service.
        var port = await _wirelessAdbManagerService.GetTcpIpPortAsync(_cancellationTokenSource.Token);

        // Auto-detect WiFi IP; prompt user as fallback.
        var deviceIp = await _wirelessAdbManagerService.TryGetWifiIpForUsbDeviceAsync(
            usbRow.UsbSerial!, _cancellationTokenSource.Token);

        deviceIp ??= await _extensibility.Shell().ShowPromptAsync(
                "Could not auto-detect the device\u2019s WiFi IP address. Enter it manually:",
                new Microsoft.VisualStudio.Extensibility.Shell.InputPromptOptions
                {
                    Title = "WiFi IP Address",
                    DefaultText = "192.168.1."
                },
                _cancellationTokenSource.Token);

        if (string.IsNullOrWhiteSpace(deviceIp))
            return;

        deviceIp = deviceIp.Trim();
        var result = await _wirelessAdbManagerService.EnableTcpIpModeAsync(
            usbRow, deviceIp, port, _cancellationTokenSource.Token);

        if (result is null)
        {
            QueueFailureDialog("Switch to Wireless", DescribeDevice(usbRow),
                $"Couldn't switch the device to wireless ADB on {deviceIp}:{port}. Make sure the phone and this PC are on the same network.");
            return;
        }

        // The USB row stays (the cable is still plugged in) and now reports wireless ADB as on and
        // connected; the phone also gets its own wireless row.
        lock (_devicesGate)
        {
            usbRow.WirelessAdbPort = port;
            usbRow.WifiIp = deviceIp;
            usbRow.IsWirelessConnected = true;
            usbRow.IsWirelessAdbEnabled = true;
        }
        UpsertWirelessRow(result);
    }

    private async Task ConnectWirelesslyAsync(DeviceInfo usbRow)
    {
        var (device, failureReason) = await _wirelessAdbManagerService.ConnectTcpIpAsync(usbRow, _cancellationTokenSource.Token);

        if (device is null)
        {
            QueueFailureDialog("Connection", DescribeDevice(usbRow), failureReason ?? "Couldn't connect to the device wirelessly.");
            return;
        }

        lock (_devicesGate)
            usbRow.IsWirelessConnected = true;
        UpsertWirelessRow(device);
    }

    private async Task TurnOffWirelessAdbAsync(DeviceInfo usbRow)
    {
        var (success, wirelessUpdate) = await _wirelessAdbManagerService.TurnOffWirelessAdbFromUsbAsync(usbRow, _cancellationTokenSource.Token);

        if (!success)
        {
            QueueFailureDialog("Turn Off Wireless ADB", DescribeDevice(usbRow), "adb couldn't switch the device back to USB-only mode. Try again, or run \"adb usb\" in a terminal.");
            return;
        }

        lock (_devicesGate)
        {
            usbRow.WirelessAdbPort = 0;
            usbRow.IsWirelessConnected = false;
            usbRow.IsWirelessAdbEnabled = false;
        }

        if (wirelessUpdate is not null)
            UpsertWirelessRow(wirelessUpdate);
    }

    #endregion

    private static string CreateQrSvgFromData(string qrData)
    {
        using QRCodeGenerator qrGenerator = new();
        using QRCodeData qrCodeData = qrGenerator.CreateQrCode(qrData, QRCodeGenerator.ECCLevel.Q);
        using SvgQRCode svgQrCode = new(qrCodeData);

        var builder = new StringBuilder();
        int size = qrCodeData.ModuleMatrix.Count;

        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                // If the module (square) is black, draw a tiny square in the path
                if (qrCodeData.ModuleMatrix[y][x])
                {
                    // M = MoveTo, H = HorizontalLine, V = VerticalLine, Z = ClosePath
                    builder.Append($"M{x},{y} H{x + 1} V{y + 1} H{x} Z ");
                }
            }
        }

        return builder.ToString();
    }

    public void Dispose()
    {
        lock (_sessionLock)
        {
            _disposed = true;
            _sessionCts?.Cancel();
            _sessionCts = null;
        }
        _cancellationTokenSource.Cancel();
        _cancellationTokenSource.Dispose();
    }
}
