using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Jellyshare.Configuration;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>
/// The key you give one friend so their server can list and play the libraries you chose. It is
/// not one of Jellyfin's API keys: those can do anything on the server. This one is only known to
/// Jellyshare's own read-only addresses, and Jellyfin itself doesn't accept it anywhere.
///
/// It holds the share's id and secret. The secret also signs direct links, so a friend's server
/// needs nothing else.
/// </summary>
public static class ShareKey
{
    public const string Prefix = "jsk_";

    /// <summary>The request header a friend's server sends it in: never in an address, which ends up in logs.</summary>
    public const string HeaderName = "X-Jellyshare-Key";

    private const int IdBytes = 16;
    private const int SecretBytes = 32;

    /// <summary>A new secret, as hex.</summary>
    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(SecretBytes));

    public static string Format(Guid id, string secret) =>
        Prefix + Base64Url.EncodeToString(id.ToByteArray(bigEndian: true).Concat(Convert.FromHexString(secret)).ToArray());

    public static bool TryParse(string? text, out Guid id, out string secret)
    {
        id = Guid.Empty;
        secret = string.Empty;
        text = text?.Trim();
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal) || text.Length > 200)
        {
            return false;
        }

        try
        {
            var bytes = Base64Url.DecodeFromChars(text.AsSpan(Prefix.Length));
            if (bytes.Length != IdBytes + SecretBytes)
            {
                return false;
            }

            id = new Guid(bytes.AsSpan(0, IdBytes), bigEndian: true);
            secret = Convert.ToHexString(bytes, IdBytes, SecretBytes);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>The share a key belongs to, or null if it was revoked or never existed.</summary>
    public static SharePeer? Find(string? key, IEnumerable<SharePeer> peers) =>
        TryParse(key, out var id, out var secret)
        && peers.FirstOrDefault(p => p.IsKey && p.Id == id) is { } peer
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(peer.Secret), Encoding.ASCII.GetBytes(secret))
            ? peer
            : null;

    /// <summary>Whether someone pasted one of Jellyfin's own API keys instead.</summary>
    public static bool LooksLikeJellyfinApiKey(string text) => text.Trim() is { Length: 32 } key && key.All(char.IsAsciiHexDigit);
}
