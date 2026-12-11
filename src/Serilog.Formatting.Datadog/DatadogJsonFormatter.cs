using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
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

    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly DatadogLogOptions _options;
    private readonly JsonValueFormatter _values = new(typeTagName: null);
    private readonly int _maxLineBytes;

    public DatadogJsonFormatter() : this(new DatadogLogOptions())
    {
    }

    public DatadogJsonFormatter(DatadogLogOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _maxLineBytes = options.ResolveMaxLineBytes();
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        if (logEvent is null) throw new ArgumentNullException(nameof(logEvent));
        if (output is null) throw new ArgumentNullException(nameof(output));

        var limit = _maxLineBytes;
        if (limit <= 0)
        {
            WriteEvent(logEvent, output, null, null);
            output.Write('\n');
            return;
        }

        var buffer = new StringWriter(CultureInfo.InvariantCulture);
        var line = buffer.GetStringBuilder();
        var spans = new List<Span>(8);
        WriteEvent(logEvent, buffer, line, spans);

        if (line.Length * 3 > limit)
        {
            var bytes = ByteCount(line);
            if (bytes > limit)
            {
                output.Write(Truncate(logEvent, line, spans, limit, bytes));
                output.Write('\n');
                return;
            }
        }

        output.Write(line);
        output.Write('\n');
    }

    private void WriteEvent(LogEvent logEvent, TextWriter output, StringBuilder? line, List<Span>? spans)
    {
        var json = new JsonObjectWriter(output, line);
        json.Begin();

        var start = json.Name("timestamp");
        JsonValueFormatter.WriteQuotedJsonString(
            logEvent.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture), output);
        Mark(spans, line, SpanKind.Fixed, start);

        start = json.Name("status");
        output.Write('"');
        output.Write(ToStatus(logEvent.Level));
        output.Write('"');
        Mark(spans, line, SpanKind.Fixed, start);

        start = json.Name("message");
        JsonValueFormatter.WriteQuotedJsonString(RenderMessage(logEvent), output);
        Mark(spans, line, SpanKind.Message, start);

        if (_options.IncludeMessageTemplate)
        {
            start = json.Name("message_template");
            JsonValueFormatter.WriteQuotedJsonString(logEvent.MessageTemplate.Text, output);
            Mark(spans, line, SpanKind.Optional, start);
        }

        if (logEvent.Properties.TryGetValue(SourceContext, out var sourceContext) && ScalarText(sourceContext) is { Length: > 0 } loggerName)
        {
            start = json.Name("logger");
            output.Write("{\"name\":");
            JsonValueFormatter.WriteQuotedJsonString(loggerName, output);
            output.Write('}');
            Mark(spans, line, SpanKind.Fixed, start);
        }

        if (logEvent.Exception is { } exception)
        {
            start = json.Name("error");
            var detail = logEvent.Level >= LogEventLevel.Error;
            WriteError(output, detail ? ExceptionKind(exception) : null, detail ? ExceptionMessage(exception) : null, ExceptionText(exception));
            Mark(spans, line, SpanKind.Error, start);
        }

        if (TraceIds(logEvent) is ({ } traceId, var spanId))
        {
            start = json.Name("dd");
            output.Write("{\"trace_id\":");
            JsonValueFormatter.WriteQuotedJsonString(traceId, output);
            if (!string.IsNullOrEmpty(spanId))
            {
                output.Write(",\"span_id\":");
                JsonValueFormatter.WriteQuotedJsonString(spanId!, output);
            }
            output.Write('}');
            Mark(spans, line, SpanKind.Fixed, start);
        }

        List<KeyValuePair<string, LogEventPropertyValue>>? collisions = null;
        foreach (var property in logEvent.Properties)
        {
            if (Consumed.Contains(property.Key)) continue;
            if (IsReserved(property.Key))
            {
                (collisions ??= new()).Add(property);
                continue;
            }

            start = json.Name(property.Key);
            _values.Format(property.Value, output);
            Mark(spans, line, SpanKind.Optional, start);
        }

        if (collisions is not null)
        {
            start = json.Name("properties");
            var nested = new JsonObjectWriter(output, null);
            nested.Begin();
            foreach (var property in collisions)
            {
                nested.Name(property.Key);
                _values.Format(property.Value, output);
            }
            nested.End();
            Mark(spans, line, SpanKind.Optional, start);
        }

        json.End();
    }

    private static void Mark(List<Span>? spans, StringBuilder? line, SpanKind kind, int start)
    {
        if (spans is not null && line is not null) spans.Add(new Span(kind, start, line.Length));
    }

    private static void WriteError(TextWriter output, string? kind, string? message, string stack)
    {
        var error = new JsonObjectWriter(output, null);
        error.Begin();
        if (kind is not null)
        {
            error.Name("kind");
            JsonValueFormatter.WriteQuotedJsonString(kind, output);
        }
        if (message is not null)
        {
            error.Name("message");
            JsonValueFormatter.WriteQuotedJsonString(message, output);
        }
        error.Name("stack");
        JsonValueFormatter.WriteQuotedJsonString(stack, output);
        error.End();
    }

    private string Truncate(LogEvent logEvent, StringBuilder line, List<Span> spans, int limit, int originalBytes)
    {
        const int Slack = 64;
        const int ErrorMessageBytes = 512;
        var tail = ",\"truncated\":true,\"original_bytes\":" + originalBytes.ToString(CultureInfo.InvariantCulture);
        var reserve = Utf8.GetByteCount(tail) + ",\"dropped_properties\":0000000".Length + Slack;

        var fixedBytes = 2;
        var hasError = false;
        foreach (var span in spans)
        {
            if (span.Kind == SpanKind.Fixed) fixedBytes += ByteCount(line, span) + 1;
            if (span.Kind == SpanKind.Error) hasError = true;
        }

        var output = new StringWriter(CultureInfo.InvariantCulture);
        var used = 1;
        var first = true;
        output.Write('{');

        void Append(string piece)
        {
            if (!first)
            {
                output.Write(',');
                used++;
            }
            first = false;
            output.Write(piece);
            used += Utf8.GetByteCount(piece);
        }

        foreach (var span in spans)
        {
            switch (span.Kind)
            {
                case SpanKind.Fixed:
                    Append(line.ToString(span.Start, span.End - span.Start));
                    break;
                case SpanKind.Message:
                {
                    var available = limit - fixedBytes - reserve - "\"message\":".Length;
                    var budget = hasError ? Math.Max(256, available / 4) : available;
                    Append("\"message\":" + Quote(Shorten(RenderMessage(logEvent), budget)));
                    break;
                }
                case SpanKind.Error:
                {
                    var exception = logEvent.Exception!;
                    var detail = logEvent.Level >= LogEventLevel.Error;
                    var kind = detail ? ExceptionKind(exception) : null;
                    var message = detail ? Shorten(ExceptionMessage(exception), ErrorMessageBytes) : null;
                    var head = new StringWriter(CultureInfo.InvariantCulture);
                    WriteError(head, kind, message, string.Empty);
                    var remainingFixed = 0;
                    var after = false;
                    foreach (var other in spans)
                    {
                        if (other.Start == span.Start) after = true;
                        else if (after && other.Kind == SpanKind.Fixed) remainingFixed += ByteCount(line, other) + 1;
                    }
                    var budget = limit - used - remainingFixed - reserve - "\"error\":".Length - Utf8.GetByteCount(head.ToString()) + 2;
                    var stack = new StringWriter(CultureInfo.InvariantCulture);
                    WriteError(stack, kind, message, Shorten(ExceptionText(exception), budget));
                    Append("\"error\":" + stack);
                    break;
                }
            }
        }

        output.Write(tail);
        used += Utf8.GetByteCount(tail);

        var dropped = 0;
        var tailReserve = ",\"dropped_properties\":0000000".Length + 1;
        foreach (var span in spans)
        {
            if (span.Kind != SpanKind.Optional) continue;
            var cost = ByteCount(line, span) + 1;
            if (used + cost + tailReserve > limit)
            {
                dropped++;
                continue;
            }
            Append(line.ToString(span.Start, span.End - span.Start));
        }

        if (dropped > 0) Append("\"dropped_properties\":" + dropped.ToString(CultureInfo.InvariantCulture));
        output.Write('}');
        return output.ToString();
    }

    private static int ByteCount(StringBuilder line)
    {
        var count = 0;
        foreach (var chunk in line.GetChunks()) count += Utf8.GetByteCount(chunk.Span);
        return count;
    }

    private static int ByteCount(StringBuilder line, Span span) => Utf8.GetByteCount(line.ToString(span.Start, span.End - span.Start));

    private static string Shorten(string value, int maxJsonBytes)
    {
        const string Marker = "...[truncated]";
        if (Utf8.GetByteCount(Quote(value)) <= maxJsonBytes) return value;
        if (maxJsonBytes <= Marker.Length + 2) return Marker;

        var chars = Math.Min(value.Length, maxJsonBytes);
        while (chars > 0)
        {
            var cut = chars;
            if (char.IsHighSurrogate(value[cut - 1])) cut--;
            var candidate = value.Substring(0, cut) + Marker;
            var size = Utf8.GetByteCount(Quote(candidate));
            if (size <= maxJsonBytes) return candidate;
            chars = Math.Min(chars - 1, (int)((long)chars * maxJsonBytes / size * 95 / 100));
        }
        return Marker;
    }

    private static string Quote(string value)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture);
        JsonValueFormatter.WriteQuotedJsonString(value, output);
        return output.ToString();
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
                    && logEvent.Properties.TryGetValue(property.PropertyName, out var value)
                    && value is ScalarValue { Value: string raw })
                {
                    WriteAligned(writer, raw, property.Alignment);
                    continue;
                }

                property.Render(logEvent.Properties, writer, CultureInfo.InvariantCulture);
            }
        }
        return writer.ToString();
    }

    private static void WriteAligned(TextWriter writer, string value, Alignment? alignment)
    {
        if (alignment is not { } a || value.Length >= a.Width)
        {
            writer.Write(value);
            return;
        }

        var pad = new string(' ', a.Width - value.Length);
        if (a.Direction == AlignmentDirection.Left)
        {
            writer.Write(value);
            writer.Write(pad);
        }
        else
        {
            writer.Write(pad);
            writer.Write(value);
        }
    }

    private static string ExceptionKind(Exception exception)
    {
        var type = exception.GetType();
        return type.FullName ?? type.Name;
    }

    private static string ExceptionMessage(Exception exception)
    {
        try
        {
            return exception.Message ?? string.Empty;
        }
        catch (Exception failure)
        {
            return "<Message threw " + failure.GetType().Name + ">";
        }
    }

    private static string ExceptionText(Exception exception)
    {
        try
        {
            var text = exception.ToString();
            if (!string.IsNullOrEmpty(text)) return text;
        }
        catch (Exception)
        {
        }

        string? stack = null;
        try
        {
            stack = exception.StackTrace;
        }
        catch (Exception)
        {
        }

        var head = ExceptionKind(exception) + ": " + ExceptionMessage(exception);
        return string.IsNullOrEmpty(stack) ? head : head + "\n" + stack;
    }

    private (string? TraceId, string? SpanId) TraceIds(LogEvent logEvent)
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

        return (string.IsNullOrEmpty(traceId) ? null : traceId, spanId);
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

    private enum SpanKind
    {
        Fixed,
        Message,
        Error,
        Optional,
    }

    private readonly struct Span
    {
        public Span(SpanKind kind, int start, int end)
        {
            Kind = kind;
            Start = start;
            End = end;
        }

        public SpanKind Kind { get; }
        public int Start { get; }
        public int End { get; }
    }

    private sealed class JsonObjectWriter
    {
        private readonly TextWriter _output;
        private readonly StringBuilder? _line;
        private bool _any;

        public JsonObjectWriter(TextWriter output, StringBuilder? line)
        {
            _output = output;
            _line = line;
        }

        public void Begin() => _output.Write('{');

        public void End() => _output.Write('}');

        public int Name(string name)
        {
            if (_any) _output.Write(',');
            _any = true;
            var start = _line?.Length ?? -1;
            JsonValueFormatter.WriteQuotedJsonString(name, _output);
            _output.Write(':');
            return start;
        }
    }
}
