using System.Security.Claims;
using System.Text.Json;
using API.Auth;
using API.Models;
using API.Services.Xray;
using API.Storage;

namespace API.Endpoints;

public static class UsersEndpoints
{
    private sealed class Log { }

    public static void MapUsersEndpoints(this IEndpointRouteBuilder builder)
    {
        var group = builder.MapGroup("/users").RequireAuthorization();

        group.MapGet("/", async (ClaimsPrincipal me, UserRepository repo, ILogger<Log> logger) =>
        {
            var users = (await repo.GetAllAsync()).Where(me.CanSee).ToList();
            logger.LogInformation("GET /users — {Count} users returned to {Admin}", users.Count, me.GetUsername());
            return Results.Ok(users);
        });

        group.MapPost("/", async (
            CreateUserRequest req,
            ClaimsPrincipal me,
            UserRepository repo,
            XrayRuntime xray,
            ILogger<Log> logger) =>
        {
            if (req.RoutingProfileId is not null)
                return Results.Json(new { error = "Routing assignment is not available until runtime integration is complete." }, statusCode: 503);
            var user = new User
            {
                Id = Guid.NewGuid().ToString(),
                Name = req.Name,
                Secret = Guid.NewGuid().ToString(),
                Quota = req.Quota,
                Expiry = req.Expiry,
                SingleConnection = req.SingleConnection,
                Enabled = req.Enabled,
                CreatedBy = me.GetUsername(),
            };
            await repo.AddAsync(user);
            await xray.UserAddedAsync(user);
            logger.LogInformation("POST /users — {Admin} created user {Name} id={Id} enabled={Enabled}",
                user.CreatedBy, user.Name, user.Id, user.Enabled);
            return Results.Created($"/users/{user.Id}", user);
        });

        group.MapPut("/{id}", async (
            string id,
            UpdateUserRequest req,
            ClaimsPrincipal me,
            UserRepository repo,
            XrayRuntime xray,
            ILogger<Log> logger) =>
        {
            logger.LogDebug("PUT /users/{Id}", id);
            var existing = await repo.GetByIdAsync(id);
            if (existing is null || !me.CanSee(existing))
            {
                logger.LogWarning("PUT /users/{Id} — not found", id);
                return Results.NotFound();
            }

            if (req.RoutingProfileId.ValueKind != JsonValueKind.Undefined &&
                req.RoutingProfileId.ValueKind != JsonValueKind.Null &&
                req.RoutingProfileId.ValueKind != JsonValueKind.String)
                return Results.BadRequest(new { error = "Invalid routing profile ID." });
            if (req.RoutingProfileId.ValueKind != JsonValueKind.Undefined &&
                (req.RoutingProfileId.ValueKind != JsonValueKind.Null || existing.RoutingProfileId is not null))
                return Results.Json(new { error = "Routing assignment is not available until runtime integration is complete." }, statusCode: 503);
            var wasEnabled = existing.Enabled;
            existing.Name = req.Name ?? existing.Name;
            existing.Quota = req.Quota;
            existing.Expiry = req.Expiry;
            existing.SingleConnection = req.SingleConnection ?? existing.SingleConnection;
            existing.Enabled = req.Enabled ?? existing.Enabled;
            await repo.UpdateAsync(existing);
            await xray.UserUpdatedAsync(existing, wasEnabled);
            logger.LogInformation("PUT /users/{Id} — updated, enabled={Enabled}", id, existing.Enabled);
            return Results.Ok(existing);
        });

        group.MapDelete("/{id}", async (
            string id,
            ClaimsPrincipal me,
            UserRepository repo,
            XrayRuntime xray,
            ILogger<Log> logger) =>
        {
            logger.LogDebug("DELETE /users/{Id}", id);
            var user = await repo.GetByIdAsync(id);
            if (user is null || !me.CanSee(user))
            {
                logger.LogWarning("DELETE /users/{Id} — not found", id);
                return Results.NotFound();
            }
            await repo.DeleteAsync(id);
            await xray.UserRemovedAsync(user);
            logger.LogInformation("DELETE /users/{Id} — deleted {Name}", id, user.Name);
            return Results.NoContent();
        });
    }

    public record CreateUserRequest(
        string Name,
        long? Quota,
        DateOnly? Expiry,
        bool SingleConnection,
        bool Enabled,
        string? RoutingProfileId = null);

    public record UpdateUserRequest(
        string? Name,
        long? Quota,
        DateOnly? Expiry,
        bool? SingleConnection,
        bool? Enabled,
        JsonElement RoutingProfileId = default);
}
