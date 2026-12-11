using System;
using System.IO;
using System.Text;
using Serilog.Core;
using Serilog.Events;

namespace Serilog.Formatting.Datadog;

internal sealed class DatadogStdoutSink : ILogEventSink
{
    private static readonly Lazy<TextWriter> RawStdout = new(() =>
        TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = false }));

    private readonly ITextFormatter _formatter;
    private readonly TextWriter _output;
    private readonly object _sync;

    public DatadogStdoutSink(ITextFormatter formatter, TextWriter? output)
    {
        _formatter = formatter;
        _output = output ?? RawStdout.Value;
        _sync = output is null ? RawStdout : new object();
    }

    public void Emit(LogEvent logEvent)
    {
        var line = new StringWriter();
        _formatter.Format(logEvent, line);
        var text = line.ToString();
        lock (_sync)
        {
            _output.Write(text);
            _output.Flush();
        }
    }
}
