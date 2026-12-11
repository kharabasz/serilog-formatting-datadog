using System;
using System.IO;

namespace Serilog.Formatting.Datadog;

public sealed class DatadogLogOptions
{
    public bool IncludeMessageTemplate { get; set; }

    public bool QuoteStringsInMessage { get; set; }

    public bool UseActivityTraceIds { get; set; }

    public TextWriter? Output { get; set; }

    public Action<LoggerConfiguration>? ConfigureLogger { get; set; }

    internal static DatadogLogOptions From(Action<DatadogLogOptions>? configure)
    {
        var options = new DatadogLogOptions();
        configure?.Invoke(options);
        return options;
    }
}
