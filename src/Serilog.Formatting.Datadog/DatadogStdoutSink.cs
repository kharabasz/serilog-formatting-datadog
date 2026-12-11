using System;
using System.Globalization;
using System.IO;
using System.Text;
using Serilog.Core;
using Serilog.Debugging;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace Serilog.Formatting.Datadog;

internal sealed class DatadogStdoutSink : ILogEventSink
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly Lazy<Stream> RawStdout = new(Console.OpenStandardOutput);

    private readonly ITextFormatter _formatter;
    private readonly TextWriter? _output;
    private readonly object _sync = new();

    public DatadogStdoutSink(ITextFormatter formatter, TextWriter? output)
    {
        _formatter = formatter;
        _output = output;
    }

    public void Emit(LogEvent logEvent)
    {
        var line = Render(logEvent);

        if (_output is not null)
        {
            lock (_sync)
            {
                _output.Write(line);
                _output.Flush();
            }
            return;
        }

        var bytes = Utf8.GetBytes(line);
        var stdout = RawStdout.Value;
        lock (Console.Out)
        {
            stdout.Write(bytes, 0, bytes.Length);
            stdout.Flush();
        }
    }

    private string Render(LogEvent logEvent)
    {
        var buffer = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            _formatter.Format(logEvent, buffer);
            return buffer.ToString();
        }
        catch (Exception failure)
        {
            SelfLog.WriteLine("Serilog.Formatting.Datadog could not format an event: {0}", failure);
            return Fallback(logEvent, failure);
        }
    }

    private static string Fallback(LogEvent logEvent, Exception failure)
    {
        var output = new StringWriter(CultureInfo.InvariantCulture);
        output.Write("{\"timestamp\":");
        JsonValueFormatter.WriteQuotedJsonString(
            logEvent.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture), output);
        output.Write(",\"status\":\"");
        output.Write(DatadogJsonFormatter.ToStatus(logEvent.Level));
        output.Write("\",\"message\":");
        JsonValueFormatter.WriteQuotedJsonString(logEvent.MessageTemplate.Text, output);
        output.Write(",\"formatter_error\":");
        JsonValueFormatter.WriteQuotedJsonString(failure.GetType().FullName + ": " + failure.Message, output);
        output.Write("}\n");
        return output.ToString();
    }
}
