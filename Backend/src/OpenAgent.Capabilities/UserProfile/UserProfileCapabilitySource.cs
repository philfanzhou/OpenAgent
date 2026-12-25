using System.Security.Claims;
using System.Text.Json;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.UserProfile;

internal sealed class UserProfileCapabilitySource : ICapabilitySource
{
    private const string Name = "get_current_user_profile";
    private const string Description =
        "Get the username, email, and tenant of the current authenticated user. "
        + "This function takes no arguments and cannot query another user.";
    private const string ParametersJsonSchema =
        """{"type":"object","properties":{},"additionalProperties":false}""";

    public Task<IReadOnlyList<CapabilityDefinition>> DiscoverAsync(
        string agentId,
        AgentConfig config,
        IAgentUserContext user,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<CapabilityDefinition> definitions = !user.IsAuthenticated
            ? []
            :
            [
                new CapabilityDefinition(
                    Name,
                    Description,
                    ParametersJsonSchema,
                    AgentResourceType.Function,
                    Name,
                    (_, _) => Task.FromResult<ToolResult>(SerializeProfile(user)),
                    Concurrency: ToolConcurrency.ReadOnly)
            ];
        return Task.FromResult(definitions);
    }

    private static string SerializeProfile(IAgentUserContext user) => JsonSerializer.Serialize(new
    {
        username = ReadClaim(user.Claims, "preferred_username", "username", "name", ClaimTypes.Name),
        email = ReadClaim(user.Claims, "email", ClaimTypes.Email),
        tenantId = user.TenantId
    });

    private static string? ReadClaim(IReadOnlyDictionary<string, string> claims, params string[] keys) =>
        keys.Select(key => claims.GetValueOrDefault(key)).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
