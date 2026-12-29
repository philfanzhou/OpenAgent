using OpenAgent.Capabilities.Tests.TestDoubles;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Extensions.AI;
using Moq;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Files;
using OpenAgent.Contracts.Runtime;
using OpenAgent.Contracts.Security;
using OpenAgent.Contracts.Skills;
using OpenAgent.Application.Capabilities.Skill;
using OpenAgent.Capabilities.Security;
using Xunit;

namespace OpenAgent.Application.Tests.Capabilities;

public class AgentSkillsProviderFactoryTests
{
    private const string SkillName = "report-writer";

    [Fact]
    public async Task CreateAsync_MaterializesPackagesAndExposesScopedTools()
    {
        var fixture = new FactoryFixture();
        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync();

        RuntimeSkill skill = Assert.Single(runtime.Skills)!;
        Assert.Equal(SkillName, skill.Name);
        Assert.True(File.Exists(Path.Combine(skill.Path, "SKILL.md")), "materialized package must contain SKILL.md");

        AIFunction reader = GetTool(runtime, "read_skill_file");
        Assert.Contains(SkillName, reader.Description);
        Assert.Contains("Writes reports from templates.", reader.Description);
        // AIFunctionFactory 会把返回值包装为 JsonElement（字符串结果为 String 元素）。
        JsonElement markdownElement = Assert.IsType<JsonElement>(await reader.InvokeAsync(new AIFunctionArguments
        {
            ["skill"] = SkillName,
            ["path"] = "SKILL.md"
        }));
        string markdown = markdownElement.ValueKind == JsonValueKind.String
            ? markdownElement.GetString() ?? markdownElement.GetRawText()
            : markdownElement.GetRawText();
        Assert.Contains("Report writer", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateAsync_LaterPackageFailsValidation_ReleasesEarlierLeases()
    {
        string root = Directory.CreateTempSubdirectory("skill-lease-").FullName;
        try
        {
            var fixture = new FactoryFixture(cache: new SkillPackageCache(root));
            var broken = CatalogSkill("broken", []);
            broken.Sha256 = new string('0', 64);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.CreateRuntimeAsync(
                [CatalogSkill("first", []), broken], new SkillsConfig()));

            Assert.Contains("broken", error.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CreateAsync_MaterializesLegacyNestedIndexWithRootSkillMarkdown()
    {
        var fixture = new FactoryFixture();
        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync(nestedIndex: true);

        RuntimeSkill skill = Assert.Single(runtime.Skills)!;
        Assert.True(File.Exists(Path.Combine(skill.Path, "SKILL.md")),
            "legacy nested storage index must materialize with SKILL.md at the package root");

        AIFunction reader = GetTool(runtime, "read_skill_file");
        JsonElement markdownElement = Assert.IsType<JsonElement>(await reader.InvokeAsync(new AIFunctionArguments
        {
            ["skill"] = SkillName,
            ["path"] = "SKILL.md"
        }));
        string markdown = markdownElement.ValueKind == JsonValueKind.String
            ? markdownElement.GetString() ?? markdownElement.GetRawText()
            : markdownElement.GetRawText();
        Assert.Contains("Report writer", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadSkillFile_RejectsPathOutsidePackage()
    {
        var fixture = new FactoryFixture();
        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync();

        AIFunction reader = GetTool(runtime, "read_skill_file");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reader.InvokeAsync(new AIFunctionArguments
        {
            ["skill"] = SkillName,
            ["path"] = "../outside.md"
        }));
    }

    [Fact]
    public async Task CreateAsync_GenericAndOwnedCatalogSkills_NeedNoLegacyBinding()
    {
        var fixture = new FactoryFixture();
        SkillInstanceConfig[] catalog =
        [
            CatalogSkill("skill-generic", []),
            CatalogSkill("skill-owned", ["agent"]),
            CatalogSkill("skill-foreign", ["other-agent"]),
            CatalogSkill("skill-unassigned", null)
        ];

        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync(catalog, new SkillsConfig());

        Assert.Equal(["skill-generic", "skill-owned"], runtime.Skills.Select(skill => skill.Name).Order(StringComparer.Ordinal));
        AIFunction reader = GetTool(runtime, "read_skill_file");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await reader.InvokeAsync(new AIFunctionArguments
        {
            ["skill"] = "skill-foreign",
            ["path"] = "SKILL.md"
        }));
    }

    [Fact]
    public async Task CreateAsync_LegacyDirectory_OnlyUnboundResourcesBecomeGeneric()
    {
        var agents = new Moq.Mock<IAgentConfigRepository>();
        agents.Setup(a => a.ListAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<CancellationToken>()))
            .ReturnsAsync([new OpenAgent.Contracts.Models.AgentConfigEntity
            {
                AgentId = "other",
                Config = new AgentConfig { Mcp = new() { EnabledServerIds = ["legacy"] }, Skills = new() { EnabledSkills = ["legacy"] } }
            }]);
        var fixture = new FactoryFixture(agents.Object);
        await using var runtime = await fixture.CreateRuntimeAsync(
            [CatalogSkill("free", null), CatalogSkill("legacy", null)], new SkillsConfig());
        Assert.Equal("free", Assert.Single(runtime.Skills).Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAsync_UnclassifiedCatalogSkill_FollowsLegacyBinding(bool legacyBound)
    {
        // 未归类的目录项保持升级前的行为：只对旧绑定列表里点名的 Agent 可用。
        var fixture = new FactoryFixture();
        SkillsConfig config = new() { EnabledSkills = legacyBound ? ["skill-legacy"] : [] };

        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync([CatalogSkill("skill-legacy", null)], config);

        Assert.Equal(legacyBound ? 1 : 0, runtime.Skills.Count);
    }

    [Fact]
    public async Task CreateAsync_ReclassifiedCatalogSkill_IgnoresLegacyBinding()
    {
        // 归属改为其他 Agent 之后，旧绑定列表不再让目录项对本 Agent 可用。
        var fixture = new FactoryFixture();
        SkillsConfig config = new() { EnabledSkills = ["skill-moved"] };

        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync([CatalogSkill("skill-moved", ["other-agent"])], config);

        Assert.Empty(runtime.Skills);
    }

    [Fact]
    public async Task CreateAsync_AvailableCatalogSkill_ShadowsInlineInstanceWithSameId()
    {
        var fixture = new FactoryFixture();
        SkillsConfig config = new() { Instances = [FactoryFixture.NewInstance()] };

        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync(
            [FactoryFixture.CatalogSkill("skill-1", SkillName, [])], config);

        RuntimeSkill skill = Assert.Single(runtime.Skills);
        Assert.Equal(SkillName, skill.Name);
    }

    [Fact]
    public async Task CreateAsync_DisabledCatalogSkillBlocksTheOldInlineCopyUntilReenabled()
    {
        var skill = FactoryFixture.CatalogSkill("skill-1", SkillName, []);
        SkillsConfig config = new() { Instances = [FactoryFixture.NewInstance()] };
        skill.Enabled = false;
        await using var disabled = await new FactoryFixture().CreateRuntimeAsync([skill], config);
        Assert.Empty(disabled.Skills);
        Assert.DoesNotContain(disabled.Tools, tool => tool.Name == "read_skill_file");

        skill.Enabled = true;
        await using var enabled = await new FactoryFixture().CreateRuntimeAsync([skill], config);
        Assert.Equal(SkillName, Assert.Single(enabled.Skills).Name);
    }

    [Fact]
    public async Task CreateAsync_UnavailableCatalogSkill_KeepsInlineInstanceWithSameId()
    {
        var fixture = new FactoryFixture();
        SkillsConfig config = new() { Instances = [FactoryFixture.NewInstance()] };

        await using AgentSkillsRuntime runtime = await fixture.CreateRuntimeAsync(
            [FactoryFixture.CatalogSkill("skill-1", SkillName, null)], config);

        RuntimeSkill skill = Assert.Single(runtime.Skills);
        Assert.Equal(SkillName, skill.Name);
    }

    [Fact]
    public async Task CreateAsync_SelectionUsesSkillIdAndNeverGrantsOwnershipOrBypassesDisabledSkills()
    {
        var foreign = CatalogSkill("foreign", []);
        foreign.TenantId = "other";
        var disabled = CatalogSkill("disabled", []);
        disabled.Enabled = false;
        SkillInstanceConfig[] catalog =
        [
            CatalogSkill("generic", []), CatalogSkill("shared", ["agent", "other"]), CatalogSkill("unselected", []),
            CatalogSkill("legacy", null), CatalogSkill("unbound", null), CatalogSkill("private", ["other"]),
            FactoryFixture.CatalogSkill("different-id", "label", []), disabled
        ];
        var config = new SkillsConfig
        {
            EnabledSkills = ["legacy"],
            SelectedSkillIds = ["GENERIC", "generic", "shared", "unbound", "private", "copy", "label", "disabled",
                "inline", "restricted", "foreign"],
            Instances = [CatalogSkill("inline", null), CatalogSkill("restricted", ["other"]), foreign,
                CatalogSkill("PRIVATE", null), FactoryFixture.CatalogSkill("copy", "private", null),
                CatalogSkill("unbound", null), CatalogSkill("disabled", null)]
        };
        await using var selected = await new FactoryFixture().CreateRuntimeAsync(catalog, config);
        Assert.Equal(["generic", "shared", "inline"], selected.Skills.Select(item => item.Name));
        Assert.Equal(["legacy"], config.EnabledSkills);
        Assert.DoesNotContain("unselected", GetTool(selected, "read_skill_file").Description);

        config.SelectedSkillIds = ["LEGACY"];
        await using var legacy = await new FactoryFixture().CreateRuntimeAsync(catalog, config);
        Assert.Equal("legacy", Assert.Single(legacy.Skills).Name);
        config.SelectedSkillIds = [];
        var fixture = new FactoryFixture();
        await using var none = await fixture.CreateRuntimeAsync(catalog, config);
        Assert.Empty(none.Skills);
        Assert.Empty(none.Tools);
        Assert.Equal(0, fixture.Objects.ReadCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateAsync_SelectionsNeverReviveInlineCopiesOfOtherAgentsLegacySkills(bool explicitSelection)
    {
        var agents = new Mock<IAgentConfigRepository>();
        agents.Setup(item => item.ListAsync("tenant", It.IsAny<CancellationToken>())).ReturnsAsync(
            [new OpenAgent.Contracts.Models.AgentConfigEntity
            {
                AgentId = "other", Config = new() { Skills = new() { EnabledSkills = ["legacy"] } }
            }]);
        var fixture = new FactoryFixture(agents.Object);
        var config = new SkillsConfig
        {
            SelectedSkillIds = explicitSelection ? ["legacy", "alias"] : null,
            Instances = [CatalogSkill("LEGACY", null), FactoryFixture.CatalogSkill("alias", "legacy", null)]
        };
        await using var runtime = await fixture.CreateRuntimeAsync([CatalogSkill("legacy", null)], config);
        Assert.Empty(runtime.Skills);
        Assert.Equal(0, fixture.Objects.ReadCount);
    }

    [Fact]
    public async Task CreateAsync_DeniedSelectionIsNeverMaterialized()
    {
        var fixture = new FactoryFixture(authorized: false);
        await using var runtime = await fixture.CreateRuntimeAsync([CatalogSkill("denied", [])],
            new SkillsConfig { SelectedSkillIds = ["denied", "local"], Instances = [CatalogSkill("local", null)] });
        Assert.Empty(runtime.Skills);
        Assert.Empty(runtime.Tools);
        Assert.Equal(0, fixture.Objects.ReadCount);
    }

    private static SkillInstanceConfig CatalogSkill(string id, List<string>? agentIds) =>
        FactoryFixture.CatalogSkill(id, id, agentIds);

    private static AIFunction GetTool(AgentSkillsRuntime runtime, string name) =>
        Assert.IsAssignableFrom<AIFunction>(Assert.Single(runtime.Tools, tool => tool.Name == name));

    private sealed class FactoryFixture
    {
        internal RecordingFileObjectStore Objects { get; } = new();
        internal StubSkillCatalog Catalog { get; } = new();
        internal AgentUserContext User { get; } = new() { TenantId = "tenant", UserId = "user" };
        internal AgentSkillsProviderFactory Factory { get; }

        internal FactoryFixture(IAgentConfigRepository? agents = null, bool authorized = true, SkillPackageCache? cache = null)
        {
            var auth = new Mock<IAgentAuthorizationService>();
            auth.Setup(service => service.IsAuthorizedAsync(
                    It.IsAny<AgentAuthorizationRequest>(), It.IsAny<IAgentUserContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(authorized);
            Factory = new AgentSkillsProviderFactory(
                Objects,
                Catalog,
                auth.Object, cache, agents);
        }

        internal Task<AgentSkillsRuntime> CreateRuntimeAsync(bool nestedIndex = false) =>
            CreateRuntimeAsync([NewInstance()], new SkillsConfig { Instances = [NewInstance()] }, nestedIndex);

        internal Task<AgentSkillsRuntime> CreateRuntimeAsync(
            IReadOnlyList<SkillInstanceConfig> catalog,
            SkillsConfig config,
            bool nestedIndex = false)
        {
            RegisterPackage(nestedIndex);
            foreach (SkillInstanceConfig skill in catalog)
            {
                Catalog.Register(skill);
            }
            return Factory.CreateRuntimeAsync(
                "agent",
                new AgentConfig { Skills = config },
                User,
                CancellationToken.None);
        }

        // 目录条目共用同一个已物化的包，差别只在 Id、名称与归属。
        internal static SkillInstanceConfig CatalogSkill(string id, string name, List<string>? agentIds) => new()
        {
            TenantId = "tenant",
            Id = id,
            Name = name,
            Description = "Writes reports from templates.",
            Type = SkillTypes.AgentSkill,
            Enabled = true,
            ObjectKey = NewInstance().ObjectKey,
            PackageFormat = "directory",
            AgentIds = agentIds
        };

        internal static SkillInstanceConfig NewInstance() => new()
        {
            TenantId = "tenant",
            Id = "skill-1",
            Name = SkillName,
            Description = "Writes reports from templates.",
            Type = SkillTypes.AgentSkill,
            Enabled = true,
            ObjectKey = "files/tenants/" + FileObjectTenantScope.CreatePartition("tenant") + "/skill-packages/skill-1",
            PackageFormat = "directory"
        };

        private void RegisterPackage(bool nestedIndex)
        {
            SkillInstanceConfig instance = NewInstance();
            byte[] skillMd = Encoding.UTF8.GetBytes($"""
                ---
                name: {SkillName}
                description: Writes reports from templates.
                ---

                # Report writer

                Run scripts/analyze.py for analysis.
                """);
            byte[] script = Encoding.UTF8.GetBytes("print('analyze ran')\n");
            string baseKey = instance.ObjectKey!;
            // 归一化之前上传的记录原样保留 zip 的顶层包裹目录：SKILL.md 嵌套在包名目录下。
            string wrapper = nestedIndex ? SkillName + "/" : string.Empty;
            var index = new SkillPackageStorageIndex
            {
                TenantId = "tenant",
                Files =
                [
                    new SkillPackageStorageFile
                    {
                        RelativePath = wrapper + "SKILL.md",
                        ObjectKey = baseKey + "/0",
                        Sha256 = Convert.ToHexString(SHA256.HashData(skillMd)).ToLowerInvariant()
                    },
                    new SkillPackageStorageFile
                    {
                        RelativePath = wrapper + "scripts/analyze.py",
                        ObjectKey = baseKey + "/1",
                        Sha256 = Convert.ToHexString(SHA256.HashData(script)).ToLowerInvariant()
                    }
                ]
            };
            Objects.ContentsByKey[baseKey] = JsonSerializer.SerializeToUtf8Bytes(index);
            Objects.ContentsByKey[baseKey + "/0"] = skillMd;
            Objects.ContentsByKey[baseKey + "/1"] = script;
        }
    }

    private sealed class StubSkillCatalog : ISkillCatalog
    {
        private readonly List<SkillInstanceConfig> _skills = [];

        internal void Register(SkillInstanceConfig skill) => _skills.Add(skill);

        public Task<IReadOnlyList<SkillInstanceConfig>> ListAsync(
            string tenantId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SkillInstanceConfig>>(
                _skills.Where(skill => string.Equals(skill.TenantId, tenantId, StringComparison.Ordinal)).ToList());

        public Task<SkillInstanceConfig?> GetAsync(
            string tenantId,
            string skillId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_skills.FirstOrDefault(skill =>
                string.Equals(skill.TenantId, tenantId, StringComparison.Ordinal)
                && string.Equals(skill.Id, skillId, StringComparison.Ordinal)));
    }
}
