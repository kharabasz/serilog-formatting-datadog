# Serilog.Formatting.Datadog

Write .NET logs to stdout as one JSON object per line, in the shape Datadog already understands. No log pipeline, remapper or `source:csharp` tag is needed. The message, status, exception and trace link all land where Datadog looks for them.

It works with anything that ships stdout to Datadog: the Datadog Agent on Kubernetes, a VM or Docker, Fluent Bit or Fluentd, ECS FireLens and the Datadog Lambda extension. There's nothing to configure per host.

## Why

Datadog maps a JSON log's message and status from a short list of lowercase keys (`message`, `msg`, `log` and `status`, `severity`, `level`). The common .NET formats miss it:

| Format | What Datadog shows |
|---|---|
| `AddJsonConsole()` (`LogLevel`, `Message`) | empty message, every log `info` |
| Serilog `CompactJsonFormatter` (`@mt`, `@l`) | empty message, every log `info` |
| Serilog `JsonFormatter` (`RenderedMessage`, `Level`) | empty message, every log `info` |

Datadog's built-in C# pipeline fixes these, but only for logs tagged `source:csharp`, and most collectors tag something else. Without a `source` on the container, the Agent falls back to its service tag or its short image name, FireLens usually sends `source:ecs` or nothing, and the Lambda extension sends `source:lambda`. This package writes keys that Datadog's default JSON preprocessing reads directly, so the source tag doesn't matter.

## Install

```bash
dotnet add package Serilog.Formatting.Datadog
```

It targets .NET 8 and .NET 10.

## Use

### ASP.NET Core and worker services

Swap one line. If you used `AddJsonConsole()`, replace it:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddDatadogJsonConsole();
```

It removes the default console provider so you don't get each line twice, and adds a Serilog provider in its place. Keep logging through `ILogger<T>`. Your `Logging:LogLevel` settings in `appsettings.json` keep working, because filtering stays in `Microsoft.Extensions.Logging`.

Scopes from `BeginScope`, including the ones ASP.NET Core and Kestrel open (`ConnectionId`, `RequestId`, `RequestPath`), show up as attributes. When a message argument and a scope property share a name, the message argument wins, so `LogInformation("Socket {ConnectionId} opened", id)` keeps your `id` inside a Kestrel connection scope. The `TraceId`, `SpanId` and `ParentId` that the host adds through `ActivityTrackingOptions` are not written. They hold W3C activity IDs, which don't match the Datadog tracer's trace. Trace links come from `dd.trace_id` instead (see [Trace correlation](#trace-correlation)).

### Without a host

Console apps, jobs and function handlers can build a factory directly:

```csharp
using var logs = DatadogLogging.CreateLoggerFactory();
var log = logs.CreateLogger("Importer");
log.LogInformation("Imported {Count} rows", 42);
```

In a handler that runs many times per process, such as a Lambda function, keep the factory in a static field so it's built once:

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

### Serilog.AspNetCore

If your app already uses Serilog.AspNetCore, keep it and write to `DatadogConsole()`:

```csharp
builder.Services.AddSerilog(lc => lc
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .WriteTo.DatadogConsole());

