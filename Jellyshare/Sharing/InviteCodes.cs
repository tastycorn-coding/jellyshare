using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.Jellyshare.Sharing;

/// <summary>
/// Invite codes: one string a friend pastes into their Jellyshare. It holds this server's public
/// address and a one-time token; only the token's hash is stored here.
/// </summary>
public static class InviteCodes
{
    public const string Prefix = "jellyshare1:";

    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim().ToLowerInvariant()))).ToLowerInvariant();

    public static string Create(string serverUrl, string token)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Payload { U = serverUrl.TrimEnd('/'), T = token });
        return Prefix + Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Reads a pasted code. Whitespace and line breaks from copying are ignored.</summary>
    public static bool TryParse(string? code, out string serverUrl, out string token)
    {
        serverUrl = string.Empty;
        token = string.Empty;
        var text = new string((code ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var body = text[Prefix.Length..].Replace('-', '+').Replace('_', '/');
        body = body.PadRight(body.Length + ((4 - (body.Length % 4)) % 4), '=');
        try
        {
            var payload = JsonSerializer.Deserialize<Payload>(Convert.FromBase64String(body));
            if (payload?.U is null || payload.T is null
                || !Uri.TryCreate(payload.U, UriKind.Absolute, out var uri)
                || !IsSafeAddress(uri))
            {
                return false;
            }

            serverUrl = payload.U.TrimEnd('/');
            token = payload.T;
            return token.Length > 0;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Addresses an invite may use; see <see cref="NetworkRules.IsSafeAddress"/>.</summary>
    public static bool IsSafeAddress(Uri uri) => NetworkRules.IsSafeAddress(uri);

    /// <summary>Text from another server, made safe for one log line.</summary>
    public static string ForLog(string? text)
    {
        var cleaned = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).Take(80).ToArray());
        return cleaned.Length == 0 ? "(unnamed server)" : cleaned;
    }

    /// <summary>
    /// A Jellyfin username for the friend: "jellyshare-" plus their name in letters and digits,
    /// numbered if taken.
    /// </summary>
    public static string UserName(string? friendName, Func<string, bool> taken)
    {
        var cleaned = new string((friendName ?? string.Empty).ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        cleaned = string.Join('-', cleaned.Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (cleaned.Length > 30)
        {
            cleaned = cleaned[..30].TrimEnd('-');
        }

        var name = cleaned.Length == 0 ? "jellyshare-friend" : "jellyshare-" + cleaned;
        var candidate = name;
        for (var n = 2; taken(candidate); n++)
        {
            candidate = name + "-" + n;
        }

        return candidate;
    }

    private sealed class Payload
    {
        public string? U { get; set; }

        public string? T { get; set; }
    }
}
