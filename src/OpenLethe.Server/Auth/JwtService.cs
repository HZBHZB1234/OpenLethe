using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenLethe.Server.Auth;

/// Minimal HS256 JWT minting.
///
/// The game client never verifies this token - it only echoes it back in userAuth.authCode -
/// and this server no longer verifies it either (single-player, loopback-only, no auth). The
/// token therefore only has to LOOK like the one the client plugin expects: three dot-separated
/// base64url segments with the envelope's claims (sub/name/avatar) and a very long expiry.
///
/// Minting is all this class does: signature validation, expiry checks, captcha and ephemeral
/// tokens are gone with the multi-user deployment they existed for.
public sealed class JwtService(string secret)
{
    private static readonly byte[] HeaderBytes =
        Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}""");

    /// Year 2100: long enough that a locally stored token never needs refreshing, short enough
    /// to stay a valid 32-bit-ish exp. Nothing checks it anyway.
    private static readonly long FarFuture =
        new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private readonly byte[] _key = Encoding.UTF8.GetBytes(secret);

    public string Mint(string sub) => Mint(sub, "", "");

    /// The login token: carries the fixed local account's display name and avatar so the
    /// launcher/frontend needs no second round-trip.
    public string MintProfile(string sub, string name, string avatar) => Mint(sub, name, avatar);

    private string Mint(string sub, string name, string avatar)
    {
        var dto = new PayloadDto
        {
            sub = sub,
            exp = FarFuture,
            // Empty means "no claim": the JSON says null, and [JsonIgnore] drops it, so a plain
            // game token keeps exactly the shape it had before the profile claims existed.
            name = string.IsNullOrEmpty(name) ? null : name,
            avatar = string.IsNullOrEmpty(avatar) ? null : avatar,
        };
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dto));

        var head = Base64Url.EncodeToString(HeaderBytes);
        var body = Base64Url.EncodeToString(payload);
        var signingInput = $"{head}.{body}";
        var sig = Base64Url.EncodeToString(
            HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(signingInput)));
        return $"{signingInput}.{sig}";
    }

    /// Reads the `sub` claim WITHOUT verifying the signature or expiry. Not a security check:
    /// the token is a client-side identity hint only (used to keep per-account state when a
    /// token names an account). Returns false for anything that is not a JWT-shaped string.
    public static bool TryReadSubjectUnverified(string token, out string sub)
    {
        sub = "";
        if (string.IsNullOrEmpty(token)) return false;
        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        try
        {
            var payload = JsonSerializer.Deserialize<PayloadDto>(Base64Url.DecodeFromChars(parts[1]));
            if (string.IsNullOrEmpty(payload?.sub)) return false;
            sub = payload.sub;
            return true;
        }
        catch { return false; }
    }

    private sealed class PayloadDto
    {
        public string? sub { get; set; }
        public long exp { get; set; }
        // Omitted when default so a plain token stays byte-identical to pre-dashboard ones.
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string? name { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public string? avatar { get; set; }
    }
}
