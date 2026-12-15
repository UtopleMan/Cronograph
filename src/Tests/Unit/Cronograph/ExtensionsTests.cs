using Cronograph.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Cronograph.Tests.Unit.Cronograph;

public class ExtensionsTests
{
    [Fact]
    public void AddCronograph_registers_one_instance_as_the_scheduler_and_the_hosted_service()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCronograph(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();

        var hosted = Assert.Single(provider.GetServices<IHostedService>());

        Assert.Same(provider.GetRequiredService<ICronograph>(), hosted);
    }
}
