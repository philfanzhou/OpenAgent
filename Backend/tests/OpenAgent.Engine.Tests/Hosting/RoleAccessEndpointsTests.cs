using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Contracts.Requests;
using OpenAgent.Contracts.Security;
using OpenAgent.Engine.Hosting;
using OpenAgent.Engine.Host.Endpoints.Admin.Roles;
using OpenAgent.Engine.Host.Middleware;
using OpenAgent.Engine.Host.Security;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

/// <summary>管理端角色访问端点的校验与状态码；存储层行为由 Framework 的 PostgreSQL 测试覆盖。</summary>
public sealed class RoleAccessEndpointsTests : IAsyncDisposable
{
    private const string Base = "/api/v1/admin/role-access";
    private static readonly SsoIdentity Administrator = new("https://identity.example", "admin-1");
    private static readonly Guid Finance = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private readonly Mock<IRoleAccessStore> _store = new(MockBehavior.Strict);
    private readonly WebApplication _app;
    private readonly HttpClient _client;

    public RoleAccessEndpointsTests()
    {
        _store.Setup(store => store.GetAssignedRoleAsync("tenant-1", Administrator, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccessRole(AccessRole.AdminId, "Admin"));
        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(_store.Object);
        // Exercise the SSO administrator path using the Bearer scheme.
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddScheme<
            AuthenticationSchemeOptions, BearerAuthenticationHandler>(JwtBearerDefaults.AuthenticationScheme, _ => { });
        builder.Services.AddPlatformAdminPolicy();
        builder.Services.AddAgentErrorHandling();
        builder.Services.Configure<AgentHostOptions>(options =>
        {
            options.EnableCors = false;
            options.EnableSwagger = false;
            options.EnableHealthChecks = false;
            options.EnableOpenTelemetry = false;
        });
        _app = builder.Build();
        _app.UseAgentHost(builder.Configuration);
        _app.UseMiddleware<AgentUserContextMiddleware>();
        _app.MapRoleAccessEndpoints();
        _app.StartAsync().GetAwaiter().GetResult();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    [Fact]
    public async Task GetUsers_SearchRoleAndOffset_PassesTrimmedFilterToTheTenantStore()
    {
        UserRoleAssignment[] page =
        [
            new(Guid.NewGuid(), "alice", "alice@corp.com", Finance, 3, false, "https://identity.example", "sub-alice"),
            new(Guid.NewGuid(), "WangWu", null, Finance, 0, true, null, null)
        ];
        _store.Setup(store => store.ListUsersAsync("tenant-1", "wu", Finance, false, 5, 25, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRolePage(page, false));

        using HttpResponseMessage response = await _client.GetAsync($"{Base}/users?search=%20wu%20&roleId={Finance}&skip=5");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(Finance, json.RootElement.GetProperty("users")[0].GetProperty("roleId").GetGuid());
        Assert.Equal("alice@corp.com", json.RootElement.GetProperty("users")[0].GetProperty("email").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("users")[1].GetProperty("email").ValueKind);
        Assert.True(json.RootElement.GetProperty("users")[1].GetProperty("pending").GetBoolean());
        Assert.False(json.RootElement.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task GetUsers_TenantComesFromTheToken_NotFromAnotherTenantsStore()
    {
        _store.Setup(store => store.GetAssignedRoleAsync("tenant-2", Administrator, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccessRole(AccessRole.AdminId, "Admin"));
        _store.Setup(store => store.ListUsersAsync("tenant-2", null, null, false, 0, 25, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRolePage([], false));
        _client.DefaultRequestHeaders.Add("X-Test-Tenant", "tenant-2");

        using HttpResponseMessage response = await _client.GetAsync($"{Base}/users");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _store.Verify(store => store.ListUsersAsync("tenant-1", It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<bool>(),
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetUsers_InvalidFilterOrOffset_Returns400()
    {
        string[] queries =
        [
            $"{Base}/users?skip=-1",
            $"{Base}/users?search={new string('a', 257)}",
            $"{Base}/users?roleId={Finance}&unassigned=true",
            $"{Base}/users?roleId=not-a-guid"
        ];

        foreach (string query in queries)
        {
            using HttpResponseMessage response = await _client.GetAsync(query);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        _store.Verify(store => store.ListUsersAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Guid?>(),
            It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetUsers_ConflictingTenantClaims_ReturnsTenantMismatchBeforeRoleLookup()
    {
        _client.DefaultRequestHeaders.Add("X-Test-Tenant-Id", "tenant-2");
        using var response = await _client.GetAsync($"{Base}/users");

        await AssertForbiddenAsync(response, AgentErrorCode.TenantMismatch);
        _store.VerifyNoOtherCalls();
    }

    private static async Task AssertForbiddenAsync(HttpResponseMessage response, AgentErrorCode code)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal((int)code, json.RootElement.GetProperty("errorCode").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("traceId").GetString()));
    }

    [Fact]
    public async Task Routes_WithoutAdministratorRole_Return403AndKeepTheStoreUntouched()
    {
        _store.Setup(store => store.GetAssignedRoleAsync("tenant-1", Administrator, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccessRole(Finance, "Admin"));

        using HttpResponseMessage created = await _client.PostAsJsonAsync($"{Base}/invitations", new { login = "wangwu", roleId = Finance });
        using HttpResponseMessage listed = await _client.GetAsync($"{Base}/users");
        using HttpResponseMessage matched = await _client.GetAsync($"{Base}/users/match?login=alice");
        using HttpResponseMessage deleted = await _client.DeleteAsync($"{Base}/users/{Guid.NewGuid()}?revision=0");

        await AssertForbiddenAsync(created, AgentErrorCode.PermissionDenied);
        await AssertForbiddenAsync(listed, AgentErrorCode.PermissionDenied);
        await AssertForbiddenAsync(matched, AgentErrorCode.PermissionDenied);
        await AssertForbiddenAsync(deleted, AgentErrorCode.PermissionDenied);
        _store.Verify(store => store.CreateInvitationAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(store => store.ListUsersAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Guid?>(),
            It.IsAny<bool>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MatchUsers_UsesExactLoginInCurrentTenant()
    {
        UserRoleAssignment user = new(Guid.NewGuid(), "wangwu", "w+u@example.com", Finance, 3, false, "issuer", "sub");
        _store.Setup(store => store.MatchUsersAsync("tenant-1", "w+u@example.com", It.IsAny<CancellationToken>()))
            .ReturnsAsync([user]);
        UserRoleAssignment[]? matches = await _client.GetFromJsonAsync<UserRoleAssignment[]>(
            $"{Base}/users/match?login=%20w%2Bu%40example.com%20");
        Assert.Equal(user, Assert.Single(matches!));
    }

    [Theory]
    [InlineData("users/match")]
    [InlineData("users/match?login=alice%20smith")]
    public async Task MatchUsers_InvalidLogin_Returns400(string path)
    {
        using HttpResponseMessage response = await _client.GetAsync($"{Base}/{path}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(RoleAccessWriteResult.Saved, HttpStatusCode.NoContent)]
    [InlineData(RoleAccessWriteResult.NotFound, HttpStatusCode.NotFound)]
    [InlineData(RoleAccessWriteResult.Conflict, HttpStatusCode.Conflict)]
    public async Task DeleteUser_UsesRevisionAndAuthenticatedTenant(RoleAccessWriteResult result, HttpStatusCode status)
    {
        Guid id = Guid.NewGuid();
        _store.Setup(store => store.DeleteUserAsync("tenant-1", id, 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        using HttpResponseMessage response = await _client.DeleteAsync($"{Base}/users/{id}?revision=3");
        Assert.Equal(status, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("?revision=-1")]
    public async Task DeleteUser_RequiresRevision(string query)
    {
        using HttpResponseMessage response = await _client.DeleteAsync($"{Base}/users/{Guid.NewGuid()}{query}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateInvitation_ValidLogin_Returns201WithTheTrimmedLogin()
    {
        _store.Setup(store => store.CreateInvitationAsync("tenant-1", "WangWu@corp.com", Finance, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RoleAccessWriteResult.Saved);

        using HttpResponseMessage response = await _client.PostAsJsonAsync($"{Base}/invitations",
            new { login = "  WangWu@corp.com ", roleId = Finance });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData("""{"login":"wangwu","roleId":null}""")]
    [InlineData("""{"login":"wangwu"}""")]
    [InlineData("""{"login":"","roleId":"11111111-1111-1111-1111-111111111111"}""")]
    [InlineData("""{"login":"   ","roleId":"11111111-1111-1111-1111-111111111111"}""")]
    [InlineData("""{"login":"wang wu","roleId":"11111111-1111-1111-1111-111111111111"}""")]
    [InlineData("""{"login":"wang\twu","roleId":"11111111-1111-1111-1111-111111111111"}""")]
    [InlineData("""{"login":"wang\u0001wu","roleId":"11111111-1111-1111-1111-111111111111"}""")]
    public async Task CreateInvitation_MissingRoleOrUnusableLogin_Returns400(string body)
    {
        using HttpResponseMessage response = await _client.PostAsync($"{Base}/invitations",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        _store.Verify(store => store.CreateInvitationAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CreateInvitation_LoginTooLong_Returns400()
    {
        using HttpResponseMessage response = await _client.PostAsJsonAsync($"{Base}/invitations",
            new { login = new string('a', 257), roleId = Finance });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(RoleAccessWriteResult.Conflict, HttpStatusCode.Conflict,
        "This login is already in the user list. Change its role there instead.")]
    [InlineData(RoleAccessWriteResult.InvalidRole, HttpStatusCode.BadRequest, "Select a role belonging to this tenant.")]
    public async Task CreateInvitation_StoreRejectsLogin_ReturnsMatchingProblem(
        RoleAccessWriteResult result, HttpStatusCode status, string detail)
    {
        _store.Setup(store => store.CreateInvitationAsync("tenant-1", "wangwu", Finance, It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

        using HttpResponseMessage response = await _client.PostAsJsonAsync($"{Base}/invitations",
            new { login = "wangwu", roleId = Finance });

        Assert.Equal(status, response.StatusCode);
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(detail, json.RootElement.GetProperty("detail").GetString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task SetInvitationRole_RoleChanges_Returns204()
    {
        Guid invitation = Guid.NewGuid();
        _store.Setup(store => store.SetInvitationRoleAsync("tenant-1", invitation, Finance, It.IsAny<CancellationToken>()))
            .ReturnsAsync(RoleAccessWriteResult.Saved);

        using HttpResponseMessage response = await _client.PutAsJsonAsync($"{Base}/invitations/{invitation}",
            new { roleId = Finance });

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Theory]
    [InlineData("""{"roleId":null}""")]
    [InlineData("""{}""")]
    public async Task SetInvitationRole_WithoutRole_Returns400(string body)
    {
        using HttpResponseMessage response = await _client.PutAsync($"{Base}/invitations/{Guid.NewGuid()}",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        _store.Verify(store => store.SetInvitationRoleAsync(
            It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(RoleAccessWriteResult.NotFound, HttpStatusCode.NotFound)]
    [InlineData(RoleAccessWriteResult.InvalidRole, HttpStatusCode.BadRequest)]
    public async Task SetInvitationRole_StoreRejects_ReturnsMatchingProblem(RoleAccessWriteResult result, HttpStatusCode status)
    {
        _store.Setup(store => store.SetInvitationRoleAsync("tenant-1", It.IsAny<Guid>(), Finance, It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);

        using HttpResponseMessage response = await _client.PutAsJsonAsync($"{Base}/invitations/{Guid.NewGuid()}",
            new { roleId = Finance });

        Assert.Equal(status, response.StatusCode);
    }

    [Fact]
    public async Task DeleteInvitation_RemovedBySignIn_Returns404WithAHint()
    {
        _store.Setup(store => store.DeleteInvitationAsync("tenant-1", It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        using HttpResponseMessage response = await _client.DeleteAsync($"{Base}/invitations/{Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("The pre-assignment no longer exists because it was removed or the user has signed in since.",
            json.RootElement.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task GetUserSummary_ReturnsCounts()
    {
        _store.Setup(store => store.SummarizeUsersAsync("tenant-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UserRoleSummary(12, 5, 2, [new RoleMemberCount(Finance, 7)]));

        string body = await _client.GetStringAsync($"{Base}/users/summary");

        Assert.Equal("""{"total":12,"unassigned":5,"pending":2,"roles":[{"roleId":"11111111-1111-1111-1111-111111111111","count":7}]}""", body);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private sealed class BearerAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            ClaimsIdentity identity = new(
            [
                new Claim("iss", "https://identity.example"),
                new Claim("sub", "admin-1"),
                new Claim("tid", Request.Headers["X-Test-Tenant"].FirstOrDefault() ?? "tenant-1")
            ], JwtBearerDefaults.AuthenticationScheme);
            if (Request.Headers["X-Test-Tenant-Id"].FirstOrDefault() is { } tenant)
                identity.AddClaim(new Claim("tenant_id", tenant));
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), JwtBearerDefaults.AuthenticationScheme)));
        }
    }
}
