using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenAgent.Contracts.Conversation;

namespace OpenAgent.Contracts.Configuration;

/// <summary>
/// Represents the structured configuration data for the Agent runtime.
/// This model is decoupled from configuration sources (appsettings, db, etc.).
/// </summary>
public class AgentConfig
{
    [JsonIgnore]
    public LegacyBindings? TurnBindings { get; set; }

    public string TenantId { get; set; } = string.Empty;
    public string Instructions { get; set; } = string.Empty;
    public McpConfig Mcp { get; set; } = new();
    public RagConfig Rag { get; set; } = new();
    public SkillsConfig Skills { get; set; } = new();
    public ContextPolicy? ContextPolicy { get; set; }

    /// <summary>
    /// OpenCode 运行时的 Agent 级配置。Model 内嵌连接信息（endpoint/key/modelId），
    /// API 响应必须脱敏 ApiKey；为空时模型仍按请求的 llmProfileId 解析。
    /// </summary>
    public OpenCodeConfig OpenCode { get; set; } = new();
}

/// <summary>
/// OpenCode 运行时的 Agent 级模型配置；Model 为空表示未设置内嵌模型。
/// </summary>
public class OpenCodeConfig
{
    public OpenCodeModelConfig? Model { get; set; }

    /// <summary>
    /// Agent 的默认模型连接（租户 LlmProviderProfile 的 Id）。请求未显式选择模型时
    /// 优先使用；为空或引用的连接已不存在时回落到 Model。
    /// </summary>
    public string? DefaultLlmProfileId { get; set; }

    /// <summary>允许 generate_image 使用的连接。按顺序选择首个已授权项；空数组关闭。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ImageModelBinding>? ImageModels { get; set; }
}

/// <summary>Agent 级 OpenCode 模型连接；存储于 Agent 配置，响应脱敏 ApiKey。</summary>
public class OpenCodeModelConfig
{
    public string ModelId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public ApiFormat Format { get; set; } = ApiFormat.OpenAIChatCompletions;
    public double Temperature { get; set; } = 0.7;
    public int ContextTokens { get; set; }

    /// <summary>
    /// 内嵌模型的输入模态。为 Multimodal 时执行链路才会把图片附件送入模型；
    /// 缺省 Text 与 LlmProviderProfile 的默认一致，已有配置不受影响。
    /// </summary>
    public ModelModality Modality { get; set; } = ModelModality.Text;
}

