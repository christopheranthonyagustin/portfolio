using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Mindora.App;
using Mindora.Core.Options;

namespace Mindora.Tests.Unit;

public class ConfigurationTests
{
    [Fact]
    public void Environment_variables_override_nested_options()
    {
        // Regression: MINDORA__Receiver__Port used to be bound outside the Mindora section and silently ignored.
        Environment.SetEnvironmentVariable("MINDORA__Ingestion__ScanIntervalSeconds", "1234");
        Environment.SetEnvironmentVariable("MINDORA__Publishing__Enabled", "false");
        try
        {
            var cfg = new ConfigurationBuilder();
            cfg.AddMindoraConfiguration(Path.Combine(Path.GetTempPath(), "mindora-no-such-config.json"));
            var services = new ServiceCollection().AddLogging();
            services.AddMindora(cfg.Build());
            var o = services.BuildServiceProvider().GetRequiredService<MindoraOptions>();
            Assert.Equal(1234, o.Ingestion.ScanIntervalSeconds);
            Assert.False(o.Publishing.Enabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MINDORA__Ingestion__ScanIntervalSeconds", null);
            Environment.SetEnvironmentVariable("MINDORA__Publishing__Enabled", null);
        }
    }
}
