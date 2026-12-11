# Serilog.Formatting.Datadog

Write .NET logs to stdout as one JSON object per line, in the shape Datadog already understands. No log pipeline, remapper or `source:csharp` tag is needed. The message, status, exception and trace link all land where Datadog looks for them.

It works with anything that ships stdout to Datadog: the Datadog Lambda extension, ECS FireLens (aws-for-fluent-bit), the Datadog Agent on Kubernetes or a VM, and plain Docker log drivers.

## Why

Datadog maps a JSON log's message and status from a short list of lowercase keys (`message`, `msg`, `log` and `status`, `severity`, `level`). The common .NET formats miss it:

| Format | What Datadog shows |
|---|---|
| `AddJsonConsole()` (`LogLevel`, `Message`) | empty message, every log `info` |
| Serilog `CompactJsonFormatter` (`@mt`, `@l`) | empty message, every log `info` |
| Serilog `JsonFormatter` (`RenderedMessage`, `Level`) | empty message, every log `info` |

Datadog's built-in C# pipeline fixes these, but only for logs tagged `source:csharp`. Logs from Lambda arrive as `source:lambda`, and logs from FireLens usually arrive as `source:ecs` or with no source at all, so the pipeline never runs. This package writes keys that Datadog's default JSON preprocessing reads directly, so the source tag doesn't matter.

## Install

```bash
dotnet add package Serilog.Formatting.Datadog
```

It targets .NET 8 and .NET 10.

## Use

### ASP.NET Core, worker services, Lambda with ASP.NET Core hosting

Swap one line. If you used `AddJsonConsole()`, replace it:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddDatadogJsonConsole();
```

It removes the default console provider so you don't get each line twice, and adds a Serilog provider in its place. Keep logging through `ILogger<T>`. Your `Logging:LogLevel` settings in `appsettings.json` keep working, because filtering stays in `Microsoft.Extensions.Logging`.

### Lambda without a host

Create the factory once per process, outside the handler:

```csharp
public class Function
{
    private static readonly ILoggerFactory Logs = DatadogLogging.CreateLoggerFactory();
    private readonly ILogger<Function> _log = Logs.CreateLogger<Function>();

    public string Handler(Request request, ILambdaContext context)
    {
        _log.LogInformation("Handling {Name}", request.Name);
        return "ok";
    }
}
```

### Serilog's own API

```csharp
Log.Logger = new LoggerConfiguration()
    .Enrich.FromLogContext()
    .WriteTo.DatadogConsole()
    .CreateLogger();
