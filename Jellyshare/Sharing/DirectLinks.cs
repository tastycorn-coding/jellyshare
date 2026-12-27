using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Jellyshare.Configuration;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>
/// Direct links: /Jellyshare/Direct/{peerId}/{itemId}?t={unix seconds}[&amp;r=1]&amp;sig={hmac}.
/// The watching server creates them with the peer secret; the sharing server checks them.
/// r=1 marks a link passed on to a friend of a friend; the owner only honours it if they allow that.
/// </summary>
public static class DirectLinks
{
    /// <summary>Allowed clock difference between the two servers.</summary>
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);

    public static string Create(FriendServer friend, string remoteItemId, DateTimeOffset now, bool reshare = false)
    {
        var t = now.ToUnixTimeSeconds();
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}/Jellyshare/Direct/{1}/{2}?t={3}{4}&sig={5}",
            friend.Url.TrimEnd('/'),
            Uri.EscapeDataString(friend.PeerId),
            Uri.EscapeDataString(remoteItemId),
            t,
            reshare ? "&r=1" : string.Empty,
            Sign(friend.PeerSecret, friend.PeerId, remoteItemId, t, reshare));
    }

    public static string Sign(string secret, string peerId, string itemId, long t, bool reshare = false)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(
            peerId.ToLowerInvariant() + "|" + itemId.ToLowerInvariant() + "|" + t.ToString(CultureInfo.InvariantCulture)
            + (reshare ? "|r" : string.Empty)));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool SignatureMatches(string secret, string peerId, string itemId, long t, string? sig, bool reshare = false)
    {
        if (string.IsNullOrEmpty(sig) || string.IsNullOrEmpty(secret))
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(secret, peerId, itemId, t, reshare));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(sig.ToLowerInvariant()));
    }

    /// <summary>
    /// The hard limit, checked when each request starts. A request already streaming is never cut off.
    /// </summary>
    public static bool WithinMaxAge(long t, DateTimeOffset now, int maxHours)
    {
        var issued = DateTimeOffset.FromUnixTimeSeconds(t);
        return issued <= now + ClockSkew && now - issued <= TimeSpan.FromHours(maxHours);
    }
}

/// <summary>
/// Remembers when each direct link was last played, for the idle limit. In memory only: after a
/// restart, a link counts as last played when it was created.
/// </summary>
public class DirectLinkTracker
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastPlayed = new(StringComparer.Ordinal);
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;

    /// <summary>
    /// Checks the idle limit and, if the link is still alive, records this request as play.
    /// </summary>
    public bool TryTouch(string sig, long t, DateTimeOffset now, int idleMinutes, int maxHours)
    {
        sig = sig.ToLowerInvariant(); // valid in either case, but one link is one entry
        var issued = DateTimeOffset.FromUnixTimeSeconds(t);
        var last = _lastPlayed.TryGetValue(sig, out var seen) ? seen : issued;
        if (now - last > TimeSpan.FromMinutes(idleMinutes))
        {
            return false;
        }

        _lastPlayed[sig] = now;
        Prune(now, maxHours);
        return true;
    }

    private void Prune(DateTimeOffset now, int maxHours)
    {
        if (now - _lastPrune < TimeSpan.FromMinutes(10))
        {
            return;
        }

        _lastPrune = now;
        var cutoff = now - TimeSpan.FromHours(maxHours) - TimeSpan.FromHours(1);
        foreach (var key in _lastPlayed.Where(p => p.Value < cutoff).Select(p => p.Key).ToList())
        {
            _lastPlayed.TryRemove(key, out _);
        }
    }
}
