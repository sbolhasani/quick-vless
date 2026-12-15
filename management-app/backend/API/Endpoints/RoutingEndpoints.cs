using API.Auth;
using API.Models;
using API.Services.Xray;
using API.Storage;

namespace API.Endpoints;

public static class RoutingEndpoints
{
    public static void MapRoutingEndpoints(this IEndpointRouteBuilder builder)
    {
        var group = builder.MapGroup("/routing").RequireAuthorization();
        group.MapGet("/options", async (XrayRuntime runtime, RoutingProfileRepository repo) =>
            runtime.RoutingReady
                ? Results.Ok((await repo.ReadAsync()).Select(p => new { p.Id, p.Name }))
                : Unavailable());
        var admin = group.MapGroup("").RequireAuthorization(AdminRoles.SuperAdminPolicy);
        admin.MapGet("/profiles", async (XrayRuntime runtime, RoutingProfileRepository repo) =>
            runtime.RoutingReady ? Results.Ok(await repo.ReadAsync()) : Unavailable());
        admin.MapGet("/categories", (XrayRuntime runtime) =>
            runtime.RoutingReady
                ? Results.Ok(runtime.RoutingCategories.Values.Select(c => new { c.Id, c.Name, c.Source, c.File, c.Country }))
                : Unavailable());
        admin.MapPost("/profiles", (RoutingProfile input, XrayRuntime runtime, CancellationToken ct) =>
            Change(runtime, previous => [.. previous, input with { Id = Guid.NewGuid().ToString() }], ct));
        admin.MapPut("/profiles/{id}", (string id, RoutingProfile input, XrayRuntime runtime, CancellationToken ct) =>
            Change(runtime, previous =>
            {
                if (!previous.Any(p => p.Id == id)) throw new KeyNotFoundException();
                return previous.Select(p => p.Id == id ? input with { Id = id } : p).ToArray();
            }, ct));
        admin.MapDelete("/profiles/{id}", (string id, XrayRuntime runtime, CancellationToken ct) =>
            Change(runtime, previous =>
            {
                if (id == "default") throw new InvalidOperationException("Default cannot be deleted.");
                if (!previous.Any(p => p.Id == id)) throw new KeyNotFoundException();
                return previous.Where(p => p.Id != id).ToArray();
            }, ct));
    }

    private static IResult Unavailable() => Results.Json(new { error = "Routing is unavailable." }, statusCode: 503);

    private static async Task<IResult> Change(XrayRuntime runtime, Func<RoutingProfile[], RoutingProfile[]> change, CancellationToken ct)
    {
        if (!runtime.RoutingReady) return Unavailable();
        try
        {
            await runtime.ReplaceRoutingProfilesAsync(change, ct);
            return Results.NoContent();
        }
        catch (ArgumentException ex) when (ex.Message == "Routing profile is still assigned to a user or unknown.") { return Results.Conflict(new { error = ex.Message }); }
        catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidOperationException ex) when (ex.Message is "Default cannot be deleted." or "Routing profile is still assigned to a user.")
        { return Results.Conflict(new { error = ex.Message }); }
        catch (Exception) { return Results.Json(new { error = "Routing change could not be applied." }, statusCode: 503); }
    }
}
