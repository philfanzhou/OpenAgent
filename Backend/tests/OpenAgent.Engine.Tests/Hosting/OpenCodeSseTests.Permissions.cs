using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenAgent.Contracts.Conversation;
using OpenAgent.Contracts.Requests;
using Xunit;
using static OpenAgent.Engine.Tests.Hosting.ScenarioFactAttribute;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>权限场景：真实 Claims（scope/scp/permissions）、Admin、拒绝无副作用、租户隔离与权限变化。</summary>
public sealed partial class OpenCodeSseTests
{
    private const string Permission = "permission";

    /// <summary>登记一个带默认模型连接（本地脚本模型）的宿主。</summary>
    private static async Task<ScenarioHost> StartScenarioHostAsync(ScenarioModel model, string tenantId = ScenarioWorld.TenantA)
    {
        ScenarioHost host = await ScenarioHost.StartAsync();
        host.World.AddModel(model.Profile(tenantId, "default-model"));
        host.World.SeedAgent(tenantId, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
        return host;
    }

    private static ScenarioIdentity Grant(ScenarioHost host, string userId, string scopes,
        string tenantId = ScenarioWorld.TenantA, string claimType = "scope", string[]? roles = null) =>
        host.Identities.Register(new ScenarioIdentity
        {
            Name = userId, TenantId = tenantId, UserId = userId, ApiKey = "key-" + userId + "-" + tenantId,
            ScopeClaimType = claimType, Scopes = scopes, Roles = roles ?? []
        });

    /// <summary>断言流中没有 error 帧且正常收尾；失败时把原始正文与告警日志带进断言消息。</summary>
    private static void AssertCompleted(SseResult result, ScenarioHost? host = null)
    {
        string diagnostics = host?.Diagnostics(result) ?? result.Body;
        Assert.True(result.StatusCode == HttpStatusCode.OK, diagnostics);
        Assert.True(!result.Has("error"), diagnostics);
        Assert.True(result.Single("done").GetProperty("done").GetBoolean(), diagnostics);
    }

    /// <summary>被拒绝的请求不得留下任何副作用：没有模型调用、没有会话记录、没有运行时工作区。</summary>
    private static void AssertNoRuntimeSideEffects(ScenarioHost host, ScenarioModel model, string conversationId)
    {
        Assert.Empty(model.Requests);
        Assert.Null(host.RecordAsync(ScenarioWorld.TenantA, conversationId));
        foreach (string directory in new[] { Path.Combine(host.Root, "sessions"), Path.Combine(host.Root, "workspaces") })
        {
            Assert.True(!Directory.Exists(directory) || Directory.GetFileSystemEntries(directory).Length == 0,
                $"runtime storage must stay empty: {directory}");
        }
    }

    [ScenarioTheory]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-01")]
    [InlineData("scope")]
    [InlineData("scp")]
    [InlineData("permissions")]
    public async Task Scenario_Permission_ScopeClaimGrantsAgentModelAndTools(string claimType)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.ProfileThenReply);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes, claimType: claimType);

        SseResult result = await host.StreamAsync(member, "perm-claim", "PERM-01");

        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        AssertCompleted(result, host);
        JsonElement toolResult = result.Single("tool_result");
        Assert.Equal("get_current_user_profile", toolResult.GetProperty("toolName").GetString());
        // 平台工具拿到的是本轮已认证身份，而不是请求体里的任何字段。
        Assert.Contains("tenant-a", toolResult.GetProperty("content").GetString());
        Assert.Contains("member", toolResult.GetProperty("content").GetString());
        Assert.Equal("profile-checked", result.Text);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-04")]
    public async Task Scenario_Permission_AdminRoleNeedsNoScopes()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.ProfileThenReply);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity admin = Grant(host, "admin", string.Empty, roles: ["Admin"]);

        SseResult result = await host.StreamAsync(admin, "perm-admin", "PERM-04");

        AssertCompleted(result, host);
        Assert.Single(result.Frames, frame => frame.Event == "tool_call");
        Assert.Equal("profile-checked", result.Text);
    }

    [ScenarioTheory]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-05")]
    [InlineData("", "")]
    [InlineData("agent.read conversation.write", "")]
    [InlineData("", "Editor")]
    public async Task Scenario_Permission_MissingScopeIsDeniedWithoutSideEffects(string scopes, string role)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("must not run"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity outsider = Grant(host, "outsider", scopes, roles: role.Length == 0 ? null : [role]);

        // StreamAsync 同样适用于被中间件直接拒绝的请求：此时正文是 ProblemDetails 而不是 SSE。
        SseResult result = await host.StreamAsync(outsider, "perm-denied", "PERM-05");

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Contains("permission", result.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("must not run", result.Body);
        Assert.Empty(result.Frames);
        AssertNoRuntimeSideEffects(host, model, "perm-denied");
    }

    [ScenarioTheory]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-06")]
    [InlineData("agent.admin")]
    [InlineData("agent.admin mcp.use skill.use")]
    public async Task Scenario_Permission_AdminScopeGrantsEverything(string scopes)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.ProfileThenReply);
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity operatorUser = Grant(host, "operator", scopes);

        SseResult result = await host.StreamAsync(operatorUser, "perm-admin-scope", "PERM-06");

        AssertCompleted(result, host);
        Assert.Contains("tenant-a", result.Single("tool_result").GetProperty("content").GetString());
    }

    [ScenarioTheory]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-07")]
    [InlineData(null)]
    [InlineData("Bearer key-unknown")]
    public async Task Scenario_Permission_AnonymousOrUnknownKeyIsUnauthorized(string? authorization)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("must not run"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        using HttpRequestMessage request = host.CreateRequest(null, HttpMethod.Post, "/api/v1/agent/chat/stream");
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }
        request.Content = JsonContent.Create(new ChatRequest { Message = "PERM-07" });

        using HttpResponseMessage response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(model.Requests);
        Assert.Equal(0, host.Store.Count);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-08")]
    public async Task Scenario_Permission_RevokedKeyStopsFurtherRequests()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("first-turn-ok"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);
        AssertCompleted(await host.StreamAsync(member, "perm-revoke", "PERM-08 turn 1"), host);
        Assert.Single(model.Requests);

        Assert.True(host.Identities.Revoke(member.ApiKey));
        using HttpResponseMessage denied = await host.SendAsync(member, HttpMethod.Get, "/api/v1/agent/conversations/perm-revoke");

        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.Single(model.Requests);
        Assert.Equal(1, host.RecordAsync(ScenarioWorld.TenantA, "perm-revoke")!.Messages.Count(message => message.Role == "assistant"));
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-09")]
    public async Task Scenario_Permission_ScopeRevokedBetweenTurns_DeniesNextTurnAndKeepsHistory()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("turn-done"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity member = Grant(host, "member", ScenarioIdentity.FullScopes);
        AssertCompleted(await host.StreamAsync(member, "perm-change", "PERM-09 turn 1"), host);
        ConversationRecord first = host.RecordAsync(ScenarioWorld.TenantA, "perm-change")!;
        int messages = first.Messages.Count;
        int requests = model.Requests.Count;

        // 收回全部 scope：同一 API Key 的下一次请求立即按新权限评估。
        host.Identities.Replace(member with { Scopes = string.Empty });
        SseResult denied = await host.StreamAsync(member, "perm-change", "PERM-09 turn 2");

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(requests, model.Requests.Count);
        ConversationRecord after = host.RecordAsync(ScenarioWorld.TenantA, "perm-change")!;
        Assert.Equal(messages, after.Messages.Count);
        Assert.Equal(ConversationStatus.Completed, after.Status);
        Assert.DoesNotContain(after.Messages, message => message.Content == "PERM-09 turn 2");
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-10")]
    public async Task Scenario_Permission_WithoutToolUseScope_ToolsAreHiddenButChatWorks()
    {
        List<string[]> seen = [];
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            seen.Add(call.ToolNames.ToArray());
            return call.TextAsync("no-tools-for-you");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity chatter = Grant(host, "chatter", "agent.execute model.invoke");

        SseResult result = await host.StreamAsync(chatter, "perm-no-tools", "PERM-10");

        AssertCompleted(result, host);
        Assert.Equal("no-tools-for-you", result.Text);
        string[] tools = Assert.Single(seen);
        Assert.All(tools, tool => Assert.False(tool.StartsWith("openagent_", StringComparison.Ordinal), tool));
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-11")]
    public async Task Scenario_Permission_WithoutInvokeScope_ToolIsListedButInvocationDenied()
    {
        string[]? offered = null;
        string? resultSeenByModel = null;
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            offered = call.ToolNames.ToArray();
            if (call.ToolResults.Length == 0)
            {
                return call.CallAsync(call.Tool("get_current_user_profile"), new { });
            }
            resultSeenByModel = ScenarioScripts.ToolText(call.LastToolResult);
            return call.TextAsync("tool-was-refused");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        // 能看到工具（use），但没有 invoke：调用时必须按 invoke 重新授权并拒绝。
        ScenarioIdentity limited = Grant(host, "limited", "agent.execute model.invoke tool.use function.use");

        SseResult result = await host.StreamAsync(limited, "perm-invoke", "PERM-11");

        AssertCompleted(result, host);
        Assert.Contains("openagent_get_current_user_profile", offered!);
        Assert.NotNull(resultSeenByModel);
        Assert.DoesNotContain("limited", resultSeenByModel, StringComparison.Ordinal);
        Assert.Contains("denied", resultSeenByModel, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("tool-was-refused", result.Text);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-12")]
    public async Task Scenario_Permission_ConversationsAreIsolatedPerTenantAndUser()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("owner-turn-done"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.AddModel(model.Profile(ScenarioWorld.TenantB, "default-model"));
        host.World.SeedAgent(ScenarioWorld.TenantB, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        ScenarioIdentity mallory = Grant(host, "mallory", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);
        AssertCompleted(await host.StreamAsync(alice, "perm-isolated", "owner private question"), host);

        using HttpResponseMessage detail = await host.SendAsync(mallory, HttpMethod.Get, "/api/v1/agent/conversations/perm-isolated");
        using HttpResponseMessage cancel = await host.SendAsync(mallory, HttpMethod.Post, "/api/v1/agent/conversations/perm-isolated/cancel");
        JsonElement list = await host.GetJsonAsync(mallory, "/api/v1/agent/conversations");
        ScenarioIdentity eve = Grant(host, "eve", ScenarioIdentity.FullScopes);
        using HttpResponseMessage sameTenant = await host.SendAsync(eve, HttpMethod.Get, "/api/v1/agent/conversations/perm-isolated");
        using HttpResponseMessage sameTenantCancel = await host.SendAsync(eve, HttpMethod.Post, "/api/v1/agent/conversations/perm-isolated/cancel");

        // 跨租户：按租户查不到，连“是否存在”都不暴露；同租户他人：明确拒绝。
        Assert.Equal(HttpStatusCode.NotFound, detail.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, sameTenant.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, sameTenantCancel.StatusCode);
        Assert.DoesNotContain(list.EnumerateArray(), record => record.GetProperty("conversationId").GetString() == "perm-isolated");
        ConversationRecord owned = host.RecordAsync(ScenarioWorld.TenantA, "perm-isolated")!;
        Assert.Equal("alice", owned.UserId);
        Assert.Equal(ConversationStatus.Completed, owned.Status);
        Assert.Equal(2, owned.Messages.Count);
    }

    [ScenarioTheory]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-13")]
    [InlineData("tenant-b")]
    [InlineData("tenant-a, tenant-b")]
    public async Task Scenario_Permission_TenantHeaderConflictingWithTokenIsRejected(string headerTenant)
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.Saying("must not run"));
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        using HttpRequestMessage request = host.CreateRequest(alice, HttpMethod.Get, "/api/v1/agent/conversations");
        request.Headers.TryAddWithoutValidation("X-Tenant-Id", headerTenant);

        using HttpResponseMessage response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(model.Requests);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-14")]
    public async Task Scenario_Permission_SameConversationIdInTwoTenants_NeverSharesRecordOrRuntimeContext()
    {
        List<string> prompts = [];
        await using ScenarioModel model = await ScenarioModel.StartAsync(call =>
        {
            prompts.Add(call.Raw);
            return call.TextAsync("tenant-reply");
        });
        await using ScenarioHost host = await StartScenarioHostAsync(model);
        host.World.AddModel(model.Profile(ScenarioWorld.TenantB, "default-model"));
        host.World.SeedAgent(ScenarioWorld.TenantB, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
        ScenarioIdentity alice = Grant(host, "alice", ScenarioIdentity.FullScopes);
        ScenarioIdentity bob = Grant(host, "bob", ScenarioIdentity.FullScopes, ScenarioWorld.TenantB);
        const string conversationId = "shared-id";

        AssertCompleted(await host.StreamAsync(alice, conversationId, "ALICE-PRIVATE-MARKER first"), host);
        AssertCompleted(await host.StreamAsync(bob, conversationId, "BOB-PRIVATE-MARKER first"), host);
        AssertCompleted(await host.StreamAsync(alice, conversationId, "ALICE-PRIVATE-MARKER second"), host);
        AssertCompleted(await host.StreamAsync(bob, conversationId, "BOB-PRIVATE-MARKER second"), host);

        ConversationRecord aliceRecord = host.RecordAsync(ScenarioWorld.TenantA, conversationId)!;
        ConversationRecord bobRecord = host.RecordAsync(ScenarioWorld.TenantB, conversationId)!;
        Assert.Equal("alice", aliceRecord.UserId);
        Assert.Equal("bob", bobRecord.UserId);
        Assert.Equal(4, aliceRecord.Messages.Count);
        Assert.Equal(4, bobRecord.Messages.Count);
        // 第二轮各自续接自己的历史：Bob 的上下文里从未出现 Alice 的内容，反之亦然。
        Assert.DoesNotContain("ALICE-PRIVATE-MARKER", prompts[1], StringComparison.Ordinal);
        Assert.DoesNotContain("BOB-PRIVATE-MARKER", prompts[2], StringComparison.Ordinal);
        Assert.Contains("ALICE-PRIVATE-MARKER first", prompts[2], StringComparison.Ordinal);
        Assert.Contains("BOB-PRIVATE-MARKER first", prompts[3], StringComparison.Ordinal);
    }

    [ScenarioFact]
    [Trait(CategoryTrait, Permission)]
    [Trait(IdTrait, "PERM-17")]
    public async Task Scenario_Permission_AllowAllMode_IgnoresMissingScopes()
    {
        await using ScenarioModel model = await ScenarioModel.StartAsync(ScenarioScripts.ProfileThenReply);
        ScenarioHost host = await ScenarioHost.StartAsync(new ScenarioOptions
        {
            AuthorizationMode = nameof(OpenAgent.Capabilities.Security.AgentAuthorizationMode.AllowAll)
        });
        await using (host)
        {
            host.World.AddModel(model.Profile(ScenarioWorld.TenantA, "default-model"));
            host.World.SeedAgent(ScenarioWorld.TenantA, "default", config => config.OpenCode.DefaultLlmProfileId = "default-model");
            ScenarioIdentity anyone = Grant(host, "anyone", string.Empty);

            SseResult result = await host.StreamAsync(anyone, "perm-allow-all", "PERM-17");

            AssertCompleted(result, host);
            Assert.Single(result.Frames, frame => frame.Event == "tool_call");
        }
    }
}
