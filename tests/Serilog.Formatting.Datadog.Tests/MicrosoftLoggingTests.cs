using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Serilog.Formatting.Datadog.Tests;

public class MicrosoftLoggingTests
{
    private static (LineWriter Writer, IHost Host) BuildHost(Dictionary<string, string?>? settings = null)
    {
        var writer = new LineWriter();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = false, EnvironmentName = "Production" });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings ?? new());
        builder.Logging.AddDatadogJsonConsole(o => o.Output = writer);
        return (writer, builder.Build());
    }

    [Fact]
    public void Replaces_the_default_console_provider()
    {
        var (_, host) = BuildHost();
        var providers = host.Services.GetServices<ILoggerProvider>().Select(p => p.GetType().Name).ToList();
        Assert.DoesNotContain("ConsoleLoggerProvider", providers);
        Assert.Contains("DatadogLoggerProvider", providers);
    }

    [Fact]
    public void Calling_it_twice_keeps_one_provider_and_the_last_options()
    {
        var first = new LineWriter();
        var second = new LineWriter();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.AddDatadogJsonConsole(o => o.Output = first);
        builder.Logging.AddDatadogJsonConsole(o => o.Output = second);
        using var host = builder.Build();

        Assert.Single(host.Services.GetServices<ILoggerProvider>(), p => p.GetType().Name == "DatadogLoggerProvider");
        host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("X").LogWarning("once");
        Assert.Empty(first.Lines);
        Assert.Single(second.Lines);
    }

    [Fact]
    public void ILogger_events_carry_category_event_id_scopes_and_exceptions()
    {
        var (writer, host) = BuildHost();
        var logger = host.Services.GetRequiredService<ILogger<MicrosoftLoggingTests>>();

        using (logger.BeginScope(new Dictionary<string, object> { ["TenantId"] = "t-1" }))
        {
            logger.LogError(new EventId(7, "Boom"), new ArgumentException("nope"), "Order {OrderId} failed for {User}", 9, "ann");
        }

        var e = JsonDocument.Parse(writer.Lines.Single()).RootElement;
        Assert.Equal("error", e.GetProperty("status").GetString());
        Assert.Equal("Order 9 failed for ann", e.GetProperty("message").GetString());
        Assert.Equal(typeof(MicrosoftLoggingTests).FullName, e.GetProperty("logger").GetProperty("name").GetString());
        Assert.Equal(9, e.GetProperty("OrderId").GetInt32());
        Assert.Equal("t-1", e.GetProperty("TenantId").GetString());
        Assert.Equal(7, e.GetProperty("EventId").GetProperty("Id").GetInt32());
        Assert.Equal("System.ArgumentException", e.GetProperty("error").GetProperty("kind").GetString());
        Assert.False(e.TryGetProperty("{OriginalFormat}", out _));
    }

    [Fact]
    public void A_message_argument_wins_over_a_scope_property_with_the_same_name()
    {
        var (writer, host) = BuildHost();
        var logger = host.Services.GetRequiredService<ILogger<MicrosoftLoggingTests>>();

        using (logger.BeginScope(new Dictionary<string, object> { ["ConnectionId"] = "from-scope", ["TenantId"] = "t-1" }))
        {
            logger.LogInformation("Socket {ConnectionId} opened", "from-message");
        }

        var e = JsonDocument.Parse(writer.Lines.Single()).RootElement;
        Assert.Equal("Socket from-message opened", e.GetProperty("message").GetString());
        Assert.Equal("from-message", e.GetProperty("ConnectionId").GetString());
        Assert.Equal("t-1", e.GetProperty("TenantId").GetString());
    }

    [Fact]
    public void Activity_tracking_scope_ids_are_not_written()
    {
        var (writer, host) = BuildHost();
        var logger = host.Services.GetRequiredService<ILogger<MicrosoftLoggingTests>>();
        using var activity = new System.Diagnostics.Activity("request").Start();

        logger.LogInformation("Handled");

        var e = JsonDocument.Parse(writer.Lines.Single()).RootElement;
        Assert.False(e.TryGetProperty("TraceId", out _));
        Assert.False(e.TryGetProperty("SpanId", out _));
        Assert.False(e.TryGetProperty("ParentId", out _));
    }

    [Fact]
    public void Nested_scopes_from_other_loggers_still_reach_events()
    {
        var (writer, host) = BuildHost();
        var factory = host.Services.GetRequiredService<ILoggerFactory>();
        var outer = factory.CreateLogger("Outer");
        var inner = factory.CreateLogger("Inner");

        using (outer.BeginScope(new Dictionary<string, object> { ["RequestPath"] = "/orders" }))
        using (outer.BeginScope("Processing {Batch}", 3))
        {
            inner.LogInformation("Inside");
        }
        inner.LogInformation("Outside");

        var inside = JsonDocument.Parse(writer.Lines[0]).RootElement;
        Assert.Equal("/orders", inside.GetProperty("RequestPath").GetString());
        Assert.Equal(3, inside.GetProperty("Batch").GetInt32());
        var outside = JsonDocument.Parse(writer.Lines[1]).RootElement;
        Assert.False(outside.TryGetProperty("RequestPath", out _));
    }

    [Fact]
    public void Logging_LogLevel_configuration_still_filters()
    {
        var (writer, host) = BuildHost(new()
        {
            ["Logging:LogLevel:Default"] = "Warning",
            ["Logging:LogLevel:Noisy"] = "Error",
        });
        var factory = host.Services.GetRequiredService<ILoggerFactory>();

        factory.CreateLogger("App").LogInformation("dropped");
        factory.CreateLogger("App").LogWarning("kept");
        factory.CreateLogger("Noisy").LogWarning("dropped");
        factory.CreateLogger("Noisy").LogError("kept too");

        var messages = writer.Lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("message").GetString()).ToList();
        Assert.Equal(new[] { "kept", "kept too" }, messages);
    }

    [Fact]
    public void CreateLoggerFactory_works_without_a_host()
    {
        var writer = new LineWriter();
        using var factory = DatadogLogging.CreateLoggerFactory(o => o.Output = writer);
        factory.CreateLogger("Handler").LogDebug("hidden");
        factory.CreateLogger("Handler").LogWarning("Low {Disk}", "C:");

        var e = JsonDocument.Parse(writer.Lines.Single()).RootElement;
        Assert.Equal("warn", e.GetProperty("status").GetString());
        Assert.Equal("Low C:", e.GetProperty("message").GetString());
        Assert.Equal("Handler", e.GetProperty("logger").GetProperty("name").GetString());
    }

    [Fact]
    public void Serilog_native_sink_extension_works()
    {
        var writer = new LineWriter();
        using var log = new LoggerConfiguration().WriteTo.DatadogConsole(o => o.Output = writer).CreateLogger();
        log.Information("Hi {Who}", "you");

        Assert.Equal("Hi you", JsonDocument.Parse(writer.Lines.Single()).RootElement.GetProperty("message").GetString());
    }
}
