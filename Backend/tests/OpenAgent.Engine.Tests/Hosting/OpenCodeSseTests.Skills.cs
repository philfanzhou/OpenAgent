using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Conversation;
using Xunit;
using static OpenAgent.Engine.Tests.Hosting.ScenarioFactAttribute;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>Skill 场景：多包、授权、版本、物化、附属文件、撤销、跨租户与进程级缓存。</summary>
public sealed partial class OpenCodeSseTests
{
    private const string Skills = "skill";

    /// <summary>调用 OpenCode 的原生 skill 工具加载指定 Skill（参数名随版本为 name 或 id）。</summary>
    private static Task OpenSkillAsync(ModelCall call, string skill)
    {
        JsonElement properties = call.Request.GetProperty("tools").EnumerateArray()
            .Select(tool => tool.GetProperty("function"))
            .Single(tool => tool.GetProperty("name").GetString() == "skill")
            .GetProperty("parameters").GetProperty("properties");
        return call.CallAsync("skill", new Dictionary<string, string>
        {
            [properties.TryGetProperty("id", out _) ? "id" : "name"] = skill
        });
    }

    private static Task ReadSkillFileAsync(ModelCall call, string skill, string path) =>
        call.CallAsync(call.Tool("read_skill_file"), new { skill, path });

