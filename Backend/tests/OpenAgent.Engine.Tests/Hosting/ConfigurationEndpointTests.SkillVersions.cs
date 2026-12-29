using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Responses;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public partial class ConfigurationEndpointTests
{
    private const string LookupPath = "/api/v1/admin/skills/lookup";
    private const string LookupSource = LookupPath + "/source";
    private const string LookupStatus = LookupPath + "/status";
    private const string LookupOwners = LookupPath + "/agents";

    [Fact]
    public async Task SkillRoutes_LegacyDefinitionStartsPublishedAtVersionOneAndRetainsPolicies()
    {
        await using var host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha", config => config.Skills.EnabledSkills = ["lookup"]);
        var legacy = JsonSerializer.Deserialize<SkillInstanceConfig>("""
            {"TenantId":"tenant-a","skillId":"lookup","Name":"lookup","Enabled":false,
             "AllowedRoles":["owner"],"AllowedGroups":["support"],"AllowedUserIds":["alice"],
             "AllowedTenantIds":["tenant-a"],"ParametersJsonSchema":"{}","ResourceCount":4}
            """)!;
        host.Skills.Seed(legacy);
        var visible = await host.Client.GetFromJsonAsync<JsonElement>(LookupPath);
        Assert.Equal(2, visible.GetProperty("status").GetInt32());
        Assert.Equal("1", visible.GetProperty("currentVersion").GetString());
        Assert.Equal("alpha", Assert.Single(visible.GetProperty("agentIds").EnumerateArray()).GetString());
        using var response = await host.Client.PutAsJsonAsync(LookupStatus,
            new { status = 0, currentVersion = "1", enabled = true, agentIds = Array.Empty<string>() });
        response.EnsureSuccessStatusCode();
        var updated = (await host.Skills.GetAsync("tenant-a", "lookup"))!;
        Assert.Equal((SkillPublishStatus.Draft, "2"), (updated.Status, updated.CurrentVersion));
        Assert.Null(updated.AgentIds);
        Assert.Null(updated.IsClassified);
        Assert.Null(updated.CanEditDefinition);
        Assert.False(updated.Enabled);
        Assert.Equal(["owner"], updated.AllowedRoles);
        Assert.Equal(["support"], updated.AllowedGroups);
        Assert.Equal(["alice"], updated.AllowedUserIds);
        Assert.Equal(["tenant-a"], updated.AllowedTenantIds);
        Assert.Equal("{}", updated.ParametersJsonSchema);
        Assert.Equal(4, updated.ResourceCount);
    }

    [Fact]
    public async Task SkillRoutes_CreateReviewPublishAndReuploadUseOneVersionPerSave()
    {
        await using var host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha");
        using var created = await host.UploadSkillAsync("lookup.md");
        created.EnsureSuccessStatusCode();
        var draft = (await created.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!;
        Assert.Equal((SkillPublishStatus.Draft, "1"), (draft.Status, draft.CurrentVersion));

        var source = (await host.Client.GetFromJsonAsync<SkillMarkdownResponse>(LookupSource))!;
        Assert.Equal((draft.Status, draft.CurrentVersion), (source.Status, source.CurrentVersion));
        Assert.True(source.CanEditDefinition);
        Assert.Empty(source.AgentIds);
        string edited = source.Markdown.Replace("description: test", "description: edited\nmetadata:\n  version: '7.4'");
        using var review = await host.Client.PutAsJsonAsync(LookupSource,
            new { markdown = edited, status = 1, currentVersion = "1", agentIds = new[] { "alpha" } });
        review.EnsureSuccessStatusCode();
        var pending = (await review.Content.ReadFromJsonAsync<SkillInstanceConfig>())!;
        Assert.Equal((SkillPublishStatus.PendingReview, "2"), (pending.Status, pending.CurrentVersion));
        Assert.Equal(["alpha"], pending.AgentIds);
        Assert.Equal("edited", pending.Description);
        Assert.NotEqual(draft.ObjectKey, pending.ObjectKey);

        using var publish = await host.Client.PutAsJsonAsync(LookupStatus, new { status = 2, currentVersion = "2" });
        publish.EnsureSuccessStatusCode();
        var published = (await publish.Content.ReadFromJsonAsync<SkillInstanceConfig>())!;
        Assert.Equal((SkillPublishStatus.Published, "3"), (published.Status, published.CurrentVersion));
        Assert.Equal(pending.ObjectKey, published.ObjectKey);
        var after = (await host.Client.GetFromJsonAsync<SkillMarkdownResponse>(LookupSource))!;
        Assert.Equal((published.Status, published.CurrentVersion, edited), (after.Status, after.CurrentVersion, after.Markdown));
        Assert.Equal(["alpha"], after.AgentIds);

        using var reupload = await host.UploadSkillAsync("lookup.md", currentVersion: "3");
        reupload.EnsureSuccessStatusCode();
        var reuploaded = (await reupload.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!;
        Assert.Equal((SkillPublishStatus.Published, "4"), (reuploaded.Status, reuploaded.CurrentVersion));
        Assert.Equal(["alpha"], reuploaded.AgentIds);
        using var rebound = await host.Client.PutAsJsonAsync(LookupOwners, new { agentIds = Array.Empty<string>(), currentVersion = "4" });
        rebound.EnsureSuccessStatusCode();
        var generic = (await rebound.Content.ReadFromJsonAsync<SkillInstanceConfig>())!;
        Assert.Equal((SkillPublishStatus.Published, "5"), (generic.Status, generic.CurrentVersion));
        Assert.Empty(generic.AgentIds!);

        // 未带版本与状态的旧客户端仍能编辑，已有状态不变。
        using var legacyEdit = await host.Client.PutAsJsonAsync(LookupSource, new { markdown = edited });
        legacyEdit.EnsureSuccessStatusCode();
        var legacy = (await legacyEdit.Content.ReadFromJsonAsync<SkillInstanceConfig>())!;
        Assert.Equal((SkillPublishStatus.Published, "6"), (legacy.Status, legacy.CurrentVersion));
        using var backToDraft = await host.UploadSkillAsync("lookup.md", status: "0");
        backToDraft.EnsureSuccessStatusCode();
        var saved = (await backToDraft.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!;
        Assert.Equal((SkillPublishStatus.Draft, "7"), (saved.Status, saved.CurrentVersion));
    }

    [Theory]
    [InlineData("/api/v1/admin/skills/packages")]
    [InlineData("/api/v1/admin/skills/alpha/packages")]
    public async Task SkillRoutes_CreateOnlyRejectsDuplicateNameWithoutReplacingThePackage(string path)
    {
        await using var host = await OwnershipHost.StartAsync();
        host.Agents.Seed("tenant-a", "alpha");
        using var created = await host.UploadSkillAsync("lookup.md", "alpha", status: "2");
        created.EnsureSuccessStatusCode();
        var original = (await created.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!;

        async Task<HttpResponseMessage> CreateAsync(string name, params string[] flags)
        {
            using MultipartFormDataContent form = new();
            foreach (string flag in flags) form.Add(new StringContent(flag), "createOnly");
            form.Add(new StringContent("0"), "status");
            form.Add(new StringContent(""), "agentIds");
            form.Add(new StringContent($"---\nname: {name}\ndescription: new\n---\n# New"), "file", "new.md");
            return await host.Client.PostAsync(path, form);
        }

        using var duplicate = await CreateAsync("lookup", "true");
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        using var invalid = await CreateAsync("lookup", "invalid");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var ambiguous = await CreateAsync("lookup", "true", "false");
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        Assert.Single(host.Skills.Published);
        var after = (await host.Skills.GetAsync("tenant-a", "lookup"))!;
        Assert.Equal(original.ObjectKey, after.ObjectKey);
        Assert.Equal((SkillPublishStatus.Published, "1"), (after.Status, after.CurrentVersion));
        Assert.Equal(["alpha"], after.AgentIds);
        var source = (await host.Client.GetFromJsonAsync<SkillMarkdownResponse>(LookupSource))!;
        Assert.Contains("description: test", source.Markdown);

        using var fresh = await CreateAsync("fresh", "true");
        fresh.EnsureSuccessStatusCode();
        Assert.Equal("1", (await host.Skills.GetAsync("tenant-a", "fresh"))!.CurrentVersion);
        using var reupload = await CreateAsync("fresh");
        reupload.EnsureSuccessStatusCode();
        Assert.Equal("2", (await host.Skills.GetAsync("tenant-a", "fresh"))!.CurrentVersion);
    }

    [Fact]
    public async Task SkillRoutes_DeleteRejectsStaleVersionAndRecreatedPackage()
    {
        await using var host = await OwnershipHost.StartAsync();
        using var first = await host.UploadSkillAsync("lookup.md");
        first.EnsureSuccessStatusCode();
        var original = (await first.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!;
        Assert.False(string.IsNullOrEmpty(original.Sha256));
        string originalDelete = $"{LookupPath}?currentVersion=1&sha256={original.Sha256}";

        using var changed = await host.Client.PutAsJsonAsync(LookupStatus, new { status = 2, currentVersion = "1" });
        changed.EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.DeleteAsync(originalDelete)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.DeleteAsync(
            $"{LookupPath}?currentVersion=2&sha256={original.Sha256}")).StatusCode);

        using var recreated = await host.UploadSkillAsync("lookup.md");
        recreated.EnsureSuccessStatusCode();
        var replacement = (await recreated.Content.ReadFromJsonAsync<SkillUploadResponse>())!.Skill!;
        Assert.Equal(original.CurrentVersion, replacement.CurrentVersion);
        Assert.NotEqual(original.Sha256, replacement.Sha256);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.DeleteAsync(originalDelete)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Client.DeleteAsync(
            $"{LookupPath}?currentVersion=1&sha256=")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync(LookupSource)).StatusCode);
        // 不带条件的旧客户端仍可删除。
        Assert.Equal(HttpStatusCode.NoContent, (await host.Client.DeleteAsync(LookupPath)).StatusCode);
    }

    [Fact]
    public async Task SkillRoutes_InvalidStatusAndStaleEditsLeaveStoredVersionAndPackageUntouched()
    {
        await using var host = await OwnershipHost.StartAsync();
        (await host.UploadSkillAsync("lookup.md", status: "2")).EnsureSuccessStatusCode();
        var source = (await host.Client.GetFromJsonAsync<SkillMarkdownResponse>(LookupSource))!;
        Assert.Equal(SkillPublishStatus.Published, source.Status);
        var before = (await host.Skills.GetAsync("tenant-a", "lookup"))!;
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Client.PutAsJsonAsync(LookupStatus, new { currentVersion = "1" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Client.PutAsJsonAsync(LookupStatus, new { status = -1, currentVersion = "1" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await host.Client.PutAsJsonAsync(LookupSource, new { status = 3, markdown = source.Markdown })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.UploadSkillAsync("lookup.md", status: "3")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await host.Client.PutAsJsonAsync(LookupStatus, new { status = 1, currentVersion = "0" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await host.Client.PutAsJsonAsync(LookupSource, new { currentVersion = "0", markdown = source.Markdown })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await host.Client.PutAsJsonAsync(LookupOwners, new { currentVersion = "0", agentIds = Array.Empty<string>() })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await host.UploadSkillAsync("lookup.md", status: "0", currentVersion: "0")).StatusCode);
        var after = (await host.Skills.GetAsync("tenant-a", "lookup"))!;
        Assert.Equal((before.ObjectKey, before.Status, before.CurrentVersion), (after.ObjectKey, after.Status, after.CurrentVersion));
        Assert.Equal(source.Markdown, (await host.Client.GetFromJsonAsync<SkillMarkdownResponse>(LookupSource))!.Markdown);
        Assert.Single(host.Skills.Published);
    }

    [Fact]
    public async Task SkillRoutes_HiddenOwnersPreventEditsAndSurviveBindingUpdates()
    {
        await using var host = await OwnershipHost.StartAsync();
        foreach (string id in new[] { "a", "hidden", "b" }) host.Agents.Seed("tenant-a", id);
        (await host.UploadSkillAsync("lookup.md", "a")).EnsureSuccessStatusCode();
        (await host.UploadSkillAsync("lookup.md", "hidden")).EnsureSuccessStatusCode();
        host.Denied.Add("hidden");
        var partial = await host.Client.GetFromJsonAsync<JsonElement>(LookupPath);
        Assert.False(partial.GetProperty("canEditDefinition").GetBoolean());
        Assert.DoesNotContain("hidden", partial.GetRawText());
        var source = (await host.Client.GetFromJsonAsync<SkillMarkdownResponse>(LookupSource))!;
        Assert.False(source.CanEditDefinition);
        Assert.Equal(["a"], source.AgentIds);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.PutAsJsonAsync(LookupStatus,
            new { status = 2, currentVersion = "2", canEditDefinition = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.PutAsJsonAsync(LookupSource,
            new { markdown = source.Markdown, currentVersion = "2", agentIds = new[] { "a" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.UploadSkillAsync("lookup.md", status: "1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.DeleteAsync(LookupPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.DeleteAsync(
            $"{LookupPath}?currentVersion=0&sha256=stale")).StatusCode);
        using var changed = await host.Client.PutAsJsonAsync(LookupOwners, new { currentVersion = "2", agentIds = new[] { "b" } });
        changed.EnsureSuccessStatusCode();
        Assert.DoesNotContain("hidden", await changed.Content.ReadAsStringAsync());
        var stored = (await host.Skills.GetAsync("tenant-a", "lookup"))!;
        Assert.Null(stored.CanEditDefinition);
        Assert.Equal(["b", "hidden"], stored.AgentIds);
        Assert.Equal("3", stored.CurrentVersion);
        host.Denied.Add("b");
        Assert.Equal(HttpStatusCode.NotFound, (await host.Client.PutAsJsonAsync(LookupStatus,
            new { status = 1, currentVersion = "3" })).StatusCode);
    }
}
