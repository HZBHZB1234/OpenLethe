using System.Text.Json;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Handlers;

public static class FormationEndpoints
{
    public static IEndpointRouteBuilder MapUpdateFormation(this IEndpointRouteBuilder app)
    {
        var packetId = global::PacketRouting.ResolvePacketId<global::ResPacket_UpdateFormation>();
        app.MapPost("/api/UpdateFormation", async (HttpContext ctx) =>
        {
            var account = await HandlerContext.ResolveAsync(ctx, SaveColumn.Formations);
            if (account is null) return Results.Unauthorized();
            var p = await HandlerContext.ReadParamsAsync<global::ReqPacket_UpdateFormation>(ctx);
            if (p?.formation is null) return Results.BadRequest();

            var stored = AccountFields.Get<List<global::FormationFormat>>(account.Formations) ?? new();
            var merged = AccountFields.MergeById(stored, new List<global::FormationFormat> { p.formation }, ff => ff.id);
            account.Formations = AccountFields.Set(merged);
            await HandlerContext.SaveAsync(ctx);

            var response = global::ResponsePacket<global::ResPacket_UpdateFormation>.Ok(new(), packetId);
            // The client applies the changed formation (including skinId) immediately.
            var updated = (UpdatedFormat)response.updated!;
            updated.formationList = [JsonSerializer.SerializeToNode(p.formation, global::PacketJson.Options)!];
            return Results.Json(response, global::PacketJson.Options);
        });

        var createId = global::PacketRouting.ResolvePacketId<global::ResPacket_CreatePersonalitySkin>();
        app.MapPost("/api/CreatePersonalitySkin", async (HttpContext ctx) =>
        {
            var p = await HandlerContext.ReadParamsAsync<global::ReqPacket_CreatePersonalitySkin>(ctx);
            if (p is null || !SkinDefaults.Contains(p.skinId)) return Results.BadRequest();

            // A stale crafting screen can still send this. The skin is already owned,
            // so acknowledge just that row and never spend the supplied consumeItems.
            var response = global::ResponsePacket<object>.Ok(new { }, createId);
            ((UpdatedFormat)response.updated!).personalitySkinList = [SkinDefaults.Owned(p.skinId)];
            return Results.Json(response, global::PacketJson.Options);
        });
        return app;
    }
}
