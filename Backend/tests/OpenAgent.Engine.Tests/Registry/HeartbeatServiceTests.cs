using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using OpenAgent.Engine.Abstractions;
using OpenAgent.Engine.Models;
using OpenAgent.Engine.Runtime;
using Xunit;

namespace OpenAgent.Engine.Tests.Registry;

public sealed class HeartbeatServiceTests
{
    [Fact]
    public async Task StopAsync_DuringInitialRegistration_CancelsBeforeDeregistering()
    {
        using var started = new CancellationTokenSource();
        var lifetime = new Mock<IHostApplicationLifetime>();
        lifetime.SetupGet(host => host.ApplicationStarted).Returns(started.Token);
        using ServiceProvider services = new ServiceCollection().AddOptions().BuildServiceProvider();
        var options = services.GetRequiredService<IOptionsMonitor<HeartbeatOptions>>();
        var registry = new Mock<IEngineRegistry>();
        var registrationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool registrationEnded = false;
        registry.Setup(value => value.RegisterAsync(It.IsAny<CancellationToken>()))
            .Returns(async (CancellationToken token) =>
            {
                registrationStarted.SetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                finally
                {
                    registrationEnded = true;
                }
            });
        bool deregisteredAfterRegistration = false;
        registry.Setup(value => value.DeregisterAsync(It.IsAny<CancellationToken>()))
            .Callback(() => deregisteredAfterRegistration = registrationEnded)
            .Returns(Task.CompletedTask);
        using var service = new HeartbeatService(
            registry.Object, NullLogger<HeartbeatService>.Instance, options, lifetime.Object);

        await service.StartAsync(CancellationToken.None);
        registry.Verify(value => value.RegisterAsync(It.IsAny<CancellationToken>()), Times.Never);
        started.Cancel();
        await registrationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(deregisteredAfterRegistration);
        registry.Verify(value => value.RegisterAsync(It.IsAny<CancellationToken>()), Times.Once);
        registry.Verify(value => value.DeregisterAsync(It.IsAny<CancellationToken>()), Times.Once);
    }
}
