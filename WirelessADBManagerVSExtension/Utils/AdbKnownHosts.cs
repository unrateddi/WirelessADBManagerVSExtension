namespace WirelessADBManagerVSExtension.Utils;

/// <summary>
/// Reads adb's list of devices this PC has paired with for Wireless debugging
/// (<c>~/.android/adb_known_hosts.pb</c>). adb writes one entry per successful pairing, holding the
/// device's GUID, which is also the instance name the phone advertises its
/// <c>_adb-tls-connect._tcp</c> service under (e.g. <c>adb-R58N123ABC-AbCdEf</c>). adb uses the same
/// list to decide which advertised devices to auto-connect.
/// </summary>
internal static class AdbKnownHosts
{
    const string FileName = "adb_known_hosts.pb";
    const string ConnectServiceMarker = "._adb-tls-connect.";

    static readonly object _lock = new();
    static string? _cachedPath;
    static DateTime _cachedWriteTimeUtc;
    static HashSet<string>? _cachedGuids;

    /// <summary>
    /// True if the device advertising <paramref name="connectServiceInstance"/> is paired with this PC,
    /// false if adb's list was read and doesn't contain it, null if that can't be determined.
    /// </summary>
    internal static bool? IsKnown(string? connectServiceInstance)
    {
        var guid = GuidFromConnectServiceInstance(connectServiceInstance);
        if (guid is null)
            return null;

        var guids = TryReadGuids();
        return guids?.Contains(guid);
    }

    /// <summary>"adb-XYZ-AbCdEf._adb-tls-connect._tcp.local." → "adb-XYZ-AbCdEf"; null if it isn't such a name.</summary>
    internal static string? GuidFromConnectServiceInstance(string? instance)
    {
        if (string.IsNullOrEmpty(instance))
            return null;

        var markerIndex = instance.IndexOf(ConnectServiceMarker, StringComparison.Ordinal);
        if (markerIndex <= 0)
            return null;

        var guid = instance[..markerIndex];
        return guid.StartsWith("adb-", StringComparison.Ordinal) ? guid : null;
    }

    static HashSet<string>? TryReadGuids()
    {
        var path = CandidatePaths().FirstOrDefault(File.Exists);
        if (path is null)
            return null;

        try
        {
            var writeTime = File.GetLastWriteTimeUtc(path);
            lock (_lock)
            {
                if (_cachedGuids is not null && _cachedPath == path && _cachedWriteTimeUtc == writeTime)
                    return _cachedGuids;
            }

            var guids = Parse(File.ReadAllBytes(path));
            lock (_lock)
            {
                _cachedPath = path;
                _cachedWriteTimeUtc = writeTime;
                _cachedGuids = guids;
            }
            return guids;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Reading {path} failed: {ex.Message}");
            return null;
        }
    }

    static IEnumerable<string> CandidatePaths()
    {
        var userHome = Environment.GetEnvironmentVariable("ANDROID_USER_HOME");
        if (!string.IsNullOrWhiteSpace(userHome))
            yield return Path.Combine(userHome, FileName);

        var sdkHome = Environment.GetEnvironmentVariable("ANDROID_SDK_HOME");
        if (!string.IsNullOrWhiteSpace(sdkHome))
            yield return Path.Combine(sdkHome, ".android", FileName);

        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".android", FileName);
    }

    /// <summary>
    /// Parses the protobuf message <c>AdbKnownHosts { repeated HostInfo known_hosts = 1; }</c> with
    /// <c>HostInfo { string guid = 1; }</c>. Unknown fields are skipped. Returns null if malformed.
    /// </summary>
    internal static HashSet<string>? Parse(ReadOnlySpan<byte> data)
    {
        var guids = new HashSet<string>(StringComparer.Ordinal);
        var position = 0;
        while (position < data.Length)
        {
            if (!TryReadField(data, ref position, out var field, out var payload))
                return null;
            if (field != 1 || payload is null)
                continue;

            var hostInfo = payload.Value.Span;
            var inner = 0;
            while (inner < hostInfo.Length)
            {
                if (!TryReadField(hostInfo, ref inner, out var innerField, out var innerPayload))
                    return null;
                if (innerField == 1 && innerPayload is { } guidBytes)
                    guids.Add(System.Text.Encoding.UTF8.GetString(guidBytes.Span));
            }
        }
        return guids;
    }

    // Reads one protobuf field. payload is set for length-delimited fields, null for the others (skipped).
    static bool TryReadField(ReadOnlySpan<byte> data, ref int position, out int field, out ReadOnlyMemory<byte>? payload)
    {
        payload = null;
        field = 0;
        if (!TryReadVarint(data, ref position, out var key))
            return false;

        field = (int)(key >> 3);
        switch (key & 7)
        {
            case 0: // varint
                return TryReadVarint(data, ref position, out _);
            case 1: // 64-bit
                position += 8;
                return position <= data.Length;
            case 2: // length-delimited
                if (!TryReadVarint(data, ref position, out var length) || length > (ulong)(data.Length - position))
                    return false;
                payload = data.Slice(position, (int)length).ToArray();
                position += (int)length;
                return true;
            case 5: // 32-bit
                position += 4;
                return position <= data.Length;
            default:
                return false;
        }
    }

    static bool TryReadVarint(ReadOnlySpan<byte> data, ref int position, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (position >= data.Length)
                return false;
            var b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return true;
        }
        return false;
    }
}
