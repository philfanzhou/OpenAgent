using OpenAgent.Capabilities.Security;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;

namespace OpenAgent.Capabilities.Files.Tools.Images;

/// <summary>审批前只保留目标快照，不把密钥放入工具闭包。</summary>
internal sealed record ImageModelChoice(
    string ProfileId, string ModelId, string Endpoint, ApiFormat Format, string[] Sizes)
{
    internal bool Matches(LlmProviderProfile? profile, string tenantId) =>
        profile != null && profile.TenantId == tenantId && profile.Id == ProfileId
        && profile.ModelId == ModelId && profile.Endpoint == Endpoint && profile.Format == Format;
}

internal sealed class ImageModelResolver(
    IAgentAuthorizationService authorization,
    IEnumerable<IImageGenerationProvider> providers,
    IAgentSecretResolver? secrets = null,
    ILlmConfigRepository? profiles = null,
    IAgentConfigRepository? agents = null)
{
    private readonly Dictionary<ApiFormat, IImageGenerationProvider> _providers =
        providers.ToDictionary(provider => provider.Format);

    internal async Task<IReadOnlyList<ImageModelChoice>> DiscoverAsync(
        string agentId, AgentConfig config, IAgentUserContext user, CancellationToken ct)
    {
        if (secrets == null || profiles == null || agents == null || config.OpenCode?.ImageModels is not { Count: > 0 } bindings
            || !ImageModelBinding.AreValid(bindings)) return [];

        // 同聊天模型目录，发现阶段读取未解密的配置。按 Agent 绑定顺序筛选可调用的连接。
        var catalog = await profiles.ListAsync(config.TenantId, ct).ConfigureAwait(false);
        List<ImageModelChoice> choices = [];
        foreach (ImageModelBinding binding in bindings)
        {
            var profile = catalog.FirstOrDefault(p => p.TenantId == config.TenantId && p.Id == binding.ProfileId);
            if (profile == null || !profile.Format.IsImageGeneration() || !_providers.TryGetValue(profile.Format, out var provider)
                || string.IsNullOrWhiteSpace(profile.ModelId)
                || !provider.IsValidEndpoint(profile.Endpoint))
                continue;

            ImageModelChoice choice = new(profile.Id, profile.ModelId, profile.Endpoint, profile.Format, [.. binding.Sizes]);
            if (await CanInvokeAsync(agentId, choice, user, ct).ConfigureAwait(false)) choices.Add(choice);
        }
        return choices;
    }

    internal async Task<byte[]?> GenerateAsync(string agentId, string tenantId, IAgentUserContext user,
        ImageModelChoice choice, string size, string prompt, CancellationToken ct)
    {
        // 审批期间可能撤权、解绑或修改目标。禁止静默改用其他模型或地址。
        if (secrets == null || profiles == null || agents == null || !user.IsAuthenticated || user.TenantId != tenantId
            || !await CanInvokeAsync(agentId, choice, user, ct).ConfigureAwait(false)) return null;

        var agent = await agents.GetAsync(tenantId, agentId, ct).ConfigureAwait(false);
        if (agent == null || agent.AgentId != agentId || agent.TenantId != tenantId
            || agent.Config.OpenCode?.ImageModels is not { } current || !ImageModelBinding.AreValid(current)
            || !current.Any(b => b.ProfileId == choice.ProfileId && b.Sizes.Contains(size))) return null;

        var stored = await profiles.GetAsync(tenantId, choice.ProfileId, ct).ConfigureAwait(false);
        if (stored == null || !choice.Matches(stored, tenantId)) return null;
        // Resolve the key from the exact row we validated, independent of the chat profile cache.
        string? key = null;
        if (!string.IsNullOrEmpty(stored.ApiKey))
        {
            key = await secrets.ResolveAsync(tenantId, stored.ApiKey, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(key)) return null;
        }
        var profile = new LlmProviderProfile
        {
            TenantId = tenantId, Id = choice.ProfileId, ModelId = choice.ModelId,
            Endpoint = choice.Endpoint, Format = choice.Format, ApiKey = key ?? string.Empty
        };
        return await _providers[choice.Format].GenerateAsync(profile, prompt, size, ct).ConfigureAwait(false);
    }

    private Task<bool> CanInvokeAsync(string agentId, ImageModelChoice choice, IAgentUserContext user, CancellationToken ct) =>
        authorization.IsAuthorizedAsync(new(agentId, AgentResourceType.Model,
            $"{choice.ProfileId}/{choice.ModelId}", "invoke"), user, ct);
}
