using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Models;
using OpenAgent.Framework.Entities;

namespace OpenAgent.Framework.Configuration;

internal sealed class AgentConfigRepository(
    IDbContextFactory<OpenAgentDbContext> contexts) : IAgentConfigRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public async Task<AgentConfigEntity?> GetAsync(
        string tenantId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ValidateTenantId(tenantId);
        ValidateAgentId(agentId);
        await using OpenAgentDbContext database = await contexts
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        AgentConfigurationEntity? entity = await database.AgentConfigurations
            .AsNoTracking()
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.AgentId == agentId,
                cancellationToken)
            .ConfigureAwait(false);
        if (entity == null && agentId == "default")
            entity = await CreateDefaultAsync(database, tenantId, cancellationToken).ConfigureAwait(false);
        return entity == null ? null : Map(entity);
    }

    public async Task<IReadOnlyList<AgentConfigEntity>> ListAsync(
        string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        var entities = await ListRowsAsync(tenantId, summariesOnly: false, cancellationToken).ConfigureAwait(false);
        return entities.Select(Map).ToList().AsReadOnly();
    }

    public async Task<IReadOnlyList<AgentSummary>> ListSummariesAsync(
        string tenantId, CancellationToken cancellationToken = default)
    {
        ValidateTenantId(tenantId);
        var entities = await ListRowsAsync(tenantId, summariesOnly: true, cancellationToken).ConfigureAwait(false);
        return entities.Select(item =>
        {
            var model = JsonSerializer.Deserialize<OpenCodeConfig>(item.OpenCodeJson, JsonOptions);
            return new AgentSummary
            {
                TenantId = item.TenantId,
                AgentId = item.AgentId,
                Name = item.Name,
                Description = item.Description,
                Status = (int)item.Status,
                CurrentVersion = item.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                HasEmbeddedModel = model?.Model != null,
                DefaultLlmProfileId = model?.DefaultLlmProfileId
            };
        }).ToArray();
    }

    private async Task<List<AgentConfigurationEntity>> ListRowsAsync(
        string? tenantId, bool summariesOnly, CancellationToken cancellationToken)
    {
        await using OpenAgentDbContext database = await contexts
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        IQueryable<AgentConfigurationEntity> query = database.AgentConfigurations.AsNoTracking();
        if (tenantId != null)
        {
            query = query.Where(item => item.TenantId == tenantId);
        }

        query = query.OrderBy(item => item.AgentId);
        if (summariesOnly)
        {
            query = query.Select(item => new AgentConfigurationEntity
            {
                TenantId = item.TenantId,
                AgentId = item.AgentId,
                Name = item.Name,
                Description = item.Description,
                Status = item.Status,
                Version = item.Version,
                OpenCodeJson = item.OpenCodeJson
            });
        }

        List<AgentConfigurationEntity> entities = await query.ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (tenantId != null && entities.All(item => item.AgentId != "default"))
        {
            ValidateTenantId(tenantId);
            entities.Add(await CreateDefaultAsync(database, tenantId, cancellationToken).ConfigureAwait(false));
            entities.Sort((left, right) => string.CompareOrdinal(left.AgentId, right.AgentId));
        }
        return entities;
    }

    public async Task<AgentConfigEntity?> UpsertAsync(
        string tenantId,
        string agentId,
        AgentConfigEntity entity,
        string? expectedVersion,
        CancellationToken cancellationToken = default)
    {
        ValidateTenantId(tenantId);
        ValidateAgentId(agentId);
        ArgumentNullException.ThrowIfNull(entity);
        ValidateNoInlineSecrets(entity);
        string entityTenantId = ResolveTenant(entity);
        if (!string.IsNullOrWhiteSpace(entityTenantId)
            && !string.Equals(entityTenantId, tenantId, StringComparison.Ordinal))
        {
            throw new ArgumentException("Agent tenant id does not match the storage scope.", nameof(entity));
        }

        await using OpenAgentDbContext database = await contexts
            .CreateDbContextAsync(cancellationToken)
            .ConfigureAwait(false);
        AgentConfigurationEntity? current = await database.AgentConfigurations
            .SingleOrDefaultAsync(
                item => item.TenantId == tenantId && item.AgentId == agentId,
                cancellationToken)
            .ConfigureAwait(false);

        string? currentVersion = current?.Version.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(expectedVersion) ? current != null
            : !string.Equals(currentVersion, expectedVersion, StringComparison.Ordinal))
        {
            return null;
        }

        long nextVersion = current == null ? 1 : checked(current.Version + 1);
        Stamp(entity, agentId, tenantId, nextVersion);
        if (current == null)
        {
            current = new AgentConfigurationEntity { AgentId = agentId, TenantId = tenantId };
            database.AgentConfigurations.Add(current);
        }
        current.Name = entity.Name;
        current.Description = entity.Description;
        current.Status = entity.Status;
        current.Instructions = entity.Config.Instructions;
        current.ContextPolicyJson = entity.Config.ContextPolicy == null
            ? null : JsonSerializer.Serialize(entity.Config.ContextPolicy, JsonOptions);
        current.McpJson = JsonSerializer.Serialize(entity.Config.Mcp, JsonOptions);
        current.RagJson = JsonSerializer.Serialize(entity.Config.Rag, JsonOptions);
        current.OpenCodeJson = JsonSerializer.Serialize(entity.Config.OpenCode, JsonOptions);
        current.SkillsJson = JsonSerializer.Serialize(entity.Config.Skills, JsonOptions);
        current.Version = nextVersion;
        current.UpdatedAt = DateTimeOffset.UtcNow;

        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return Map(current);
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException postgres
            && postgres.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return null;
        }
    }

    private static async Task<AgentConfigurationEntity> CreateDefaultAsync(
        OpenAgentDbContext database, string tenantId, CancellationToken cancellationToken)
    {
        AgentConfigurationEntity agent = new()
        {
            TenantId = tenantId,
            AgentId = "default",
            Name = "默认助手",
            McpJson = JsonSerializer.Serialize(new McpConfig { SelectedServerIds = [] }, JsonOptions),
            SkillsJson = JsonSerializer.Serialize(new SkillsConfig { SelectedSkillIds = [] }, JsonOptions),
            RagJson = JsonSerializer.Serialize(new RagConfig { SelectedInstanceKeys = [] }, JsonOptions),
            Instructions = "You are a helpful general-purpose assistant.",
            Status = AgentPublishStatus.Published,
            Version = 1,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        database.AgentConfigurations.Add(agent);
        try
        {
            await database.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return agent;
        }
        catch (DbUpdateException exception) when (
            exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another request initialized this tenant first. Keep its bindings.
            return await database.AgentConfigurations.AsNoTracking()
                .SingleAsync(item => item.TenantId == tenantId && item.AgentId == "default", cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static AgentConfigEntity Map(AgentConfigurationEntity entity)
    {
        AgentConfigEntity config = new()
        {
            AgentId = entity.AgentId,
            TenantId = entity.TenantId,
            Name = entity.Name,
            Description = entity.Description,
            Status = entity.Status,
            CurrentVersion = entity.Version.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Config = new AgentConfig
            {
                TenantId = entity.TenantId,
                Instructions = entity.Instructions,
                ContextPolicy = entity.ContextPolicyJson == null ? null
                    : JsonSerializer.Deserialize<ContextPolicy>(entity.ContextPolicyJson, JsonOptions),
                Mcp = JsonSerializer.Deserialize<McpConfig>(entity.McpJson, JsonOptions) ?? new(),
                Rag = JsonSerializer.Deserialize<RagConfig>(entity.RagJson, JsonOptions) ?? new(),
                OpenCode = JsonSerializer.Deserialize<OpenCodeConfig>(entity.OpenCodeJson, JsonOptions) ?? new(),
                Skills = JsonSerializer.Deserialize<SkillsConfig>(entity.SkillsJson, JsonOptions) ?? new()
            }
        };
        ValidateNoInlineSecrets(config);
        return config;
    }

    private static void Stamp(
        AgentConfigEntity entity,
        string agentId,
        string tenantId,
        long version)
    {
        entity.AgentId = agentId;
        entity.TenantId = tenantId;
        entity.Config.TenantId = tenantId;
        entity.CurrentVersion = version.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string ResolveTenant(AgentConfigEntity entity) =>
        string.IsNullOrWhiteSpace(entity.TenantId)
            ? entity.Config.TenantId
            : entity.TenantId;

    private static void ValidateAgentId(string agentId)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            throw new ArgumentException("Agent id is required.", nameof(agentId));
        }
    }

    private static void ValidateTenantId(string tenantId)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            throw new ArgumentException("Tenant id is required.", nameof(tenantId));
        }
    }

    private static void ValidateNoInlineSecrets(AgentConfigEntity entity)
    {
        if (entity.Config.Rag.Instances.Any(instance =>
                !string.IsNullOrWhiteSpace(instance.ApiKey)
                && !instance.ApiKey.StartsWith("v1.", StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                "Agent configuration must persist API keys through the encrypted configuration service.",
                nameof(entity));
        }
    }
}
