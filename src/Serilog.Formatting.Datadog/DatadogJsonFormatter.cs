using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Serilog.Events;
using Serilog.Formatting.Json;
using Serilog.Parsing;

namespace Serilog.Formatting.Datadog;

public sealed class DatadogJsonFormatter : ITextFormatter
{
    internal const string SourceContext = "SourceContext";

    private static readonly HashSet<string> Consumed = new(StringComparer.Ordinal)
    {
        SourceContext, "dd_trace_id", "dd_span_id", "dd_env", "dd_service", "dd_version",
    };

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "timestamp", "@timestamp", "_timestamp", "Timestamp", "eventTime", "date", "published_date",
        "host", "hostname", "message", "msg", "log", "service", "status", "severity", "level",
        "source", "ddsource", "ddtags", "env", "version", "trace_id", "span_id",
        "dd", "error", "logger", "lambda", "syslog", "contextMap", "named_tags",
        "message_template", "properties",
    };

    private readonly DatadogLogOptions _options;
    private readonly JsonValueFormatter _values = new(typeTagName: null);

    public DatadogJsonFormatter() : this(new DatadogLogOptions())
    {
    }

    public DatadogJsonFormatter(DatadogLogOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        if (logEvent is null) throw new ArgumentNullException(nameof(logEvent));
        if (output is null) throw new ArgumentNullException(nameof(output));

        var json = new JsonObjectWriter(output);
        json.Begin();

        json.Name("timestamp");
        JsonValueFormatter.WriteQuotedJsonString(
            logEvent.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture), output);

        json.Name("level");
        output.Write('"');
        output.Write(ToStatus(logEvent.Level));
        output.Write('"');

        json.Name("message");
        JsonValueFormatter.WriteQuotedJsonString(RenderMessage(logEvent), output);

        if (_options.IncludeMessageTemplate)
        {
            json.Name("message_template");
            JsonValueFormatter.WriteQuotedJsonString(logEvent.MessageTemplate.Text, output);
        }

        if (logEvent.Properties.TryGetValue(SourceContext, out var sourceContext) && ScalarText(sourceContext) is { Length: > 0 } loggerName)
        {
            json.Name("logger");
            output.Write("{\"name\":");
            JsonValueFormatter.WriteQuotedJsonString(loggerName, output);
            output.Write('}');
        }

        if (logEvent.Exception is { } exception)
        {
            WriteError(json, output, exception, logEvent.Level);
        }

        WriteTrace(json, output, logEvent);

        List<KeyValuePair<string, LogEventPropertyValue>>? collisions = null;
        foreach (var property in logEvent.Properties)
        {
            if (Consumed.Contains(property.Key)) continue;
            if (IsReserved(property.Key))
            {
                (collisions ??= new()).Add(property);
                continue;
            }

            json.Name(property.Key);
            _values.Format(property.Value, output);
        }

        if (collisions is not null)
        {
            json.Name("properties");
            var nested = new JsonObjectWriter(output);
            nested.Begin();
            foreach (var property in collisions)
            {
                nested.Name(property.Key);
                _values.Format(property.Value, output);
            }
            nested.End();
        }

        json.End();
        output.Write('\n');
    }

    internal static string ToStatus(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "trace",
        LogEventLevel.Debug => "debug",
        LogEventLevel.Information => "info",
        LogEventLevel.Warning => "warning",
        LogEventLevel.Error => "error",
        LogEventLevel.Fatal => "critical",
        _ => "info",
    };

    private static bool IsReserved(string name) =>
        Reserved.Contains(name) || name.StartsWith("dd.", StringComparison.Ordinal) || name.StartsWith("syslog.", StringComparison.Ordinal);

    private string RenderMessage(LogEvent logEvent)
    {
        var writer = new StringWriter(CultureInfo.InvariantCulture);
        foreach (var token in logEvent.MessageTemplate.Tokens)
        {
            if (token is TextToken text)
            {
                writer.Write(text.Text);
                continue;
            }

            if (token is PropertyToken property)
            {
                if (!_options.QuoteStringsInMessage
                    && property.Format is null
                    && property.Alignment is null
                    && logEvent.Properties.TryGetValue(property.PropertyName, out var value)
                    && value is ScalarValue { Value: string raw })
                {
                    writer.Write(raw);
                    continue;
                }

                property.Render(logEvent.Properties, writer, CultureInfo.InvariantCulture);
            }
        }
        return writer.ToString();
    }

    private static void WriteError(JsonObjectWriter json, TextWriter output, Exception exception, LogEventLevel level)
    {
        json.Name("error");
        var error = new JsonObjectWriter(output);
        error.Begin();
        if (level >= LogEventLevel.Error)
        {
            error.Name("kind");
            JsonValueFormatter.WriteQuotedJsonString(exception.GetType().FullName ?? exception.GetType().Name, output);
            error.Name("message");
            JsonValueFormatter.WriteQuotedJsonString(exception.Message, output);
        }
        error.Name("stack");
        JsonValueFormatter.WriteQuotedJsonString(exception.ToString(), output);
        error.End();
    }

    private void WriteTrace(JsonObjectWriter json, TextWriter output, LogEvent logEvent)
    {
        string? traceId = null;
        string? spanId = null;

        if (logEvent.Properties.TryGetValue("dd_trace_id", out var ddTrace))
        {
            traceId = ScalarText(ddTrace);
            if (logEvent.Properties.TryGetValue("dd_span_id", out var ddSpan)) spanId = ScalarText(ddSpan);
        }
        else if (_options.UseActivityTraceIds && logEvent.TraceId is { } activityTrace)
        {
            traceId = LowerDecimal(activityTrace.ToHexString());
            if (logEvent.SpanId is { } activitySpan) spanId = LowerDecimal(activitySpan.ToHexString());
        }

        if (string.IsNullOrEmpty(traceId)) return;

        json.Name("dd");
        var dd = new JsonObjectWriter(output);
        dd.Begin();
        dd.Name("trace_id");
        JsonValueFormatter.WriteQuotedJsonString(traceId!, output);
        if (!string.IsNullOrEmpty(spanId))
        {
            dd.Name("span_id");
            JsonValueFormatter.WriteQuotedJsonString(spanId!, output);
        }
        dd.End();
    }

    internal static string? LowerDecimal(string hex)
    {
        if (hex.Length < 16) return null;
        var value = ulong.Parse(hex.Substring(hex.Length - 16), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return value == 0 ? null : value.ToString(CultureInfo.InvariantCulture);
    }

    private static string? ScalarText(LogEventPropertyValue value) => value switch
    {
        ScalarValue { Value: null } => null,
        ScalarValue { Value: string s } => s,
        ScalarValue { Value: IFormattable f } => f.ToString(null, CultureInfo.InvariantCulture),
        ScalarValue scalar => scalar.Value.ToString(),
        _ => value.ToString(null, CultureInfo.InvariantCulture),
    };

    private sealed class JsonObjectWriter
    {
        private readonly TextWriter _output;
        private bool _any;

        public JsonObjectWriter(TextWriter output)
        {
            _output = output;
        }

        public void Begin() => _output.Write('{');

        public void End() => _output.Write('}');

        public void Name(string name)
        {
            if (_any) _output.Write(',');
            _any = true;
            JsonValueFormatter.WriteQuotedJsonString(name, _output);
            _output.Write(':');
        }
    }
}
