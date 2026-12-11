using System.Diagnostics;
using System.Text.Json;
using Serilog.Context;
using Serilog.Events;
using Xunit;

namespace Serilog.Formatting.Datadog.Tests;

public class FormatterTests
{
    private static (List<string> Lines, Serilog.Core.Logger Logger) Capture(Action<DatadogLogOptions>? configure = null)
    {
        var writer = new LineWriter();
        var logger = DatadogLogging.CreateLogger(o =>
        {
            o.Output = writer;
            configure?.Invoke(o);
        }, LogEventLevel.Verbose);
        return (writer.Lines, logger);
    }

    private static JsonElement Single(List<string> lines)
    {
        Assert.Single(lines);
        return JsonDocument.Parse(lines[0]).RootElement;
    }

    [Fact]
    public void Writes_lowercase_reserved_keys_with_the_rendered_message()
    {
        var (lines, log) = Capture();
        log.Information("Processed {OrderId} for {Customer} in {Elapsed} ms", 42, "acme", 12.5);

        var e = Single(lines);
        Assert.Equal("info", e.GetProperty("status").GetString());
        Assert.Equal("Processed 42 for acme in 12.5 ms", e.GetProperty("message").GetString());
        Assert.False(e.TryGetProperty("level", out _));
        Assert.Equal(42, e.GetProperty("OrderId").GetInt32());
        Assert.Equal("acme", e.GetProperty("Customer").GetString());
        Assert.True(DateTimeOffset.TryParse(e.GetProperty("timestamp").GetString(), out _));
        Assert.EndsWith("Z", e.GetProperty("timestamp").GetString());
    }

    [Theory]
    [InlineData(LogEventLevel.Verbose, "trace")]
    [InlineData(LogEventLevel.Debug, "debug")]
    [InlineData(LogEventLevel.Information, "info")]
    [InlineData(LogEventLevel.Warning, "warning")]
    [InlineData(LogEventLevel.Error, "error")]
    [InlineData(LogEventLevel.Fatal, "critical")]
    public void Maps_every_level_to_a_Datadog_status(LogEventLevel level, string status)
    {
        var (lines, log) = Capture();
        log.ForContext("level", "app-level").ForContext("status", "app-status").Write(level, "x");
        var e = Single(lines);
        Assert.Equal(status, e.GetProperty("status").GetString());
        Assert.False(e.TryGetProperty("level", out _));
        Assert.Equal("app-level", e.GetProperty("properties").GetProperty("level").GetString());
        Assert.Equal("app-status", e.GetProperty("properties").GetProperty("status").GetString());
    }

    [Fact]
    public void Each_event_is_exactly_one_line_even_with_newlines_in_message_and_stack()
    {
        var (lines, log) = Capture();
        log.Error(new InvalidOperationException("bad\nthing"), "line one\nline two");

        Assert.Single(lines);
        Assert.DoesNotContain('\n', lines[0].TrimEnd('\n'));
        Assert.Equal("line one\nline two", Single(lines).GetProperty("message").GetString());
    }

    [Fact]
    public void Errors_carry_kind_message_and_stack()
    {
        var (lines, log) = Capture();
        try { throw new InvalidOperationException("boom"); }
        catch (Exception ex) { log.Error(ex, "Failed"); }

        var error = Single(lines).GetProperty("error");
        Assert.Equal("System.InvalidOperationException", error.GetProperty("kind").GetString());
        Assert.Equal("boom", error.GetProperty("message").GetString());
        Assert.Contains("FormatterTests", error.GetProperty("stack").GetString());
    }

    [Fact]
    public void Warnings_with_an_exception_keep_only_the_stack_so_they_stay_warnings()
    {
        var (lines, log) = Capture();
        log.Warning(new TimeoutException("slow"), "Retrying");

        var e = Single(lines);
        Assert.Equal("warning", e.GetProperty("status").GetString());
        var error = e.GetProperty("error");
        Assert.False(error.TryGetProperty("kind", out _));
        Assert.False(error.TryGetProperty("message", out _));
        Assert.Contains("TimeoutException", error.GetProperty("stack").GetString());
    }

    [Fact]
    public void Reserved_property_names_move_under_properties_so_they_cannot_override_Datadog()
    {
        var (lines, log) = Capture();
        log.ForContext("service", "evil").ForContext("host", "h").ForContext("status", "ok").ForContext("dd.env", "x")
            .Information("Hello {message}", "inner");

        var e = Single(lines);
        Assert.False(e.TryGetProperty("service", out _));
        Assert.False(e.TryGetProperty("host", out _));
        Assert.Equal("info", e.GetProperty("status").GetString());
        Assert.Equal("Hello inner", e.GetProperty("message").GetString());
        var props = e.GetProperty("properties");
        Assert.Equal("evil", props.GetProperty("service").GetString());
        Assert.Equal("h", props.GetProperty("host").GetString());
        Assert.Equal("ok", props.GetProperty("status").GetString());
        Assert.Equal("x", props.GetProperty("dd.env").GetString());
        Assert.Equal("inner", props.GetProperty("message").GetString());
    }

    [Fact]
    public void SourceContext_becomes_logger_name()
    {
        var (lines, log) = Capture();
        log.ForContext<FormatterTests>().Information("x");

        var e = Single(lines);
        Assert.Equal(typeof(FormatterTests).FullName, e.GetProperty("logger").GetProperty("name").GetString());
        Assert.False(e.TryGetProperty("SourceContext", out _));
    }

