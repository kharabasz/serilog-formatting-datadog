using System.Text;
using System.Text.Json;
using Serilog.Context;
using Serilog.Events;
using Xunit;

namespace Serilog.Formatting.Datadog.Tests;

[CollectionDefinition("environment", DisableParallelization = true)]
public class EnvironmentCollection
{
}

[Collection("environment")]
public class TruncationTests
{
    private static (List<string> Lines, Serilog.Core.Logger Logger) Capture(int? maxLineBytes)
    {
        var writer = new LineWriter();
        var logger = DatadogLogging.CreateLogger(o =>
        {
            o.Output = writer;
            o.MaxLineBytes = maxLineBytes;
        }, LogEventLevel.Verbose);
        return (writer.Lines, logger);
    }

    private static JsonElement Parse(string line, int limit)
    {
        Assert.True(Encoding.UTF8.GetByteCount(line) <= limit, $"line is {Encoding.UTF8.GetByteCount(line)} bytes, limit {limit}");
        return JsonDocument.Parse(line).RootElement;
    }

    [Fact]
    public void Lines_under_the_limit_are_untouched()
    {
        var (lines, log) = Capture(16_000);
        log.ForContext("SourceContext", "App.Svc").Information("Hello {Name}", "world");
        log.Dispose();

        var e = JsonDocument.Parse(lines.Single()).RootElement;
        Assert.Equal("Hello world", e.GetProperty("message").GetString());
        Assert.False(e.TryGetProperty("truncated", out _));
    }

    [Fact]
    public void A_long_message_is_cut_and_the_line_stays_under_the_limit()
    {
        var (lines, log) = Capture(16_000);
        log.ForContext("SourceContext", "App.Svc")
            .ForContext("dd_trace_id", "123")
            .ForContext("dd_span_id", "456")
            .Information("Payload {Body}", new string('x', 40_000));
        log.Dispose();

        var e = Parse(lines.Single(), 16_000);
        Assert.Equal("info", e.GetProperty("status").GetString());
        Assert.Equal("App.Svc", e.GetProperty("logger").GetProperty("name").GetString());
        Assert.Equal("123", e.GetProperty("dd").GetProperty("trace_id").GetString());
        Assert.Equal("456", e.GetProperty("dd").GetProperty("span_id").GetString());
        Assert.True(e.GetProperty("truncated").GetBoolean());
        Assert.True(e.GetProperty("original_bytes").GetInt32() > 80_000);
        var message = e.GetProperty("message").GetString()!;
        Assert.StartsWith("Payload xxx", message);
        Assert.EndsWith("...[truncated]", message);
        Assert.True(message.Length > 10_000);
    }

    [Fact]
    public void A_huge_exception_keeps_kind_message_and_part_of_the_stack()
    {
        var (lines, log) = Capture(16_000);
        var inner = new InvalidOperationException(new string('m', 5_000));
        log.Error(new AggregateException(Enumerable.Repeat(inner, 30)), "Batch {Id} failed", 7);
        log.Dispose();

        var e = Parse(lines.Single(), 16_000);
        Assert.Equal("error", e.GetProperty("status").GetString());
        Assert.Equal("Batch 7 failed", e.GetProperty("message").GetString());
        var error = e.GetProperty("error");
        Assert.Equal("System.AggregateException", error.GetProperty("kind").GetString());
        Assert.True(error.GetProperty("message").GetString()!.Length <= 512);
        var stack = error.GetProperty("stack").GetString()!;
        Assert.StartsWith("System.AggregateException", stack);
        Assert.EndsWith("...[truncated]", stack);
        Assert.True(stack.Length > 8_000);
    }

    [Fact]
    public void Properties_are_kept_while_they_fit_and_the_rest_are_counted()
    {
        var (lines, log) = Capture(4_000);
        var logger = log.ForContext("Small", 1);
        for (var i = 0; i < 20; i++) logger = logger.ForContext($"Big{i:00}", new string('p', 500));
        logger.Warning("Many properties");
        log.Dispose();

        var e = Parse(lines.Single(), 4_000);
        Assert.Equal("Many properties", e.GetProperty("message").GetString());
        Assert.Equal(1, e.GetProperty("Small").GetInt32());
        var kept = e.EnumerateObject().Count(p => p.Name.StartsWith("Big"));
        Assert.InRange(kept, 1, 19);
        Assert.Equal(20 - kept, e.GetProperty("dropped_properties").GetInt32());
    }

    [Fact]
    public void Multibyte_and_escaped_text_is_cut_on_a_valid_boundary()
    {
        var (lines, log) = Capture(2_000);
        var text = string.Concat(Enumerable.Repeat("zażółć 🙂 \"q\" \u0001\t", 2_000));
        log.Information("{Text}", text);
        log.Dispose();

        var line = lines.Single();
        var e = Parse(line, 2_000);
        var message = e.GetProperty("message").GetString()!;
        Assert.EndsWith("...[truncated]", message);
        Assert.DoesNotContain('�', message);
        var body = message[..^"...[truncated]".Length];
        Assert.False(body.Length > 0 && char.IsHighSurrogate(body[^1]));
        Assert.StartsWith(body, text);
    }

    [Fact]
    public void Zero_or_negative_disables_the_limit()
    {
        foreach (var limit in new[] { 0, -1 })
        {
            var (lines, log) = Capture(limit);
            log.Information("{Body}", new string('x', 300_000));
            log.Dispose();
            var e = JsonDocument.Parse(lines.Single()).RootElement;
            Assert.Equal(300_000, e.GetProperty("message").GetString()!.Length);
        }
    }

    [Fact]
    public void The_limit_is_detected_from_the_host_environment()
    {
        var names = new[] { "ECS_CONTAINER_METADATA_URI_V4", "ECS_CONTAINER_METADATA_URI", "AWS_LAMBDA_FUNCTION_NAME" };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, null);
            Assert.Equal(0, new DatadogLogOptions().ResolveMaxLineBytes());

            Environment.SetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME", "fn");
            Assert.Equal(DatadogLogOptions.LambdaMaxLineBytes, new DatadogLogOptions().ResolveMaxLineBytes());

            Environment.SetEnvironmentVariable("ECS_CONTAINER_METADATA_URI", "http://169.254.170.2/v3/x");
            Assert.Equal(DatadogLogOptions.EcsMaxLineBytes, new DatadogLogOptions().ResolveMaxLineBytes());

            Environment.SetEnvironmentVariable("ECS_CONTAINER_METADATA_URI", null);
            Environment.SetEnvironmentVariable("ECS_CONTAINER_METADATA_URI_V4", "http://169.254.170.2/v4/x");
            Assert.Equal(DatadogLogOptions.EcsMaxLineBytes, new DatadogLogOptions().ResolveMaxLineBytes());

            Assert.Equal(1234, new DatadogLogOptions { MaxLineBytes = 1234 }.ResolveMaxLineBytes());
            Assert.Equal(0, new DatadogLogOptions { MaxLineBytes = 0 }.ResolveMaxLineBytes());
        }
        finally
        {
            foreach (var n in names) Environment.SetEnvironmentVariable(n, saved[n]);
        }
    }

    [Fact]
    public void Tiny_limits_still_produce_valid_json()
    {
        var (lines, log) = Capture(300);
        log.Error(new InvalidOperationException(new string('e', 2_000)), "{Body}", new string('x', 2_000));
        log.Dispose();

        var e = JsonDocument.Parse(lines.Single()).RootElement;
        Assert.True(e.GetProperty("truncated").GetBoolean());
        Assert.Equal("error", e.GetProperty("status").GetString());
    }
}