/// <summary>The effective model connection used by one execution.</summary>
public class LlmConfig
{
    public string TenantId { get; set; } = string.Empty;
    public string Provider { get; set; } = string.Empty;
    public ApiFormat Format { get; set; } = ApiFormat.OpenAIChatCompletions;
    public string ModelId { get; set; } = "gpt-4o";
    public string ApiKey { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public double Temperature { get; set; } = 0.7;
    public int ContextTokens { get; set; }
    public ModelModality Modality { get; set; } = ModelModality.Text;
}

/// <summary>
/// A tenant-owned, selectable model connection saved by configuration management.
/// The profile is independent of Agents; API responses must redact its API key.
/// </summary>
public class LlmProviderProfile
{
    public string TenantId { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ApiFormat Format { get; set; } = ApiFormat.OpenAIChatCompletions;
    public string ModelId { get; set; } = string.Empty;
    public string Endpoint { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public double Temperature { get; set; } = 0.7;
    public int ContextTokens { get; set; }
    public ModelModality Modality { get; set; } = ModelModality.Text;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ApiFormat
{
    OpenAIChatCompletions,
    OpenAIResponses,
    AnthropicMessages,
    OpenAIImages
}

public static class ApiFormatExtensions
{
    /// <summary>图片生成连接仅供工具调用，不属于聊天模型或多模态输入。</summary>
    public static bool IsImageGeneration(this ApiFormat format) => format == ApiFormat.OpenAIImages;
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ModelModality
{
    Text,
    Multimodal
}

public class McpConfig
{
    /// <summary>当前 Agent 选用的服务名。缺省沿用旧规则，空列表不加载服务。不能反推资源的可用范围。</summary>
    public List<string>? SelectedServerIds { get; set; }
    public List<string> EnabledServerIds { get; set => field = value ?? []; } = [];

    [JsonConverter(typeof(McpServersConverter))]
    // Compatibility payload for configurations written before MCP profiles
    // became independent resources. New Agent configs should save IDs only.
    public List<McpServerConfig> Servers { get; set; } = new();
}

public class McpServerConfig
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Revision { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TokenHeader { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Token { get; set; }

    public async Task<McpCredential?> ResolveCredentialAsync(
        IAgentSecretResolver? secrets, string tenant, CancellationToken ct)
    {
        if (TokenHeader == null) return null;
        if (string.IsNullOrWhiteSpace(tenant) || secrets == null || Token == null || !Token.StartsWith("v1.", StringComparison.Ordinal))
            throw new InvalidOperationException("MCP Token 不可用，请重新配置。");
        string? value = await secrets.ResolveAsync(tenant, Token, ct).ConfigureAwait(false);
        return new McpCredential(TokenHeader, value ?? throw new InvalidOperationException("MCP Token 无法读取，请重新配置。"));
    }

    public string[] DisabledTools { get; set => field = value ?? []; } = [];
    public string TenantId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public McpServerType Type { get; set; } = McpServerType.Http;
    public string? ProtocolVersion { get; set; }

    /// <summary>归属的 Agent：空列表为通用，非空时仅名单内的 Agent 可用。为 null 时按旧绑定换算，无绑定即通用。规则见 <see cref="AgentOwnership"/>。</summary>
    public List<string>? AgentIds { get; set; }

    /// <summary>归属是否已被显式设定。为 null 表示保存于归属功能之前且尚未归类，仍沿用 Agent 的旧绑定列表。</summary>
    public bool? IsClassified { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum McpServerType
{
    SSE,
    Http
}

internal class McpServersConverter : JsonConverter<List<McpServerConfig>>
{
    public override List<McpServerConfig>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var result = new List<McpServerConfig>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndArray) break;

                if (reader.TokenType == JsonTokenType.String)
                {
                    var url = reader.GetString();
                    if (!string.IsNullOrEmpty(url))
                    {
                        result.Add(new McpServerConfig
                        {
                            Name = url.Replace("http://", "").Replace("https://", "").Split('/')[0],
                            Url = url,
                            Type = McpServerType.Http
                        });
                    }
                }
                else if (reader.TokenType == JsonTokenType.StartObject)
                {
                    var config = JsonSerializer.Deserialize<McpServerConfig>(ref reader, options);
                    if (config != null) result.Add(config);
                }
            }
            return result;
        }

        return new List<McpServerConfig>();
    }

    public override void Write(Utf8JsonWriter writer, List<McpServerConfig> value, JsonSerializerOptions options)
    {
        JsonSerializer.Serialize(writer, value, options);
    }
}

public class RagInstanceConfig
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Revision { get; set; }

    /// <summary>运行时解析密钥时使用独立副本，集合只读共享。</summary>
    public RagInstanceConfig Copy() => (RagInstanceConfig)MemberwiseClone();

    /// <summary>空数组为通用。旧版未写入此字段时仅原 Agent 可用。</summary>
    public List<string>? AgentIds { get; set; }

    public bool IsAvailableTo(string agentId, string sourceAgentId) =>
        AgentIds == null ? agentId == sourceAgentId : AgentIds.Count == 0 || AgentIds.Contains(agentId, StringComparer.Ordinal);

    /// <summary>同名实例按来源区分，客户端无需读取来源 Agent 的标识。选用键本身不授予权限。</summary>
    public string SelectionKey(string sourceAgentId) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new[] { sourceAgentId, Id.ToUpperInvariant() })));

    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string Type { get; set; } = RagAdapterType.RagFlow;
    public string CollectionName { get; set; } = "default";
    public string ApiEndpoint { get; set; } = string.Empty;
    public string ApiKeySecretRef { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public Dictionary<string, string>? AdapterConfig { get; set; }

    public List<string> AllowedUserIds { get; set; } = new();
    public List<string> AllowedGroups { get; set; } = new();
    public List<string> AllowedTenantIds { get; set; } = new();
    public List<string> AllowedRoles { get; set; } = new();
}

public static class RagAdapterType
{
    public const string RagFlow = "ragflow";
    public const string Qdrant = "qdrant";
}

public class RagConfig
{
    /// <summary>当前 Agent 选用的实例键。缺省沿用旧规则，空列表不检索任何实例。</summary>
    public List<string>? SelectedInstanceKeys { get; set; }
    public bool Enabled { get; set; } = false;
    public List<string> EnabledRagInstanceIds { get; set; } = new();
    public List<RagInstanceConfig> Instances { get; set; } = new();
}

public enum SkillPublishStatus
{
    Draft = 0,
    PendingReview = 1,
    Published = 2
}

public class SkillInstanceConfig : IJsonOnDeserializing
{
    public SkillPublishStatus Status { get; set; } = SkillPublishStatus.Draft;
    public string CurrentVersion { get; set; } = "1";