```

`DatadogLogging.CreateLogger()` builds the same logger in one call. You can also pass `new DatadogJsonFormatter()` to any Serilog sink that takes an `ITextFormatter`.

## Output

```json
{"timestamp":"2026-12-11T09:10:11.8354932Z","level":"error","message":"Order lookup failed for 42","logger":{"name":"Orders.Api"},"error":{"kind":"System.InvalidOperationException","message":"order 42 is locked","stack":"System.InvalidOperationException: order 42 is locked\n   at ..."},"dd":{"trace_id":"6b1bbe2b000000000f4410f351bb47ab","span_id":"14502602683163577773"},"OrderId":42}
```

| Key | Content | Datadog uses it as |
|---|---|---|
| `timestamp` | UTC, ISO 8601 | log date |
| `level` | `trace`, `debug`, `info`, `warning`, `error`, `critical` | status |
| `message` | rendered message, strings unquoted | message |
| `logger.name` | `SourceContext` (the `ILogger<T>` category) | standard attribute |
| `error.stack` | `Exception.ToString()` | standard attribute, Error Tracking |
| `error.kind`, `error.message` | exception type and message, on `Error` and `Critical` only | Error Tracking |
| `dd.trace_id`, `dd.span_id` | from the Datadog tracer's log injection | trace link |
| everything else | your properties and scopes, at the top level | facets |

Serilog's `Fatal` becomes `critical`, and `Verbose` becomes `trace`, which Datadog shows as debug.

A `Warning` with an exception gets `error.stack` but no `error.kind` or `error.message`. The Datadog Lambda pipeline marks any log with `error.kind` or `error.message` as an error. Leaving them off keeps warnings as warnings on Lambda too.

### Property names Datadog reserves

A property called `service`, `host`, `status`, `message`, `level`, `env`, `version`, `source` or `trace_id` would override what Datadog sets, or hide your real message. So would anything starting with `dd.` or `syslog.`. The formatter writes these under a nested `properties` object instead. `LogContext.PushProperty("service", "x")` shows up as `@properties.service` and leaves the service tag alone.

### Trace correlation

Run the Datadog .NET tracer with `DD_LOGS_INJECTION=true`. It adds `dd_trace_id` and `dd_span_id` to each event, and the formatter writes them as `dd.trace_id` and `dd.span_id`, which Datadog reads on any source. It drops the tracer's `dd_service`, `dd_env` and `dd_version`, because the agent, extension or FireLens already tags service, env and version, and a second copy could override them.

If you trace with OpenTelemetry instead, set `UseActivityTraceIds = true`. The formatter then converts the current W3C activity's IDs to Datadog's decimal form. It's off by default, because ASP.NET Core creates activities even when nothing traces, and those IDs match no trace in Datadog.

## Options

```csharp
builder.Logging.AddDatadogJsonConsole(o =>
{
    o.IncludeMessageTemplate = true;
    o.QuoteStringsInMessage = true;
    o.UseActivityTraceIds = true;
    o.ConfigureLogger = lc => lc.Enrich.WithProperty("Team", "orders");
});
```

| Option | Default | Effect |
|---|---|---|
| `IncludeMessageTemplate` | `false` | adds `message_template` with the raw template |
| `QuoteStringsInMessage` | `false` | renders `"bob"` instead of `bob` in `message`, Serilog's default |
| `UseActivityTraceIds` | `false` | derives `dd.trace_id` from `Activity.Current` when the tracer injected nothing |
| `MaxLineBytes` | detected from the host | caps each line in UTF-8 bytes; `0` turns the cap off |
| `Output` | raw stdout | any `TextWriter`, for tests |
| `ConfigureLogger` | none | extra enrichers, filters or sinks |

## Long lines

Docker's log drivers split any line over 16 KB into pieces. On ECS with FireLens, a 20 KB event reached the intake as 3 records and a 100 KB event as 13, and none of them parsed as JSON. CloudWatch Logs, and so Lambda, caps an event at 256 KB.

So the formatter caps line size by host. It uses 16,000 bytes when `ECS_CONTAINER_METADATA_URI_V4` or `ECS_CONTAINER_METADATA_URI` is set, 256,000 bytes when `AWS_LAMBDA_FUNCTION_NAME` is set, and no cap anywhere else. A line over the cap still comes out as one JSON object. `timestamp`, `level`, `logger`, `dd` and `error.kind` stay intact. `message` and `error.stack` get cut and end in `...[truncated]`, `error.message` is cut to 512 bytes, and properties are kept in order while they fit. The line also gets `"truncated":true`, `original_bytes` and, if any properties were left out, `dropped_properties` with their count.

On Kubernetes, or anywhere else with a different limit, set `MaxLineBytes` yourself.

## Lambda notes

The .NET Lambda runtime rewrites everything written through `Console.Out`. With the Text log format it prefixes each line with the timestamp, request ID and level. With the JSON log format it wraps the whole line as an escaped string inside its own `message`, which turns structured JSON back into a string. This package writes to the raw stdout stream instead, so every line reaches the Datadog extension as the JSON object you logged, in both formats. Writes are synchronous and flushed per line, so nothing is lost when Lambda freezes the process between invocations. Each line goes out as a single write under the same lock `Console.Out` uses, so lines never interleave with `Console.WriteLine` output from other threads.

Because it skips the runtime's writer, Lambda's own log-level filter (`AWS_LAMBDA_LOG_LEVEL`) doesn't apply to these lines. Set levels in `Logging:LogLevel` or with `minimumLevel` instead.

## What was checked

- 35 unit tests on .NET 8 and .NET 10. They cover the output shape, levels, exceptions (including ones whose `Message` or `ToString()` throws), reserved names, trace IDs, `ILogger` scopes and event IDs, `Logging:LogLevel` filtering, concurrent writes and line truncation.
- Console apps on .NET 8, 9 and 10, and Native AOT builds for macOS and for Lambda's `provided.al2023`.
- Lambda in `public.ecr.aws/lambda/dotnet:8` as a plain handler and with `AddAWSLambdaHosting`, and as Native AOT on `provided.al2023`, with `AWS_LAMBDA_LOG_FORMAT` set to `Text` and to `JSON`. Every line stayed pure JSON, including 1,000 concurrent logger and `Console.WriteLine` writes (`samples/LambdaFunction`).
- 20,000 events written through a pipe while another thread wrote to `Console.Out`. No line was broken.
- An ASP.NET Core app in `mcr.microsoft.com/dotnet/aspnet:10.0`, through `ILogger` and through Serilog.AspNetCore. All startup, request and shutdown logs were valid JSON, with no plain-text duplicates (`samples/WebApi`).
- The same app with `Datadog.Trace.Bundle` 3.60 attached and `DD_LOGS_INJECTION=true`. The tracer's 128-bit trace IDs came through as `dd.trace_id` (`tests/container/Dockerfile.tracer`).
- The Docker `fluentd` log driver into `aws-for-fluent-bit` 3.5.12 and Datadog's fake intake, set up as FireLens sends logs. With the ECS cap on, 20 KB and 100 KB events each arrived as one valid JSON record.
- About 450,000 events a second through a pipe on an M-series Mac, about 2.5 KB allocated per event.

Datadog's processing itself wasn't tested here. The mapping relies on Datadog's documented default JSON preprocessing. If someone has changed your org's preprocessing settings, check them first.

## License

MIT
