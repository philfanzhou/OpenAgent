using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenAgent.Capabilities.Email;
using OpenAgent.Contracts.Capabilities;
using OpenAgent.Contracts.Configuration;
using OpenAgent.Contracts.Security;
using Xunit;

namespace OpenAgent.Capabilities.Tests.Email;

public sealed class EmailCapabilitySourceTests
{
    private static readonly AgentUserContext User = new()
    {
        UserId = "user-1", TenantId = "tenant-1", IsAuthenticated = true
    };

    private static EmailCapabilitySource CreateSource(
        EmailOptions options,
        RecordingEmailSender? sender = null) =>
        new(sender ?? new RecordingEmailSender(), Options.Create(options));

    private static EmailOptions Configured() => new()
    {
        Host = "smtp.example.com",
        Port = 587,
        From = "noreply@example.com"
    };

    [Fact]
    public async Task DiscoverAsync_UnconfiguredServer_HidesTool()
    {
        EmailCapabilitySource source = CreateSource(new EmailOptions());
        IReadOnlyList<CapabilityDefinition> definitions = await source.DiscoverAsync("agent-1", new AgentConfig(), User, CancellationToken.None);
        Assert.Empty(definitions);
    }

    [Fact]
    public async Task DiscoverAsync_ConfiguredServer_DeclaresApprovalPolicy()
    {
        EmailCapabilitySource source = CreateSource(Configured());
        IReadOnlyList<CapabilityDefinition> definitions = await source.DiscoverAsync("agent-1", new AgentConfig(), User, CancellationToken.None);

        CapabilityDefinition definition = Assert.Single(definitions);
        Assert.Equal("send_email", definition.Name);
        Assert.NotNull(definition.Approval);
        Assert.Equal("发送邮件", definition.Approval!.Action);
    }

    [Fact]
    public void BuildPreview_IncludesRecipientsSubjectAndBody()
    {
        IReadOnlyDictionary<string, object?> arguments = new Dictionary<string, object?>
        {
            ["to"] = JsonSerializer.Deserialize<JsonElement>("""["alice@example.com","bob@example.com"]"""),
            ["subject"] = "Quarterly report",
            ["body"] = "Please find the report attached."
        };

        string preview = EmailCapabilitySource.BuildPreview(arguments);

        using JsonDocument document = JsonDocument.Parse(preview);
        Assert.Equal("alice@example.com", document.RootElement.GetProperty("to")[0].GetString());
        Assert.Equal("Quarterly report", document.RootElement.GetProperty("subject").GetString());
        Assert.Equal("Please find the report attached.", document.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task Invoke_ValidArguments_SendsOnceAndReturnsDeliverySummary()
    {
        RecordingEmailSender sender = new();
        EmailCapabilitySource source = CreateSource(Configured(), sender);
        CapabilityDefinition definition = (await source.DiscoverAsync("agent-1", new AgentConfig(), User, CancellationToken.None)).Single();

        ToolResult result = await definition.Invoke(new Dictionary<string, object?>
        {
            ["to"] = JsonSerializer.Deserialize<JsonElement>("""["alice@example.com"]"""),
            ["subject"] = "Hello",
            ["body"] = "World"
        }, CancellationToken.None);

        Assert.False(result.IsError);
        OutboundEmail message = Assert.Single(sender.Sent);
        Assert.Equal(["alice@example.com"], message.To);
        Assert.Equal("Hello", message.Subject);
        Assert.Equal("World", message.Body);
        Assert.Contains("\"delivered\":true", result.Content);
    }

    [Fact]
    public async Task Invoke_InvalidArguments_ReturnsErrorEnvelopeWithoutSending()
    {
        RecordingEmailSender sender = new();
        EmailCapabilitySource source = CreateSource(Configured(), sender);
        CapabilityDefinition definition = (await source.DiscoverAsync("agent-1", new AgentConfig(), User, CancellationToken.None)).Single();

        ToolResult missingTo = await definition.Invoke(new Dictionary<string, object?>
        {
            ["subject"] = "Hello",
            ["body"] = "World"
        }, CancellationToken.None);
        ToolResult invalidAddress = await definition.Invoke(new Dictionary<string, object?>
        {
            ["to"] = JsonSerializer.Deserialize<JsonElement>("""["not-an-address"]"""),
            ["subject"] = "Hello",
            ["body"] = "World"
        }, CancellationToken.None);
        ToolResult emptySubject = await definition.Invoke(new Dictionary<string, object?>
        {
            ["to"] = JsonSerializer.Deserialize<JsonElement>("""["alice@example.com"]"""),
            ["subject"] = " ",
            ["body"] = "World"
        }, CancellationToken.None);

        Assert.True(missingTo.IsError);
        Assert.True(invalidAddress.IsError);
        Assert.True(emptySubject.IsError);
        Assert.Contains("invalid_arguments", missingTo.Content);
        Assert.Empty(sender.Sent);
    }

    [Fact]
    public async Task Invoke_SenderFailure_ReturnsStableErrorEnvelope()
    {
        RecordingEmailSender sender = new() { Fail = true };
        EmailCapabilitySource source = CreateSource(Configured(), sender);
        CapabilityDefinition definition = (await source.DiscoverAsync("agent-1", new AgentConfig(), User, CancellationToken.None)).Single();

        ToolResult result = await definition.Invoke(new Dictionary<string, object?>
        {
            ["to"] = JsonSerializer.Deserialize<JsonElement>("""["alice@example.com"]"""),
            ["subject"] = "Hello",
            ["body"] = "World"
        }, CancellationToken.None);

        Assert.True(result.IsError);
        Assert.Contains("email_send_failed", result.Content);
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        internal List<OutboundEmail> Sent { get; } = [];
        internal bool Fail { get; set; }

        public Task SendAsync(OutboundEmail message, CancellationToken cancellationToken = default)
        {
            if (Fail)
            {
                throw new IOException("smtp unavailable");
            }
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }
}
