using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenAgent.Engine.Hosting;
using OpenAgent.Engine.Hosting.Authentication;
using OpenAgent.Engine.Hosting.Security;
using System.Net;
using Xunit;

namespace OpenAgent.Engine.Tests.Hosting;

public class LoginThrottleTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        public DateTimeOffset UtcNowValue { get; set; } =
            new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => UtcNowValue;
    }

    private static (MemoryLoginThrottle Throttle, FakeTimeProvider Clock) CreateThrottle(
        int maxFailures = 3, int lockoutSeconds = 300)
    {
        var clock = new FakeTimeProvider();
        var throttle = new MemoryLoginThrottle(new AgentAuthenticationOptions
        {
            LoginMaxFailures = maxFailures,
            LoginLockoutSeconds = lockoutSeconds
        }, clock);
        return (throttle, clock);
    }

    [Fact]
    public void IsLockedOut_NoFailures_ReturnsFalse()
    {
        (MemoryLoginThrottle throttle, _) = CreateThrottle();

        Assert.False(throttle.IsLockedOut("admin", out TimeSpan retryAfter));
        Assert.Equal(TimeSpan.Zero, retryAfter);
    }

    [Fact]
    public void RecordFailure_ReachingThreshold_LocksOutForConfiguredDuration()
    {
        (MemoryLoginThrottle throttle, FakeTimeProvider clock) = CreateThrottle();

        throttle.RecordFailure("admin");
        throttle.RecordFailure("admin");
        Assert.False(throttle.IsLockedOut("admin", out _));

        throttle.RecordFailure("admin");
        Assert.True(throttle.IsLockedOut("admin", out TimeSpan retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(300), retryAfter);
    }

    [Fact]
    public void IsLockedOut_DuringLockout_CountsDownRemainingTime()
    {
        (MemoryLoginThrottle throttle, FakeTimeProvider clock) = CreateThrottle();

        for (int i = 0; i < 3; i++)
        {
            throttle.RecordFailure("admin");
        }

        clock.UtcNowValue += TimeSpan.FromSeconds(100);
        Assert.True(throttle.IsLockedOut("admin", out TimeSpan retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(200), retryAfter);
    }

    [Fact]
    public void IsLockedOut_AfterLockoutExpires_ResetsFailureCount()
    {
        (MemoryLoginThrottle throttle, FakeTimeProvider clock) = CreateThrottle();

        for (int i = 0; i < 3; i++)
        {
            throttle.RecordFailure("admin");
        }

        clock.UtcNowValue += TimeSpan.FromSeconds(301);
        Assert.False(throttle.IsLockedOut("admin", out _));

        // The counter restarted, so a single new failure does not re-lock.
        throttle.RecordFailure("admin");
        Assert.False(throttle.IsLockedOut("admin", out _));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData(" admin ")]
    [InlineData("ADMIN")]
    public void UnknownCredentialsCannotCreateOrLockAnAccount(string username)
    {
        var (throttle, _) = CreateThrottle(maxFailures: 1);
        throttle.RecordFailure(username);
        Assert.False(throttle.IsLockedOut(username, out _));
        Assert.False(throttle.IsLockedOut("admin", out _));
    }

    [Fact]
    public void RecordSuccess_ClearsFailureCount()
    {
        (MemoryLoginThrottle throttle, _) = CreateThrottle();

        throttle.RecordFailure("admin");
        throttle.RecordFailure("admin");
        throttle.RecordSuccess("admin");
        throttle.RecordFailure("admin");

        Assert.False(throttle.IsLockedOut("admin", out _));
    }

    [Fact]
    public void RecordFailure_TracksUsernamesIndependently()
    {
        (MemoryLoginThrottle throttle, FakeTimeProvider clock) = CreateThrottle();

        for (int i = 0; i < 3; i++)
        {
            throttle.RecordFailure("admin");
        }

        Assert.True(throttle.IsLockedOut("admin", out _));
        Assert.False(throttle.IsLockedOut("test", out _));

        // Case-insensitive keying: mixed-case variants cannot evade the counter.
        Assert.True(throttle.IsLockedOut("Admin", out _));
    }

    [Fact]
    public void IsLockedOut_CaseInsensitiveUsername_MatchesLockedAccount()
    {
        (MemoryLoginThrottle throttle, _) = CreateThrottle(lockoutSeconds: 60);

        for (int i = 0; i < 3; i++)
        {
            throttle.RecordFailure("admin");
        }

        Assert.True(throttle.IsLockedOut("ADMIN", out TimeSpan retryAfter));
        Assert.Equal(TimeSpan.FromSeconds(60), retryAfter);
    }

    [Fact]
    public void RecordFailure_NullOrWhitespaceUsername_IsIgnored()
    {
        (MemoryLoginThrottle throttle, _) = CreateThrottle(maxFailures: 1);

        throttle.RecordFailure("");
        throttle.RecordFailure("   ");
        Assert.False(throttle.IsLockedOut("", out _));
    }

    [Fact]
    public async Task BasicHandler_AfterThreeFailures_RejectsValidCredentialsWithRetryAfter()
    {
        // Authentication handlers are cached per DI scope and bound to the
        // HttpContext they were initialized with, so each attempt runs in a
        // fresh scope. ILoginThrottle is a singleton and stays shared.
        using ServiceProvider provider = CreateProvider("Authentication:LoginMaxFailures", "3");
        string Encode(string username, string password) =>
            $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"))}";

        AuthenticateResult FailedLogin(string username, string password)
        {
            using IServiceScope scope = provider.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Headers.Authorization = Encode(username, password);
            return context.AuthenticateAsync(BasicAuthenticationHandler.SchemeName)
                .GetAwaiter().GetResult();
        }

        Assert.False(FailedLogin("admin", "wrong-1").Succeeded);
        Assert.False(FailedLogin("admin", "wrong-2").Succeeded);
        Assert.False(FailedLogin("admin", "wrong-3").Succeeded);

        // Correct credentials are rejected while the lockout is active.
        using IServiceScope lockedScope = provider.CreateScope();
        var lockedContext = new DefaultHttpContext { RequestServices = lockedScope.ServiceProvider };
        lockedContext.Request.Headers.Authorization = Encode("admin", "admin");
        AuthenticateResult lockedResult = await lockedContext.AuthenticateAsync(
            BasicAuthenticationHandler.SchemeName);

        Assert.False(lockedResult.Succeeded);
        Assert.NotNull(lockedResult.Failure);
        Assert.Contains("temporarily locked", lockedResult.Failure.Message);
        Assert.False(lockedContext.Response.Headers.ContainsKey("Retry-After"));
        Assert.False(lockedContext.Response.Headers.ContainsKey("WWW-Authenticate"));
        await lockedContext.ChallengeAsync(BasicAuthenticationHandler.SchemeName);
        Assert.Equal(401, lockedContext.Response.StatusCode);
        string retryAfter = lockedContext.Response.Headers["Retry-After"].ToString();
        Assert.False(string.IsNullOrWhiteSpace(retryAfter));
        Assert.True(int.TryParse(retryAfter, out int seconds) && seconds is >= 1 and <= 300);
    }

    [Fact]
    public async Task BasicHandler_TwoFailuresThenSuccess_DoesNotLockOut()
    {
        using ServiceProvider provider = CreateProvider("Authentication:LoginMaxFailures", "3");
        string Encode(string username, string password) =>
            $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"))}";

        AuthenticateResult Login(string username, string password)
        {
            using IServiceScope scope = provider.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Headers.Authorization = Encode(username, password);
            return context.AuthenticateAsync(BasicAuthenticationHandler.SchemeName)
                .GetAwaiter().GetResult();
        }

        Assert.False(Login("test", "wrong-1").Succeeded);
        Assert.False(Login("test", "wrong-2").Succeeded);
        // Success resets the counter.
        Assert.True(Login("test", "test").Succeeded);
        Assert.False(Login("test", "wrong-3").Succeeded);

        // Only one consecutive failure remains: the account is not locked.
        Assert.True(Login("test", "test").Succeeded);
    }

    [Fact]
    public async Task BasicAuthentication_AfterThreeFailures_Returns401WithRetryAfterHeader()
    {
        await using WebApplication app = await StartApplicationAsync(new Dictionary<string, string?>
        {
            ["Authentication:Mode"] = "Basic",
            ["Authentication:AllowDevelopmentAnonymous"] = "false",
            ["Authentication:LoginMaxFailures"] = "3",
            ["Authentication:LoginLockoutSeconds"] = "300"
        });
        using var client = new HttpClient { BaseAddress = GetAddress(app) };

        for (int i = 0; i < 3; i++)
        {
            HttpResponseMessage failed = await AuthenticateAsync(client, "wrong");
            Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        }

        HttpResponseMessage locked = await AuthenticateAsync(client, "admin");

        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        string? retryAfter = locked.Headers.TryGetValues("Retry-After", out var values)
            ? values.FirstOrDefault()
            : null;
        Assert.False(string.IsNullOrWhiteSpace(retryAfter));
        Assert.True(int.TryParse(retryAfter, out int seconds) && seconds is >= 1 and <= 300);
    }

    [Fact]
    public async Task BasicAuthentication_SuccessAfterFailures_ResetsCounter()
    {
        await using WebApplication app = await StartApplicationAsync(new Dictionary<string, string?>
        {
            ["Authentication:Mode"] = "Basic",
            ["Authentication:LoginMaxFailures"] = "3"
        });
        using var client = new HttpClient { BaseAddress = GetAddress(app) };

        for (int i = 0; i < 2; i++)
        {
            HttpResponseMessage failed = await AuthenticateAsync(client, "wrong");
            Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        }

        HttpResponseMessage success = await AuthenticateAsync(client, "admin");
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);

        // One more failure after the reset is not enough to lock out.
        HttpResponseMessage failedAgain = await AuthenticateAsync(client, "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, failedAgain.StatusCode);

        HttpResponseMessage stillValid = await AuthenticateAsync(client, "admin");
        Assert.Equal(HttpStatusCode.OK, stillValid.StatusCode);
    }

    private static ServiceProvider CreateProvider(params string[] settings)
    {
        var configurationValues = new Dictionary<string, string?>
        {
            ["Authentication:Mode"] = "Basic",
            ["Authentication:BasicTenantId"] = "tenant-a"
        };
        for (int i = 0; i + 1 < settings.Length; i += 2)
        {
            configurationValues[settings[i]] = settings[i + 1];
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configurationValues)
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHostEnvironment>(new LoginThrottleTestEnvironment());
        services.AddAgentHost(configuration, options =>
        {
            options.EnableCors = false;
            options.EnableSwagger = false;
            options.EnableHealthChecks = false;
            options.EnableOpenTelemetry = false;
        });
        return services.BuildServiceProvider();
    }

    private static async Task<WebApplication> StartApplicationAsync(
        IReadOnlyDictionary<string, string?> settings)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAgentHost(builder.Configuration, options =>
        {
            options.EnableCors = false;
            options.EnableSwagger = false;
            options.EnableHealthChecks = false;
            options.EnableOpenTelemetry = false;
        });
        WebApplication app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/api/v1/agent/me", () => Results.Ok()).RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    private static Task<HttpResponseMessage> AuthenticateAsync(HttpClient client, string password)
    {
        client.DefaultRequestHeaders.Authorization = new("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"admin:{password}")));
        return client.GetAsync("/api/v1/agent/me");
    }

    private static Uri GetAddress(WebApplication app)
    {
        var server = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>();
        string address = server.Features
            .Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?
            .Addresses.Single()
            ?? throw new InvalidOperationException("Server address was unavailable.");
        return new Uri(address);
    }

    private sealed class LoginThrottleTestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = nameof(LoginThrottleTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
