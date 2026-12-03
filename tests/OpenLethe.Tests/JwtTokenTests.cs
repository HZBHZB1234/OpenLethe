using System.Buffers.Text;
using System.Text;
using OpenLethe.Server.Auth;

// JwtService only MINTS now: signature/expiry validation existed to authenticate callers, and
// this server has none. The tests that remain are about the shape the client plugin expects.
public class JwtTokenTests
{
    private static JwtService Svc() => new("test-secret-test-secret-test-secret-0123456789");

    [Fact]
    public void Mint_ProducesThreeSegments_WithTheSubjectClaim()
    {
        var token = Svc().Mint("alice");

        Assert.Equal(3, token.Split('.').Length);
        Assert.True(JwtService.TryReadSubjectUnverified(token, out var sub));
        Assert.Equal("alice", sub);
    }

    [Fact]
    public void Mint_HasACompactHeader_TheClientIgnores()
    {
        var token = Svc().Mint("alice");

        Assert.Equal("""{"alg":"HS256","typ":"JWT"}""",
            Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token.Split('.')[0])));
    }

    // No expiry in practice: the token never needs refreshing on a local install.
    [Fact]
    public void Mint_ExpiresFarInTheFuture()
    {
        var token = Svc().Mint("alice");
        var payload = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token.Split('.')[1]));

        Assert.Contains("\"exp\":", payload);
        var exp = System.Text.Json.JsonDocument.Parse(payload).RootElement.GetProperty("exp").GetInt64();
        Assert.True(exp > DateTimeOffset.UtcNow.AddYears(50).ToUnixTimeSeconds());
    }

    [Fact]
    public void MintProfile_CarriesTheDisplayNameAndAvatar()
    {
        var token = Svc().MintProfile("1234", "someone", "abc.png");
        var payload = System.Text.Json.JsonDocument.Parse(
            Base64Url.DecodeFromChars(token.Split('.')[1])).RootElement;

        Assert.Equal("1234", payload.GetProperty("sub").GetString());
        Assert.Equal("someone", payload.GetProperty("name").GetString());
        Assert.Equal("abc.png", payload.GetProperty("avatar").GetString());
    }

    // Existing game tokens must not change shape now that the payload has more fields.
    [Fact]
    public void PlainMint_OmitsTheProfileClaims()
    {
        var token = Svc().Mint("1234");
        var payload = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token.Split('.')[1]));

        Assert.DoesNotContain("name", payload);
        Assert.DoesNotContain("avatar", payload);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not.a.jwt")]
    [InlineData("only-one-part")]
    public void ReadingAMalformedSubject_Fails_WithoutThrowing(string token)
    {
        Assert.False(JwtService.TryReadSubjectUnverified(token, out var sub));
        Assert.Equal("", sub);
    }

    // A token signed with another key is still readable as an identity hint - it is never used
    // as proof of anything (see LocalUserMiddleware).
    [Fact]
    public void ASubjectSignedElsewhere_IsStillReadable()
    {
        var foreign = new JwtService("a-completely-different-secret-value-9876543210").Mint("dave");

        Assert.True(JwtService.TryReadSubjectUnverified(foreign, out var sub));
        Assert.Equal("dave", sub);
    }
}