var app = builder.Build();
app.UseSerilogRequestLogging();
```

You don't need `AddDatadogJsonConsole()` here. `AddSerilog` replaces the logger factory, so `Logging:LogLevel` in `appsettings.json` stops applying. Set levels on the Serilog configuration, or read them from configuration with Serilog.Settings.Configuration. `UseSerilogRequestLogging` writes one line per request with `RequestPath`, `StatusCode` and `Elapsed`.

## Output

```json
{"timestamp":"2026-12-11T09:10:11.8354932Z","status":"error","message":"Order lookup failed for 42","logger":{"name":"Orders.Api"},"error":{"kind":"System.InvalidOperationException","message":"order 42 is locked","stack":"System.InvalidOperationException: order 42 is locked\n   at ..."},"dd":{"trace_id":"6b1bbe2b000000000f4410f351bb47ab","span_id":"14502602683163577773"},"OrderId":42}
```

| Key | Content | Datadog uses it as |
|---|---|---|
| `timestamp` | UTC, ISO 8601 | log date |
| `status` | `trace`, `debug`, `info`, `warn`, `error`, `critical` | status, the field to query and alert on (`status:error`) |
| `message` | rendered message, strings unquoted | message |
| `logger.name` | `SourceContext` (the `ILogger<T>` category) | standard attribute |
| `error.stack` | `Exception.ToString()` | standard attribute, Error Tracking |
| `error.kind`, `error.message` | exception type and message, on `Error` and `Critical` only | Error Tracking |
| `dd.trace_id`, `dd.span_id` | from the Datadog tracer's log injection | trace link |
| everything else | your properties and scopes, at the top level | facets |

The key is `status`, Datadog's own name for it, so the attribute you see on a log matches the one you search on. Serilog's `Fatal` becomes `critical`, `Warning` becomes `warn`, the value Datadog stores for warnings, and `Verbose` becomes `trace`, which Datadog shows as debug.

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
| `MaxLineBytes` | off, except on ECS and Lambda | caps each line in UTF-8 bytes; `0` turns the cap off |
| `Output` | raw stdout | any `TextWriter`, for tests |
| `ConfigureLogger` | none | extra enrichers, filters or sinks |

## Long lines

Container runtimes split long stdout lines. Docker's log drivers and containerd both cut lines at 16 KB. If the collector doesn't join the pieces back together, each piece reaches Datadog as its own log, and none of them is valid JSON. Through FireLens, a 20 KB event arrived as 3 records and a 100 KB event as 13. Log services cap events too. CloudWatch Logs, which Lambda writes to, takes at most 256 KB.

`MaxLineBytes` caps each line. A line over the cap still comes out as one JSON object. `timestamp`, `status`, `logger`, `dd` and `error.kind` stay intact. `message` and `error.stack` get cut and end in `...[truncated]`, `error.message` is cut to 512 bytes, and properties are kept in order while they fit. The line also gets `"truncated":true`, `original_bytes` and, if any properties were left out, `dropped_properties` with their count.

If you don't set it, the cap turns on only where the package can tell what the limit is:

| Detected by | Cap |
|---|---|
| `ECS_CONTAINER_METADATA_URI_V4` or `ECS_CONTAINER_METADATA_URI` | 16,000 bytes |
| `AWS_LAMBDA_FUNCTION_NAME` | 256,000 bytes |
| anything else | none |

If your logs go through a collector that doesn't rejoin split lines, set `MaxLineBytes = 16_000`.

## Hosts

### Datadog Agent on Kubernetes, VMs or Docker

The Agent tails stdout or a log file and sends each JSON line as it is. Turn on log collection for the container, and run the Datadog tracer with `DD_LOGS_INJECTION=true` to get trace links. The Agent tags service and env from its own config or container labels, which is why the formatter drops the tracer's `dd_service`, `dd_env` and `dd_version`.

### ECS with FireLens

FireLens runs Fluent Bit next to your container and forwards stdout. The 16,000-byte cap turns on by itself here, so long events still arrive as one record.

### AWS Lambda

The .NET Lambda runtime rewrites everything written through `Console.Out`. With the Text log format it prefixes each line with the timestamp, request ID and level. With the JSON log format it wraps the whole line as an escaped string inside its own `message`, which turns structured JSON back into a string. This package writes to the raw stdout stream instead, so every line reaches the Datadog extension as the JSON object you logged, in both formats.

Because it skips the runtime's writer, Lambda's own log-level filter (`AWS_LAMBDA_LOG_LEVEL`) doesn't apply to these lines. Set levels in `Logging:LogLevel` or with `minimumLevel` instead.

Exceptions that get past your code skip the logger. When one escapes the handler, the runtime logs it as plain text. When one crashes a background thread, the .NET runtime prints its own stack trace, and Datadog gets each line of it as a separate `info` record. Catch and log exceptions in the handler. For background threads, log the exception from `AppDomain.CurrentDomain.UnhandledException`, so one JSON record with `error.kind` and `error.stack` goes out before the process ends.

### Everywhere

Writes are synchronous and flushed per line, so nothing sits in a buffer when a process is frozen or killed. Each line goes out as a single write under the same lock `Console.Out` uses, so lines never interleave with `Console.WriteLine` output from other threads.

## What was checked

- 38 unit tests on .NET 8 and .NET 10. They cover the output shape, levels, exceptions (including ones whose `Message` or `ToString()` throws), reserved names, trace IDs, `ILogger` scopes (nested, and with names that collide with message arguments) and event IDs, `Logging:LogLevel` filtering, concurrent writes and line truncation.
- Console apps on .NET 8, 9 and 10, and Native AOT builds for macOS and Linux.
- 20,000 events written through a pipe while another thread wrote to `Console.Out`. No line was broken.
- An ASP.NET Core app in `mcr.microsoft.com/dotnet/aspnet:10.0`, through `ILogger` (`samples/WebApi`) and through Serilog.AspNetCore. All startup, request and shutdown logs were valid JSON, with no plain-text duplicates.
- The same app with `Datadog.Trace.Bundle` 3.49 and 3.60 attached and `DD_LOGS_INJECTION=true`. The tracer's 128-bit trace IDs came through as `dd.trace_id`, next to Kestrel's `ConnectionId` and `RequestId` scopes (`tests/container/Dockerfile.tracer`).
- Lambda in `public.ecr.aws/lambda/dotnet:8` as a plain handler and with `AddAWSLambdaHosting`, and as Native AOT on `provided.al2023`, with `AWS_LAMBDA_LOG_FORMAT` set to `Text` and to `JSON`. Every line stayed pure JSON, including 1,000 concurrent logger and `Console.WriteLine` writes (`samples/LambdaFunction`).
- The Docker `fluentd` log driver into `aws-for-fluent-bit` 3.5.12 and Datadog's fake intake, set up as FireLens sends logs. With the ECS cap on, 20 KB and 100 KB events each arrived as one valid JSON record.
- .NET 10 apps on AWS logging into a real Datadog org, through ECS FireLens and through the Lambda extension with the `dd-trace-dotnet` layer. The apps were an ASP.NET Core API on `ILogger`, one on Serilog.AspNetCore with request logging, a websocket service, a one-off ECS task and a Lambda behind an ALB. Each level arrived with the expected `status`, except that on Lambda a critical log with an exception shows as `error`, because the Lambda pipeline marks anything with `error.kind` as an error. Exceptions had `error.kind` and `error.stack`, warnings with an exception stayed `warn`, and every record linked to its trace. Kestrel's scopes arrived, and a message argument kept its value over a scope property of the same name.
- About 450,000 events a second through a pipe on an M-series Mac, about 2.5 KB allocated per event.

The Agent on Kubernetes wasn't run end to end. The mapping relies on Datadog's default JSON preprocessing. If someone has changed your org's preprocessing settings, check them first.

## License

MIT
