using System.Text;
using OpenLethe.Data;
using OpenLethe.Server.Auth;

namespace OpenLethe.Server.Login;

/// The game's own login packet: the client hands over the token it was given, and expects its
/// account ids plus an auth code back. No token is validated here - a loopback single-player
/// server has nothing to protect - and an unreadable/garbage token is still accepted, because
/// rejecting it would strand the client on its login screen.
public static class SignInAsSteamEndpoint
{
    public static IEndpointRouteBuilder MapSignInAsSteam(this IEndpointRouteBuilder app)
    {
        var packetId = global::PacketRouting.ResolvePacketId<global::ResPacket_SignInAsSteam>();

        app.MapPost("/login/SignInAsSteam", async (HttpContext ctx, AccountStore store, JwtService jwt,
            LocalUser local, CancellationToken ct) =>
        {
            // Decoded only to keep the shape meaningful; the value is not trusted or checked.
            string token = "";
            try
            {
                var req = await System.Text.Json.JsonSerializer.DeserializeAsync<
                    global::RequestPacket<global::ReqPacket_SignInAsSteam>>(
                    ctx.Request.Body, global::PacketJson.Options, ct);
                var hex = req?.parameters?.steamToken;
                if (!string.IsNullOrEmpty(hex))
                {
                    try { token = Encoding.UTF8.GetString(Convert.FromHexString(hex)); }
                    catch (FormatException) { token = ""; }
                }
            }
            catch (System.Text.Json.JsonException) { /* body is optional */ }

            var account = await store.GetOrCreateLocalAsync(local.Id, ct);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            // The local account is the identity regardless of what the client sent, and the
            // auth code we return is what later envelopes carry (see LocalUserMiddleware).
            var authCode = string.IsNullOrEmpty(token) ? jwt.Mint(account.Username) : token;

            var result = new global::ResPacket_SignInAsSteam
            {
                userAuth = new global::UserAuthFormat
                {
                    uid = account.IngameId,
                    public_id = account.IngameId,
                    db_id = 0,
                    auth_code = authCode,
                    last_login_date = "2025-03-31T15:10:00.000Z",
                    last_update_date = "2025-03-31T15:10:00.000Z",
                    data_version = 16,
                },
                accountInfo = new global::AccountInfoFormat { uid = (ulong)account.IngameId },
                walletCurrency = "USD",
            };

            return Results.Json(
                global::ResponsePacket<global::ResPacket_SignInAsSteam>.Ok(result, packetId),
                global::PacketJson.Options);
        });

        return app;
    }
}
