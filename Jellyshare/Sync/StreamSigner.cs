using System;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Plugin.Jellyshare.Sync;

/// <summary>
/// Signs stream links so the public stream endpoint only serves items Jellyshare wrote.
/// A leaked link opens that one movie and nothing else; the friend's login never leaves this server.
/// </summary>
public static class StreamSigner
{
    public static string Sign(string secret, Guid friendId, string remoteItemId)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(friendId.ToString("N") + "/" + remoteItemId));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    public static bool Verify(string secret, Guid friendId, string remoteItemId, string? signature)
    {
        if (string.IsNullOrEmpty(signature) || string.IsNullOrEmpty(secret))
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(secret, friendId, remoteItemId));
        var given = Encoding.ASCII.GetBytes(signature.ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }
}
