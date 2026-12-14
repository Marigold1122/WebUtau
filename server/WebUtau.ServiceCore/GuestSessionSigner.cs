using System.Security.Cryptography;
using System.Text;
using System.Globalization;

namespace WebUtau.ServiceCore;

public sealed class GuestSessionSigner {
    private readonly byte[] key;
    public GuestSessionSigner(string secret) {
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("请配置游客签名密钥");
        key = Encoding.UTF8.GetBytes(secret);
    }

    private string Sign(string data) => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(data)))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public string Issue(DateTimeOffset now, TimeSpan ttl) {
        var data = FormattableString.Invariant($"{Guid.NewGuid():N}.{(now + ttl).ToUnixTimeSeconds()}");
        return $"{data}.{Sign(data)}";
    }

    public bool TryValidate(string? token, DateTimeOffset now, out string guestId) {
        guestId = "";
        if (token is null || token.Length > 96) return false;
        var parts = token.Split('.');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "N", out var id) ||
            id.ToString("N") != parts[0] ||
            !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var expiry) ||
            expiry <= now.ToUnixTimeSeconds()) return false;
        var expected = Sign($"{parts[0]}.{parts[1]}");
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(parts[2]))) return false;
        guestId = parts[0];
        return true;
    }
}