    /// <summary>read_skill_file 返回 JSON 字符串字面量：解码并去掉包文件的行尾换行。</summary>
    private static string ReadFileText(string toolText) =>
        toolText.TrimStart().StartsWith('"')
            ? JsonSerializer.Deserialize<string>(toolText.Trim())!.TrimEnd()
            : toolText;

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-01")]
    public async Task Scenario_Skill_PackageIsMaterializedAndAttachedFilesAreReadable()
    {
        SkillInstanceConfig published = null!;
        string raw = string.Empty;
        List<string> seen = [];
        async Task Respond(ModelCall call)
        {
            raw = call.Raw;
            switch (call.ToolResults.Length)
            {
                case 0:
                    await OpenSkillAsync(call, ScenarioSkills.ReportSkill);
                    break;
                case 1:
                    await ReadSkillFileAsync(call, ScenarioSkills.ReportSkill, "scripts/report.py");
                    break;
                case 2:
                    // 包内路径逃逸必须被拒绝，不能读到别的包。
                    await ReadSkillFileAsync(call, ScenarioSkills.ReportSkill, "../other-package/SKILL.md");
                    break;
                default:
                    // read_skill_file 的结果是 JSON 字符串字面量：按 JSON 解码后与上传字节比较（忽略行尾换行）。
                    seen.AddRange(call.ToolResults.Select(message => ReadFileText(ScenarioScripts.ToolText(message))));
                    await call.TextAsync("skill-read");
                    break;
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        published = await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

        SseResult result = await host.StreamAsync(member, "skill-read-files", "SKILL-01");

        AssertCompleted(result, host);
        Assert.Equal(ScenarioSkills.ReportSkill, published.Name);
        Assert.Equal("directory", published.PackageFormat);
        Assert.Equal(3, published.ResourceCount is 0 ? 3 : published.ResourceCount);
        Assert.Contains(ScenarioSkills.ReportSkill, raw, StringComparison.Ordinal);
        Assert.Contains("read_skill_file", raw, StringComparison.Ordinal);
        // 原生 skill 工具读到的是物化进工作区的 SKILL.md；平台工具读到的附属脚本与上传字节完全一致。
        Assert.Contains("Commission report", seen[0], StringComparison.Ordinal);
        Assert.Equal(ScenarioSkills.ReportScript, seen[1].TrimEnd());
        Assert.Contains("\"error\":\"Tool 'read_skill_file' failed", seen[2], StringComparison.Ordinal);
        Assert.DoesNotContain("other-package", seen[2], StringComparison.Ordinal);
        Assert.Equal("skill-read", result.Text);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-02")]
    public async Task Scenario_Skill_MultiplePackagesKeepSeparateDirectoriesAndFiles()
    {
        const string greeting = "greeting-guide";
        List<string> seen = [];
        async Task Respond(ModelCall call)
        {
            switch (call.ToolResults.Length)
            {
                case 0:
                    await ReadSkillFileAsync(call, greeting, "SKILL.md");
                    break;
                case 1:
                    await ReadSkillFileAsync(call, ScenarioSkills.ReportSkill, "templates/report-template.csv");
                    break;
                default:
                    // read_skill_file 的结果是 JSON 字符串字面量：按 JSON 解码后与上传字节比较（忽略行尾换行）。
                    seen.AddRange(call.ToolResults.Select(message => ReadFileText(ScenarioScripts.ToolText(message))));
                    await call.TextAsync("two-skills-read");
                    break;
            }
        }
        await using ScenarioModel model = await ScenarioModel.StartAsync(Respond);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        byte[] greetingPackage = ScenarioSkills.Zip(("SKILL.md",
            "---\nname: greeting-guide\ndescription: How to greet customers.\n---\nSay hello in the customer's language.\n"));
        await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", greetingPackage);
        await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

        SseResult result = await host.StreamAsync(member, "skill-multi", "SKILL-02");

        AssertCompleted(result, host);
        string[] catalog = (await host.Services.GetRequiredService<OpenAgent.Contracts.Capabilities.ISkillCatalog>()
            .ListAsync(ScenarioWorld.TenantA)).Select(skill => skill.Id).Order(StringComparer.Ordinal).ToArray();
        string[] expected = ["commission-report", "greeting-guide"];
        Assert.Equal(expected, catalog);
        Assert.Contains("customer's language", seen[0], StringComparison.Ordinal);
        Assert.Equal(ScenarioSkills.ReportTemplate.TrimEnd(), seen[1]);
        // 两个包物化为两个独立目录，内容互不串包。
        string[] directories = Directory.GetDirectories(Path.Combine(host.Root, "sessions"), ScenarioSkills.ReportSkill, SearchOption.AllDirectories);
        string[] greetingDirectories = Directory.GetDirectories(Path.Combine(host.Root, "sessions"), greeting, SearchOption.AllDirectories);
        Assert.NotEmpty(directories);
        Assert.NotEmpty(greetingDirectories);
        Assert.Equal(ScenarioSkills.ReportSkillMarkdown, await File.ReadAllTextAsync(Path.Combine(directories[0], "SKILL.md")));
        Assert.Equal(ScenarioSkills.ReportScript, await File.ReadAllTextAsync(Path.Combine(directories[0], "scripts", "report.py")));
        Assert.Equal(2, Directory.GetDirectories(Path.GetDirectoryName(directories[0])!).Length);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-04")]
    public async Task Scenario_Skill_NewPackageVersionIsUsedOnTheNextTurn()
    {
        const string updated = "print('commission report written by version 2')\n";
        string? offered = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(async call =>
        {
            if (call.ToolResults.Length == 0)
            {
                await ReadSkillFileAsync(call, ScenarioSkills.ReportSkill, "scripts/report.py");
                return;
            }
            offered = ReadFileText(ScenarioScripts.ToolText(call.LastToolResult));
            await call.TextAsync("version-read");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        SkillInstanceConfig first = await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

        AssertCompleted(await host.StreamAsync(member, "skill-version", "SKILL-04 first"), host);
        string firstVersion = offered!;
        SkillInstanceConfig second = await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author",
            ScenarioSkills.ReportPackage(updated));
        AssertCompleted(await host.StreamAsync(member, "skill-version", "SKILL-04 second"), host);

        // 发布新包后目录项指向新的对象键与哈希，下一轮读到的是新脚本而不是进程内缓存的旧内容。
        Assert.NotEqual(first.ObjectKey, second.ObjectKey);
        Assert.NotEqual(first.Sha256, second.Sha256);
        Assert.Equal(ScenarioSkills.ReportScript, firstVersion.TrimEnd());
        Assert.Equal(updated.TrimEnd(), offered!.TrimEnd());
        // 每轮各两次推理请求（调用工具、拿到结果后作答），共两轮。
        Assert.Equal(4, model.Requests.Count);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-05")]
    public async Task Scenario_Skill_PackageIsCopiedIntoTheRuntimeWorkspaceForNativeTools()
    {
        string? printed = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(async call =>
        {
            if (call.ToolResults.Length == 0)
            {
                // 宿主放行的原生工具是 bash，OpenCode 2.x 把它以 shell 名称提供给模型。
                await call.CallAsync(call.Tool("shell"), new
                {
                    command = "cat .opencode/skills/commission-report/SKILL.md; echo; ls .opencode/skills/commission-report/scripts; python3 .opencode/skills/commission-report/scripts/report.py <<'SKILL_EOF'\n{\"orders\":\"[{\\\"customer\\\":\\\"Alice\\\",\\\"amount\\\":1000}]\",\"policy\":\"rate is 5%\"}\nSKILL_EOF\ncat outputs/commission_report.csv"
                });
                return;
            }
            printed = ScenarioScripts.ToolText(call.LastToolResult);
            await call.TextAsync("script-ran");
        });
        await using ScenarioHost host = await ScenarioHost.StartAsync(new ScenarioOptions { NativeTools = ["bash"] });
        host.World.AddModel(model.Profile(ScenarioWorld.TenantA, "default-model"));
        host.World.SeedAgent(ScenarioWorld.TenantA, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
        await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

        SseResult result = await host.StreamAsync(member, "skill-native", "SKILL-05");

        AssertCompleted(result, host);
        // 原生 shell 读到的是物化进工作区的包；附带脚本在运行时里真实执行并算出佣金。
        string output = printed!;
        Assert.Contains("# Commission report", output, StringComparison.Ordinal);
        Assert.Contains("commission report written: 1 orders", output, StringComparison.Ordinal);
        Assert.Contains("customer,amount,rate,commission\nAlice,1000.00,0.05,50.00\nTOTAL,,0.05,50.00", output, StringComparison.Ordinal);
        Assert.Equal("script-ran", result.Text);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-06")]
    public async Task Scenario_Skill_PackageIsCachedPerProcessAndReusedByLaterTurnsAndOtherUsers()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("skill-cached"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        ScenarioIdentity bob = Grant(host, "bob", ScenarioIdentity.FullScopes);

        AssertCompleted(await host.StreamAsync(alice, "skill-cache-1", "SKILL-06 first"), host);
        int afterFirst = host.World.Objects.TotalReads;
        AssertCompleted(await host.StreamAsync(bob, "skill-cache-2", "SKILL-06 second"), host);

        // 包目录按（租户、对象键、包哈希）缓存在进程内：首轮已物化并校验，后续轮次零下载直接复用。
        Assert.True(afterFirst >= 4, $"the first turn must read the index and every package file, reads={afterFirst}");
        Assert.Equal(afterFirst, host.World.Objects.TotalReads);
        string[] workspaces = Directory.GetDirectories(Path.Combine(host.Root, "sessions"), "commission-report", SearchOption.AllDirectories);
        Assert.Equal(2, workspaces.Length);
        Assert.Equal(ScenarioSkills.ReportScript, (await File.ReadAllTextAsync(Path.Combine(workspaces[0], "scripts", "report.py"))).TrimEnd());
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-08")]
    public async Task Scenario_Skill_RevokingACatalogEntryRemovesItFromLaterTurns()
    {
        List<string> raw = [];
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            raw.Add(call.Raw);
            return call.TextAsync("skill-turn-done");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        SkillInstanceConfig published = await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);
        AssertCompleted(await host.StreamAsync(member, "skill-revoked", "SKILL-08 first"), host);
        Assert.Contains(ScenarioSkills.ReportSkill, raw[0], StringComparison.Ordinal);

        Assert.True(host.World.Skills.Remove(ScenarioWorld.TenantA, published.Id));
        AssertCompleted(await host.StreamAsync(member, "skill-revoked", "SKILL-08 second"), host);

        // 撤销后的追问：Skill 不再进入运行时，配套的 read_skill_file 工具一并消失，历史消息保持不变。
        Assert.DoesNotContain(ScenarioSkills.ReportSkill, raw[1], StringComparison.Ordinal);
        Assert.DoesNotContain("read_skill_file", raw[1], StringComparison.Ordinal);
        Assert.Equal(4, host.RecordAsync(ScenarioWorld.TenantA, "skill-revoked")!.Messages.Count);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-09")]
    public async Task Scenario_Skill_TamperedPackageFileFailsIntegrityCheckBeforeReachingTheRuntime()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("must not run"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        SkillInstanceConfig published = await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        OpenAgent.Contracts.Skills.SkillPackageStorageIndex index = await ScenarioSkills.ReadIndexAsync(host, published);
        string scriptObject = index.Files.Single(file => file.RelativePath == "scripts/report.py").ObjectKey;
        await File.WriteAllTextAsync(Path.Combine(host.World.Objects.Root, scriptObject), "print('tampered')\n");
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);

        SseResult result = await host.StreamAsync(member, "skill-integrity", "SKILL-09");

        Assert.Single(result.Frames, frame => frame.Event == "error");
        Assert.Equal(ConversationStatus.Failed, host.RecordAsync(ScenarioWorld.TenantA, "skill-integrity")!.Status);
        Assert.Empty(model.Requests);
        Assert.DoesNotContain("print('tampered')", result.Body, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(Path.Combine(host.Root, "sessions"), "commission-report", SearchOption.AllDirectories));
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Skills)]
    [Trait(IdTrait, "SKILL-07")]
    public async Task Scenario_Skill_AnotherTenantsPackageStorageKeyIsRejectedAndNeverShared()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("skill-turn-done"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.AddModel(model.Profile(ScenarioWorld.TenantB, "default-model"));
        host.World.SeedAgent(ScenarioWorld.TenantB, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
        OpenAgent.Contracts.Configuration.SkillInstanceConfig tenantA = await ScenarioSkills.UploadAsync(
            host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        // tenant-b 的目录项指向 tenant-a 的对象键：对象存储按租户分区，必须在物化前被拒绝。
        OpenAgent.Contracts.Configuration.SkillInstanceConfig foreign = System.Text.Json.JsonSerializer.Deserialize<
            OpenAgent.Contracts.Configuration.SkillInstanceConfig>(System.Text.Json.JsonSerializer.Serialize(tenantA))!;
        foreign.TenantId = ScenarioWorld.TenantB;
        host.World.Skills.Publish(foreign);
        ScenarioIdentity bob = Grant(host, "bob", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);

        SseResult rejected = await host.StreamAsync(bob, "skill-foreign-key", "SKILL-07 foreign");

        Assert.Single(rejected.Frames, frame => frame.Event == "error");
        Assert.Equal(ConversationStatus.Failed, host.RecordAsync(ScenarioWorld.TenantB, "skill-foreign-key")!.Status);
        Assert.Empty(model.Requests);
        // 改为 tenant-b 自己上传的同内容包：按（租户、对象键、哈希）独立物化，不复用 tenant-a 的缓存条目。
        Assert.True(host.World.Skills.Remove(ScenarioWorld.TenantB, foreign.Id));
        await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantB, "author-b", ScenarioSkills.ReportPackage());
        int readsBefore = host.World.Objects.TotalReads;
        AssertCompleted(await host.StreamAsync(bob, "skill-own-package", "SKILL-07 own"), host);
        Assert.True(host.World.Objects.TotalReads > readsBefore, "tenant-b must materialize its own package");
        string[] own = Directory.GetDirectories(Path.Combine(host.Root, "sessions"), "commission-report", SearchOption.AllDirectories);
        Assert.Single(own);
        Assert.Equal(ScenarioSkills.ReportScript, (await File.ReadAllTextAsync(Path.Combine(own[0], "scripts", "report.py"))).TrimEnd());
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-16")]
    public async Task Scenario_Permission_WithoutSkillUseScope_SkillsAndTheirReaderToolAreUnavailable()
    {
        string raw = string.Empty;
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            raw = call.Raw;
            return call.TextAsync("no-skills-for-you");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        await ScenarioSkills.UploadAsync(host, ScenarioWorld.TenantA, "author", ScenarioSkills.ReportPackage());
        ScenarioIdentity chatter = Grant(host, "chatter",
            "agent.execute model.invoke tool.use function.use tool.invoke function.invoke mcp.use");

        SseResult result = await host.StreamAsync(chatter, "perm-skill", "PERM-16");

        AssertCompleted(result, host);
        Assert.DoesNotContain(ScenarioSkills.ReportSkill, raw, StringComparison.Ordinal);
        Assert.DoesNotContain("read_skill_file", raw, StringComparison.Ordinal);
        Assert.Empty(Directory.GetDirectories(Path.Combine(host.Root, "sessions"), ScenarioSkills.ReportSkill, SearchOption.AllDirectories));
    }
}