    // 老目录没有发布字段，读取为已发布。JSON 携带的显式状态会覆盖此初值。
    void IJsonOnDeserializing.OnDeserializing() => Status = SkillPublishStatus.Published;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanEditDefinition { get; private set; }

    /// <summary>仅在管理响应的副本上标记权限，避免将请求范围写入目录。</summary>
    public SkillInstanceConfig ForViewer(IReadOnlyList<string> owners, IReadOnlySet<string> accessible)
    {
        var view = (SkillInstanceConfig)MemberwiseClone();
        view.AgentIds = owners.Where(accessible.Contains).ToList();
        view.CanEditDefinition = owners.All(accessible.Contains);
        return view;
    }

    public string TenantId { get; set; } = string.Empty;
    [JsonPropertyName("skillId")]
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string Description { get; set; } = string.Empty;
    public string ParametersJsonSchema { get; set; } = string.Empty;
    public string Type { get; set; } = SkillTypes.AgentSkill;
    public string Source { get; set; } = "Local";
    public string SourceType { get; set; } = SkillSourceTypes.ObjectStorage;
    public string? SourceId { get; set; }
    public string? PackageFileName { get; set; }
    public string? PackageFormat { get; set; }
    public string? ObjectKey { get; set; }
    public string? Sha256 { get; set; }
    public int ResourceCount { get; set; }

    public List<string> AllowedUserIds { get; set; } = new();
    public List<string> AllowedGroups { get; set; } = new();
    public List<string> AllowedTenantIds { get; set; } = new();
    public List<string> AllowedRoles { get; set; } = new();

    /// <summary>目录项归属的 Agent：空列表为通用，非空为专属；为 null 时按旧绑定换算，无绑定即通用。规则见 <see cref="AgentOwnership"/>。</summary>
    public List<string>? AgentIds { get; set; }

    /// <summary>归属是否已被显式设定。为 null 表示保存于归属功能之前且尚未归类，仍沿用 Agent 的旧绑定列表。</summary>
    public bool? IsClassified { get; set; }
}

public static class SkillTypes
{
    public const string AgentSkill = "AgentSkill";
}

public static class SkillSourceTypes
{
    public const string ObjectStorage = "ObjectStorage";
    public const string PostgreSql = "PostgreSql";
    public const string Redis = "Redis";
}

public class SkillsConfig
{
    /// <summary>当前 Agent 选用的 Skill ID。缺省沿用旧规则，空列表不加载 Skill。</summary>
    public List<string>? SelectedSkillIds { get; set; }
    public List<string> EnabledSkills { get; set => field = value ?? []; } = [];
    public List<SkillInstanceConfig> Instances { get; set; } = new();
}
