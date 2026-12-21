using System.Security.Cryptography;
using System.Text;

namespace Nexus.Manager.Ui;

/// <summary>
/// Authentication of the Manager window, as the add-in's panel does it (AVEVA_Nexus/Http/PanelAuth.cs): a one-time
/// nonce (handed out by <c>nexus ui</c>, valid 60 s) is traded for a session cookie. Cookies live as long as this
/// Manager process.
/// </summary>
public sealed class UiAuth(TimeProvider time)
{
    public const string CookieName = "nexus_ui";
    public static readonly TimeSpan NonceLifetime = TimeSpan.FromSeconds(60);

    private readonly Dictionary<string, DateTimeOffset> nonces = new(StringComparer.Ordinal);
    private readonly List<byte[]> cookies = [];
    private readonly Lock gate = new();

    public string IssueNonce()
    {
        var now = time.GetUtcNow();
        var nonce = RandomHex();
        lock (gate)
        {
            foreach (var expired in nonces.Where(n => now - n.Value > NonceLifetime).Select(n => n.Key).ToList())
                nonces.Remove(expired);
            nonces[nonce] = now;
        }
        return nonce;
    }

    /// <summary>The cookie value for a valid, unused, unexpired nonce (which is consumed), else null.</summary>
    public string? RedeemNonce(string? nonce)
    {
        if (string.IsNullOrEmpty(nonce))
            return null;
        lock (gate)
        {
            if (!nonces.Remove(nonce, out var issued) || time.GetUtcNow() - issued > NonceLifetime)
                return null;
            var cookie = RandomHex();
            cookies.Add(Encoding.ASCII.GetBytes(cookie));
            return cookie;
        }
    }

    /// <summary>Compares against every issued cookie in constant time per cookie.</summary>
    public bool IsValidCookie(string? cookie)
    {
        if (string.IsNullOrEmpty(cookie))
            return false;
        var given = Encoding.ASCII.GetBytes(cookie);
        var found = false;
        lock (gate)
            foreach (var issued in cookies)
                found |= CryptographicOperations.FixedTimeEquals(issued, given);
        return found;
    }

    public static string? CookieFromHeader(string? header)
    {
        if (string.IsNullOrEmpty(header))
            return null;
        foreach (var part in header.Split(';'))
        {
            var p = part.Trim();
            if (p.StartsWith(CookieName + "=", StringComparison.Ordinal))
                return p[(CookieName.Length + 1)..];
        }
        return null;
    }

    public static string SetCookieHeader(string cookie) => $"{CookieName}={cookie}; HttpOnly; SameSite=Strict; Path=/";

    private static string RandomHex() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
