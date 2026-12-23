using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenAgent.Application.Execution.Admission;
using OpenAgent.Application.Exten;
using Xunit;

namespace OpenAgent.Application.Tests.Execution.Admission;

public sealed class AdmissionOptionsTests
{
    [Fact]
    public void Bind_Unconfigured_QueuesSixteenAndKeepsTheRuntimeConcurrencyOfEight()
    {
        ServiceCollection services = new();
        services.AddAgentApplication(new ConfigurationBuilder().Build());
        using ServiceProvider provider = services.BuildServiceProvider();

        AdmissionOptions options = provider.GetRequiredService<IOptions<AdmissionOptions>>().Value;

        Assert.Equal(16, options.MaxQueuedTurns);
        Assert.Equal(16, options.MaxQueuedPerTenant);
        Assert.Equal(4, options.MaxQueuedPerUser);
        Assert.Equal(8, options.MaxConcurrentTurns);
        Assert.Equal(8, options.MaxConcurrentPerTenant);
        Assert.Equal(2, options.MaxConcurrentPerUser);
        Assert.Equal(120, options.QueueTimeoutSeconds);
        // #349：内存压力准入默认可用余量阈值 10%，采样缓存 2 秒。
        Assert.Equal(10, options.MemoryPressureHeadroomPercent);
        Assert.Equal(2, options.MemoryPressureSamplingSeconds);
    }

    [Theory]
    [InlineData("MaxConcurrentTurns", "0")]
    [InlineData("MaxConcurrentTurns", "129")]
    [InlineData("MaxConcurrentPerTenant", "129")]
    [InlineData("MaxConcurrentPerUser", "0")]
    [InlineData("MaxQueuedPerUser", "-1")]
    [InlineData("MaxQueuedTurns", "-1")]
    [InlineData("MaxQueuedPerTenant", "4097")]
    [InlineData("QueueTimeoutSeconds", "0")]
    [InlineData("ExecutionTimeoutSeconds", "0")]
    [InlineData("RetryAfterSeconds", "0")]
    [InlineData("MemoryPressureHeadroomPercent", "0")]
    [InlineData("MemoryPressureHeadroomPercent", "51")]
    [InlineData("MemoryPressureSamplingSeconds", "0")]
    [InlineData("MemoryPressureSamplingSeconds", "61")]
    public void Bind_InvalidAdmissionLimits_RejectsConfiguration(string field, string value)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["RuntimeAdmission:" + field] = value }).Build();
        ServiceCollection services = new();
        services.AddAgentApplication(config);
        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AdmissionOptions>>().Value);
    }
}
