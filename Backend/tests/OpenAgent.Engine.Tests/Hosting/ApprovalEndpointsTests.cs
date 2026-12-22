using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenAgent.Application.Approvals;
using OpenAgent.Contracts.Approvals;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Host.Endpoints.Approvals;
using OpenAgent.Engine.Host.Middleware;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>审批决策端点矩阵（Issue #334）：所有者校验、幂等决策与列表可见性。</summary>
public sealed class ApprovalEndpointsTests : IAsyncDisposable
{
    private static readonly AgentUserContext Owner = new()
    {
        UserId = "user-1", TenantId = "tenant-1", IsAuthenticated = true
    };

    private static readonly AgentUserContext Stranger = new()
    {
        UserId = "user-2", TenantId = "tenant-1", IsAuthenticated = true
    };

    private readonly ToolApprovalService _service = new();
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    public ApprovalEndpointsTests()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        // TypedResults.Forbid 需要认证方案；覆盖 cookie 的 302 跳转为 403，便于断言。
        builder.Services.AddAuthentication("test").AddCookie("test", options =>
        {
            options.Events.OnRedirectToAccessDenied = redirect =>
            {
                redirect.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddSingleton<IToolApprovalService>(_service);
        _app = builder.Build();
        // 测试身份经 X-Test-User 切换（owner=stranger 路径复用同一宿主）。
        _app.Use(async (context, next) =>
        {
            AgentUserContext user = context.Request.Headers["X-Test-User"].ToString() == "stranger" ? Stranger : Owner;
            context.Features.Set(new AgentRequestFeature("trace", user));
            await next(context);
        });
        _app.MapGroup("/api/v1/agent").MapApprovals();
        _app.StartAsync().GetAwaiter().GetResult();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    private async Task<ToolApprovalRecord> CreateApprovalAsync(
        string userId = "user-1", string conversationId = "conversation-1")
    {
        return await _service.OpenAsync(new ToolApprovalRequest(
            "tenant-1", userId, conversationId, "trace-1", "send_email", "call-1",
            """{"to":["a@example.com"],"subject":"hi"}""",
            TimeSpan.FromMinutes(5)));
    }

    [Fact]
    public async Task Approve_ByOwner_ApprovesAndIsIdempotent()
    {
        ToolApprovalRecord approval = await CreateApprovalAsync();

        using HttpResponseMessage approved = await _client.PostAsync(
            $"/api/v1/agent/conversations/conversation-1/approvals/{approval.ApprovalId}/approve", null);
        using HttpResponseMessage repeat = await _client.PostAsync(
            $"/api/v1/agent/conversations/conversation-1/approvals/{approval.ApprovalId}/approve", null);
        // 迟到的拒绝同样不再改变状态：重复决策不触发二次执行。
        using HttpResponseMessage lateDeny = await _client.PostAsync(
            $"/api/v1/agent/conversations/conversation-1/approvals/{approval.ApprovalId}/deny", null);

        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        ToolApprovalRecord? approvedRecord = await approved.Content.ReadFromJsonAsync<ToolApprovalRecord>();
        Assert.Equal(ToolApprovalState.Approved, approvedRecord!.State);
        Assert.Equal("user-1", approvedRecord.DecidedBy);
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);
        ToolApprovalRecord? repeatRecord = await repeat.Content.ReadFromJsonAsync<ToolApprovalRecord>();
        Assert.Equal(ToolApprovalState.Approved, repeatRecord!.State);
        Assert.Equal(HttpStatusCode.OK, lateDeny.StatusCode);
        ToolApprovalRecord? deniedRecord = await lateDeny.Content.ReadFromJsonAsync<ToolApprovalRecord>();
        Assert.Equal(ToolApprovalState.Approved, deniedRecord!.State);
    }

    [Theory]
    [InlineData("approve/", ToolApprovalState.Approved)]
    [InlineData("deny/", ToolApprovalState.Denied)]
    [InlineData("deny", ToolApprovalState.Denied)]
    public async Task Decide_ByOwner_UsesMatchedAction(string action, ToolApprovalState expected)
    {
        ToolApprovalRecord approval = await CreateApprovalAsync();

        using HttpResponseMessage response = await _client.PostAsync(
            $"/api/v1/agent/conversations/conversation-1/approvals/{approval.ApprovalId}/{action}", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        ToolApprovalRecord? result = await response.Content.ReadFromJsonAsync<ToolApprovalRecord>();
        Assert.Equal(expected, result!.State);
    }

    [Fact]
    public async Task Decide_ByNonOwnerOrUnknownOrCrossConversation_Rejected()
    {
        ToolApprovalRecord approval = await CreateApprovalAsync();

        using HttpRequestMessage strangerRequest = new(HttpMethod.Post,
            $"/api/v1/agent/conversations/conversation-1/approvals/{approval.ApprovalId}/approve");
        strangerRequest.Headers.Add("X-Test-User", "stranger");
        using HttpResponseMessage strangerResponse = await _client.SendAsync(strangerRequest);
        Assert.Equal(HttpStatusCode.Forbidden, strangerResponse.StatusCode);

        using HttpResponseMessage unknown = await _client.PostAsync(
            "/api/v1/agent/conversations/conversation-1/approvals/missing-id/approve", null);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        using HttpResponseMessage crossConversation = await _client.PostAsync(
            $"/api/v1/agent/conversations/other-conversation/approvals/{approval.ApprovalId}/approve", null);
        Assert.Equal(HttpStatusCode.NotFound, crossConversation.StatusCode);
    }

    [Fact]
    public async Task GetAndList_ExposeOnlyOwnerRecords()
    {
        ToolApprovalRecord owned = await CreateApprovalAsync();
        await CreateApprovalAsync(userId: "user-2");

        using HttpResponseMessage detail = await _client.GetAsync(
            $"/api/v1/agent/conversations/conversation-1/approvals/{owned.ApprovalId}");
        using HttpResponseMessage list = await _client.GetAsync(
            "/api/v1/agent/conversations/conversation-1/approvals");

        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        ToolApprovalRecord? detailRecord = await detail.Content.ReadFromJsonAsync<ToolApprovalRecord>();
        Assert.Equal(owned.ApprovalId, detailRecord!.ApprovalId);
        ToolApprovalRecord[]? records = await list.Content.ReadFromJsonAsync<ToolApprovalRecord[]>();
        Assert.NotNull(records);
        Assert.All(records!, record => Assert.Equal("user-1", record.UserId));
        Assert.Contains(owned.ApprovalId, records!.Select(record => record.ApprovalId));
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }
}
