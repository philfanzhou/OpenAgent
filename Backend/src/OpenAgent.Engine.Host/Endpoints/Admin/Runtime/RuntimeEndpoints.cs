using OpenAgent.Contracts.Configuration;
using OpenAgent.Engine.Hosting.Errors;
using OpenAgent.Engine.Host.Endpoints;

namespace OpenAgent.Engine.Host.Endpoints.Admin.Runtime;

internal static class RuntimeEndpoints
{
    internal static void MapRuntimeEndpoints(this IEndpointRouteBuilder endpoints)
    {
        RouteGroupBuilder group = endpoints.MapGroup("/api/v1/admin/runtimes").RequireAuthorization();
        group.MapGet("", async (IRuntimeProfileRepository repository, HttpContext context, CancellationToken ct) =>
        {
            var saved = await repository.ListAsync(Tenant(context), ct).ConfigureAwait(false);
            foreach (var legacy in saved.Where(item => RuntimeProfile.IsBuiltIn(item.Id)))
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RuntimeProfiles")
                    .LogWarning("Saved runtime {RuntimeId} conflicts with a built-in id. Recreate the profile under a custom id.", legacy.Id);
            var configured = context.RequestServices.GetService<OpenAgent.Contracts.Runtime.IConfiguredRuntimeProfiles>();
            RuntimeProfile[] profiles = [RuntimeProfile.OpenCode(), .. configured?.ListForTenant(Tenant(context)) ?? [],
                .. saved.Where(item => !RuntimeProfile.IsBuiltIn(item.Id))];
            return TypedResults.Ok(profiles);
        });
        group.MapPut("/{id}", async (string id, RuntimeProfile profile, bool? createOnly,
            IRuntimeProfileRepository repository, HttpContext context, CancellationToken ct) =>
        {
            if (RuntimeProfile.IsBuiltIn(id))
                return Results.Problem(AgentProblemDetails.Invalid("内置运行时不允许修改或删除。", context));
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(profile.Name)
                || profile.Provider != "OpenCode" || profile.TurnTimeoutSeconds is < 1 or > 86400)
            {
                return Results.Problem(AgentProblemDetails.Invalid("Only OpenCode is enabled. Runtime name and a timeout between 1 and 86400 seconds are required.", context));
            }
            profile.Id = id;
            if (!await repository.SaveAsync(Tenant(context), profile, createOnly == true, ct).ConfigureAwait(false))
                return Results.Problem(AgentProblemDetails.Conflict("运行时 ID 已存在，请更换 ID 或编辑已有运行时。", context));
            return Results.Ok(profile);
        });
        group.MapDelete("/{id}", async (string id, IRuntimeProfileRepository repository, HttpContext context, CancellationToken ct) =>
        {
            if (RuntimeProfile.IsBuiltIn(id))
                return Results.Problem(AgentProblemDetails.Invalid("内置运行时不允许修改或删除。", context));
            return await repository.DeleteAsync(Tenant(context), id, ct).ConfigureAwait(false)
                ? Results.NoContent() : Results.NotFound();
        });
    }

    private static string Tenant(HttpContext context) =>
        AgentEndpointRequestMapper.RequireTenant(context);
}
