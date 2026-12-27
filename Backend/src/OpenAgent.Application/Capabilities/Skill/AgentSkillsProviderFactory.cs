using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Skills;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Capabilities.Security;
using OpenAgent.Application.Tooling.Abstractions;

namespace OpenAgent.Application.Capabilities.Skill;

/// <summary>
/// Materializes configured Agent Skills packages into cached directories and
/// exposes scoped platform tools for skill resources. The package bytes remain
/// in object storage; the process-level cache holds verified copies keyed by
/// content hash for the lifetime of the process, and turns hold leases so
/// active packages are never evicted.
/// </summary>
internal sealed class AgentSkillsProviderFactory(
    IFileObjectStore objectStore,
    ISkillCatalog catalog,
    IAgentAuthorizationService authorization,
    SkillPackageCache? cache = null,
    IAgentConfigRepository? agents = null) : IAgentFeatureFactory
{
    private readonly SkillPackageCache _cache = cache ?? SkillPackageCache.Shared;

    async Task<AgentFeature> IAgentFeatureFactory.CreateAsync(
        string agentId,
        AgentConfig config,
        IAgentUserContext user,
        CancellationToken cancellationToken)
    {
        AgentSkillsRuntime runtime = await CreateRuntimeAsync(agentId, config, user, cancellationToken).ConfigureAwait(false);
        return new AgentFeature
        {
            Skills = runtime.Skills,
            Tools = runtime.Tools,
            Resource = runtime
        };
    }

    internal async Task<AgentSkillsRuntime> CreateRuntimeAsync(
        string agentId,
        AgentConfig config,
        IAgentUserContext user,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SkillInstanceConfig> instances = await ResolveInstancesAsync(
            agentId,
            config.Skills,
            catalog, agents, config.TenantId == user.TenantId ? config.TurnBindings : null,
            user.TenantId,
            cancellationToken).ConfigureAwait(false);
        List<SkillPackageCache.Lease> leases = [];
        try
        {
            return await BuildRuntimeAsync(agentId, user, instances, leases, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // 只有成功返回的运行时才会由轮次释放。
            AgentSkillsRuntime.ReleaseLeases(leases);
            throw;
        }
    }

    private async Task<AgentSkillsRuntime> BuildRuntimeAsync(
        string agentId,
        IAgentUserContext user,
        IReadOnlyList<SkillInstanceConfig> instances,
        List<SkillPackageCache.Lease> leases,
        CancellationToken cancellationToken)
    {
        var skills = new List<RuntimeSkill>();
        List<string> descriptions = [];
        foreach (SkillInstanceConfig instance in instances.Where(IsEnabledObjectPackage))
        {
            // 可用集合已由 ResolveInstancesAsync 按归属与旧绑定判定，这里只做调用授权。
            if (!await authorization.IsAvailableAsync(
                    agentId,
                    AgentResourceType.Skill,
                    string.IsNullOrWhiteSpace(instance.Id) ? instance.Name : instance.Id,
                    user,
                    cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            string directoryName = GetPackageDirectoryName(instance.Name) ?? Guid.NewGuid().ToString("N");
            // 包目录来自进程级内容缓存：命中时零下载；未命中时在 staging 内下载 +
            // 校验后原子提交。租约在轮次存活期内保护目录不被淘汰；无包哈希的记录
            // 退回一次性目录，随租约释放删除。
            SkillPackageCache.Lease lease = await _cache.GetOrMaterializeAsync(
                instance.TenantId!,
                instance.ObjectKey!,
                instance.Sha256,
                (staging, token) => MaterializeAsync(instance, staging, token),
                cancellationToken).ConfigureAwait(false);
            leases.Add(lease);
            skills.Add(new RuntimeSkill(directoryName, lease.Path) { ContentHash = instance.Sha256 });
            descriptions.Add(string.IsNullOrWhiteSpace(instance.Description)
                ? directoryName
                : directoryName + " — " + instance.Description.Trim());
        }

        if (skills.Count == 0) return AgentSkillsRuntime.Empty;

        Dictionary<string, string> roots = skills.ToDictionary(
            skill => skill.Name, skill => skill.Path, StringComparer.Ordinal);
        List<AITool> tools = [CreateSkillFileReader(roots, descriptions)];

        return new AgentSkillsRuntime(skills, tools, leases);
    }

    /// <summary>
    /// 为已授权 Skill 提供限定在包目录内的读取能力。
    /// </summary>
    private static AIFunction CreateSkillFileReader(Dictionary<string, string> roots, IReadOnlyList<string> descriptions) =>
        AIFunctionFactory.Create(new SkillFileTarget(roots).ReadAsync,
            name: "read_skill_file",
            description: "Read SKILL.md or a supporting file from an enabled skill by skill name and package-relative path."
                + "\nEnabled skills:\n- " + string.Join("\n- ", descriptions));

    private sealed class SkillFileTarget(Dictionary<string, string> roots)
    {
        public async Task<string?> ReadAsync(string skill, string path, CancellationToken cancellationToken = default)
        {
            ResolveInPackage(roots, skill, path, out string full);
            return await File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false);
        }
    }

    private static string ResolveInPackage(Dictionary<string, string> roots, string skill, string path, out string full)
    {
        if (!roots.TryGetValue(skill, out string? root))
        {
            throw new InvalidOperationException($"Skill '{skill}' is not enabled for this agent.");
        }
        full = Path.GetFullPath(Path.Combine(root, path));
        string rooted = Path.GetFullPath(root);
        if (!full.StartsWith(rooted + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !string.Equals(full, rooted, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Skill path escapes the skill package.");
        }
        return root;
    }

    private static bool IsEnabledObjectPackage(SkillInstanceConfig instance) =>
        instance.Enabled
        && string.Equals(instance.Type, SkillTypes.AgentSkill, StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(instance.ObjectKey);

    /// <summary>
    /// The MAF file-skills source requires the parent directory of SKILL.md to be
    /// named exactly after the skill name, so materialize each package under a
    /// directory derived from <see cref="SkillInstanceConfig.Name"/> (which is taken
    /// from the SKILL.md frontmatter at upload). Falls back to a random directory
    /// when the name is missing or not directory-safe.
    /// </summary>
    private static string? GetPackageDirectoryName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9]+(?:-[a-z0-9]+)*$")
            ? name
            : null;

    /// <summary>
    /// 先按目录可用范围和历史归属过滤，再与当前 Agent 的选用清单取交集。
    /// 缺少清单的旧配置沿用自动加载规则。选用清单不参与推导目录归属。
    /// </summary>
    private static async Task<IReadOnlyList<SkillInstanceConfig>> ResolveInstancesAsync(
        string agentId,
        SkillsConfig config,
        ISkillCatalog catalog, IAgentConfigRepository? agents, LegacyBindings? legacy,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var selected = config.SelectedSkillIds?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(tenantId) || selected is { Count: 0 }) return [];

        var resolved = new List<SkillInstanceConfig>();
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? reserved = config.Instances.Count == 0 ? null : new(StringComparer.OrdinalIgnoreCase);
        var entries = await catalog.ListAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (legacy == null && agents != null && entries.Any(s => s.AgentIds == null && s.IsClassified != true))
            legacy = await LegacyBindings.LoadAsync(agents, tenantId, cancellationToken).ConfigureAwait(false);
        foreach (SkillInstanceConfig skill in entries)
        {
            if (!string.Equals(skill.TenantId, tenantId, StringComparison.Ordinal)) continue;
            bool available = AgentOwnership.IsAvailable(skill, agentId,
                legacy != null ? AgentOwnership.Allows(legacy.SkillOwners(skill), agentId)
                    : IsLegacyBound(config, skill.Id) || IsLegacyBound(config, skill.Name));
            // 不允许同 ID 或同名的旧副本补回受限目录项。仅无 Agent 仓储、无显式归属且
            // 未设置选用名单的旧宿主保留原有未归类条目回退。
            if (reserved != null && (available || selected != null || legacy != null || skill.AgentIds != null))
            {
                if (!string.IsNullOrWhiteSpace(skill.Id)) reserved.Add(skill.Id);
                if (!string.IsNullOrWhiteSpace(skill.Name)) reserved.Add(skill.Name);
            }
            if (available && (selected == null || selected.Contains(skill.Id)) && seen.Add(skill.Id))
                resolved.Add(skill);
        }

        foreach (SkillInstanceConfig inline in config.Instances)
        {
            if (!string.Equals(inline.TenantId, tenantId, StringComparison.Ordinal)
                || !string.Equals(inline.Type, SkillTypes.AgentSkill, StringComparison.OrdinalIgnoreCase)
                || reserved!.Contains(inline.Id) || reserved.Contains(inline.Name)
                || !AgentOwnership.IsAvailable(inline, agentId, legacyBound: true))
                continue;
            bool useInline = selected != null
                ? selected.Contains(inline.Id)
                : config.EnabledSkills.Count == 0 || IsLegacyBound(config, inline.Id) || IsLegacyBound(config, inline.Name);
            if (useInline && seen.Add(inline.Id)) resolved.Add(inline);
        }
        return resolved.AsReadOnly();
    }

    private static bool IsLegacyBound(SkillsConfig config, string? value) =>
        !string.IsNullOrEmpty(value) && config.EnabledSkills.Contains(value, StringComparer.OrdinalIgnoreCase);

    private async Task MaterializeAsync(
        SkillInstanceConfig instance,
        string packagePath,
        CancellationToken cancellationToken)
    {
        FileObjectTenantScope.EnsureTenantSharedSkillKey(instance.ObjectKey!, instance.TenantId);
        byte[] storedContent = await objectStore.ReadAsync(instance.ObjectKey!, cancellationToken).ConfigureAwait(false);
        VerifyHash(instance, storedContent);

        SkillPackageStorageIndex index;
        if (string.Equals(instance.PackageFormat, "directory", StringComparison.OrdinalIgnoreCase))
        {
            index = JsonSerializer.Deserialize<SkillPackageStorageIndex>(storedContent)
                ?? throw new InvalidOperationException($"Skill package '{instance.Id}' has an invalid storage index.");
            if (!string.Equals(index.TenantId, instance.TenantId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Skill package '{instance.Id}' belongs to another tenant.");
            }
            // 上传归一化之前存的记录可能还带着 zip 的顶层包裹目录（SKILL.md 嵌套）：
            // 物化时剥掉，使 SKILL.md 落在包根，符合 OpenCode 发现与 read_skill_file 的约定。
            AgentSkillPackageArchive.NormalizeStorageLayout(index.Files);
        }
        else
        {
            // Keep already-installed ZIP records readable during migration. New uploads
            // always use the directory format below.
            IReadOnlyList<SkillPackageFile> files = AgentSkillPackageArchive.ReadZipFiles(storedContent, cancellationToken);
            index = new SkillPackageStorageIndex
            {
                Files = files.Select((file, index) => new SkillPackageStorageFile
                {
                    RelativePath = file.RelativePath,
                    ObjectKey = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Sha256 = Convert.ToHexString(SHA256.HashData(file.Content)).ToLowerInvariant()
                }).ToList()
            };
            WriteFiles(index, files, packagePath);
            return;
        }

        foreach (SkillPackageStorageFile file in index.Files)
        {
            FileObjectTenantScope.EnsureTenantSharedSkillKey(file.ObjectKey, instance.TenantId);
            byte[] content = await objectStore.ReadAsync(file.ObjectKey, cancellationToken).ConfigureAwait(false);
            string actual = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            if (!string.Equals(actual, file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Skill package '{instance.Id}' file '{file.RelativePath}' failed its SHA-256 integrity check.");
            }

            AgentSkillPackageArchive.Materialize(
                [new SkillPackageStorageFile
                {
                    RelativePath = file.RelativePath,
                    ObjectKey = file.ObjectKey,
                    Sha256 = file.Sha256
                }],
                key => string.Equals(key, file.ObjectKey, StringComparison.Ordinal) ? content : [],
                packagePath);
        }
    }

    private static void WriteFiles(
        SkillPackageStorageIndex index,
        IReadOnlyList<SkillPackageFile> files,
        string packagePath)
    {
        var byKey = files
            .Select((file, index) => (Key: index.ToString(System.Globalization.CultureInfo.InvariantCulture), File: file))
            .ToDictionary(item => item.Key, item => item.File, StringComparer.Ordinal);
        AgentSkillPackageArchive.Materialize(
            index.Files,
            key => byKey[key].Content,
            packagePath);
    }

    private static void VerifyHash(SkillInstanceConfig instance, byte[] content)
    {
        if (string.IsNullOrWhiteSpace(instance.Sha256)) return;

        string actual = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
        if (!string.Equals(actual, instance.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Skill package '{instance.Id}' failed its SHA-256 integrity check.");
        }
    }
}
