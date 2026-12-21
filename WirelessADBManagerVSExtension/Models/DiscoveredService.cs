namespace WirelessADBManagerVSExtension.Models;

internal record DiscoveredService(string Ip, int Port, string ServiceType)
{
    /// <summary>When the mDNS announcement was received (UTC), not when it was processed.</summary>
    internal DateTime AnnouncementTimeUtc { get; } = DateTime.UtcNow;
}