    [Fact]
    public void Datadog_tracer_properties_become_dd_trace_and_span_ids()
    {
        var (lines, log) = Capture();
        using (LogContext.PushProperty("dd_trace_id", "1234567890123456789"))
        using (LogContext.PushProperty("dd_span_id", "987654321"))
        using (LogContext.PushProperty("dd_service", "svc"))
        using (LogContext.PushProperty("dd_env", "dev"))
        using (LogContext.PushProperty("dd_version", "1.0"))
        {
            log.Information("x");
        }

        var e = Single(lines);
        Assert.Equal("1234567890123456789", e.GetProperty("dd").GetProperty("trace_id").GetString());
        Assert.Equal("987654321", e.GetProperty("dd").GetProperty("span_id").GetString());
        foreach (var dropped in new[] { "dd_trace_id", "dd_span_id", "dd_service", "dd_env", "dd_version" })
        {
            Assert.False(e.TryGetProperty(dropped, out _), dropped);
        }
    }

    [Fact]
    public void Activity_ids_are_used_when_opted_in_and_the_tracer_injected_nothing()
    {
        var (lines, log) = Capture(o => o.UseActivityTraceIds = true);
        using var activity = new Activity("op").SetIdFormat(ActivityIdFormat.W3C).Start();
        log.Information("x");

        var dd = Single(lines).GetProperty("dd");
        var trace = activity.TraceId.ToHexString();
        var span = activity.SpanId.ToHexString();
        Assert.Equal(Convert.ToUInt64(trace[16..], 16).ToString(), dd.GetProperty("trace_id").GetString());
        Assert.Equal(Convert.ToUInt64(span, 16).ToString(), dd.GetProperty("span_id").GetString());
    }

    [Fact]
    public void Activity_ids_are_off_by_default()
    {
        var (lines, log) = Capture();
        using var activity = new Activity("op").SetIdFormat(ActivityIdFormat.W3C).Start();
        log.Information("x");

        Assert.False(Single(lines).TryGetProperty("dd", out _));
    }

    [Fact]
    public void Message_template_and_quoted_strings_are_opt_in()
    {
        var (lines, log) = Capture(o => { o.IncludeMessageTemplate = true; o.QuoteStringsInMessage = true; });
        log.Information("Hi {Name}", "bob");

        var e = Single(lines);
        Assert.Equal("Hi \"bob\"", e.GetProperty("message").GetString());
        Assert.Equal("Hi {Name}", e.GetProperty("message_template").GetString());
    }

    [Fact]
    public void Formats_and_structures_render_like_Serilog()
    {
        var (lines, log) = Capture();
        log.Information("At {When:yyyy-MM-dd} pos {@Pos} {Missing}", new DateTime(2026, 12, 11), new { X = 1, Y = 2 });

        var e = Single(lines);
        Assert.Equal("At 2026-12-11 pos { X: 1, Y: 2 } {Missing}", e.GetProperty("message").GetString());
        Assert.Equal(1, e.GetProperty("Pos").GetProperty("X").GetInt32());
        Assert.False(e.GetProperty("Pos").TryGetProperty("_typeTag", out _));
    }

    [Fact]
    public void Aligned_strings_are_padded_without_quotes()
    {
        var (lines, log) = Capture();
        log.Information("[{R,7}] [{L,-6}] [{Long,2}]", "right", "left", "toolong");

        Assert.Equal("[  right] [left  ] [toolong]", Single(lines).GetProperty("message").GetString());
    }

    [Fact]
    public void Exceptions_that_misbehave_never_lose_the_event()
    {
        var (lines, log) = Capture();
        log.Error(new NullMessageException(), "null message");
        log.Error(new ThrowingToStringException(), "throwing ToString");
        log.Fatal(new ThrowingMessageException(), "throwing Message");

        Assert.Equal(3, lines.Count);
        var events = lines.Select(l => JsonDocument.Parse(l).RootElement).ToList();
        Assert.Equal("", events[0].GetProperty("error").GetProperty("message").GetString());
        Assert.StartsWith(typeof(ThrowingToStringException).FullName + ": tts", events[1].GetProperty("error").GetProperty("stack").GetString());
        Assert.Equal("<Message threw InvalidOperationException>", events[2].GetProperty("error").GetProperty("message").GetString());
        Assert.Equal("critical", events[2].GetProperty("status").GetString());
    }

    [Fact]
    public void A_formatter_failure_still_writes_a_minimal_line()
    {
        var writer = new LineWriter();
        using var log = new LoggerConfiguration()
            .WriteTo.Sink(new DatadogStdoutSink(new ThrowingFormatter(), writer))
            .CreateLogger();
        log.Warning("Template {X}", 1);

        var e = JsonDocument.Parse(writer.Lines.Single()).RootElement;
        Assert.Equal("warning", e.GetProperty("status").GetString());
        Assert.Equal("Template {X}", e.GetProperty("message").GetString());
        Assert.Contains("broken", e.GetProperty("formatter_error").GetString());
    }

    private sealed class NullMessageException : Exception
    {
        public override string Message => null!;
    }

    private sealed class ThrowingToStringException : Exception
    {
        public ThrowingToStringException() : base("tts") { }
        public override string ToString() => throw new InvalidOperationException("ToString blew up");
    }

    private sealed class ThrowingMessageException : Exception
    {
        public override string Message => throw new InvalidOperationException("Message blew up");
    }

    private sealed class ThrowingFormatter : ITextFormatter
    {
        public void Format(LogEvent logEvent, TextWriter output)
        {
            output.Write("{\"partial\":");
            throw new InvalidOperationException("broken");
        }
    }

    [Fact]
    public void Concurrent_writes_never_interleave()
    {
        var (lines, log) = Capture();
        Parallel.For(0, 2000, i => log.Information("Event {I} {Pad}", i, new string('x', 500)));

        Assert.Equal(2000, lines.Count);
        foreach (var line in lines) JsonDocument.Parse(line);
    }
}
