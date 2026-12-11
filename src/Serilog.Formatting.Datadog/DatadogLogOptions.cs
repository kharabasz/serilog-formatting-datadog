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

    public int? MaxLineBytes { get; set; }

    internal const int EcsMaxLineBytes = 16_000;
    internal const int LambdaMaxLineBytes = 256_000;

    internal int ResolveMaxLineBytes()
    {
        if (MaxLineBytes is { } explicitLimit) return explicitLimit > 0 ? explicitLimit : 0;
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ECS_CONTAINER_METADATA_URI_V4"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ECS_CONTAINER_METADATA_URI")))
        {
            return EcsMaxLineBytes;
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME"))) return LambdaMaxLineBytes;
        return 0;
    }

    internal static DatadogLogOptions From(Action<DatadogLogOptions>? configure)
    {
        var options = new DatadogLogOptions();
        configure?.Invoke(options);
        return options;
    }
}
