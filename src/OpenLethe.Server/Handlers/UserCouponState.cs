using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Handlers;

/// Ports the account's coupon-input availability state.
///
/// Why this cannot stay a stateless stub: the client's coupon popup (CouponUIPopup.Open) asks this
/// endpoint BEFORE it shows itself and only opens when ispossiblestate is true. On a default
/// response (false, no date) CouponUIState leaves _updateStateDate null and UpdatePopup then calls
/// state._updateStateDate.ToString() on that null, throwing inside the response callback - the
/// popup never appears and every further click throws again ("the coupon button does nothing").
/// There is no coupon rate limiting on a local server, so the answer is always "input allowed".
public static class UserCouponStateEndpoints
{
    public static IEndpointRouteBuilder MapUserCouponState(this IEndpointRouteBuilder app)
    {
        var packetId = global::PacketRouting.ResolvePacketId<global::ResPacket_GetCouponFailState>();
        app.MapPost("/api/GetUserCouponState", async (HttpContext ctx) =>
        {
            var account = await HandlerContext.ResolveAsync(ctx, SaveColumn.UserInfo);
            if (account is null) return Results.Unauthorized();

            var result = new global::ResPacket_GetCouponFailState
            {
                // The state the client reads (private field) plus the PascalCase mirror the packet
                // type also declares, so a case-insensitive reader cannot end up on a false value.
                ispossiblestate = true,
                IsPossibleState = true,
                backoffdate = "",
                backoffduration = 0,
            };
            return Results.Json(
                global::ResponsePacket<global::ResPacket_GetCouponFailState>.Ok(result, packetId),
                global::PacketJson.Options);
        });
        return app;
    }
}
