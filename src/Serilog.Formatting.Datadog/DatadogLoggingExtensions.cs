using System;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Configuration;
using Serilog.Events;
using Serilog.Extensions.Logging;
using Serilog.Formatting.Datadog;

namespace Serilog
{
    public static class DatadogLoggerSinkConfigurationExtensions
    {
        public static LoggerConfiguration DatadogConsole(
            this LoggerSinkConfiguration sinkConfiguration,
            Action<DatadogLogOptions>? configure = null,
            LogEventLevel restrictedToMinimumLevel = LogEventLevel.Verbose)
        {
            if (sinkConfiguration is null) throw new ArgumentNullException(nameof(sinkConfiguration));
            var options = DatadogLogOptions.From(configure);
            return sinkConfiguration.Sink(new DatadogStdoutSink(new DatadogJsonFormatter(options), options.Output), restrictedToMinimumLevel);
        }
    }
}

namespace Microsoft.Extensions.Logging
{
    public static class DatadogLoggingBuilderExtensions
    {
        private const string ConsoleProvider = "Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider";

        public static ILoggingBuilder AddDatadogJsonConsole(this ILoggingBuilder builder, Action<DatadogLogOptions>? configure = null)
        {
            if (builder is null) throw new ArgumentNullException(nameof(builder));

            var stale = builder.Services
                .Where(d => d.ServiceType == typeof(ILoggerProvider)
                    && (d.ImplementationType?.FullName == ConsoleProvider || d.ImplementationFactory?.Target is DatadogProviderFactory))
                .ToList();
            foreach (var descriptor in stale)
            {
                builder.Services.Remove(descriptor);
            }

            var factory = new DatadogProviderFactory(DatadogLogOptions.From(configure));
            builder.Services.AddSingleton<ILoggerProvider>(factory.Create);
            return builder;
        }

        private sealed class DatadogProviderFactory
        {
            private readonly DatadogLogOptions _options;

            public DatadogProviderFactory(DatadogLogOptions options) => _options = options;

            public ILoggerProvider Create(IServiceProvider services) =>
                new DatadogLoggerProvider(new SerilogLoggerProvider(DatadogLogging.CreateSerilogLogger(_options, LogEventLevel.Verbose), dispose: true));
        }

        private sealed class DatadogLoggerProvider : ILoggerProvider
        {
            private readonly SerilogLoggerProvider _inner;

            public DatadogLoggerProvider(SerilogLoggerProvider inner) => _inner = inner;

            public ILogger CreateLogger(string categoryName) => _inner.CreateLogger(categoryName);

            public void Dispose() => _inner.Dispose();
        }
    }
}

namespace Serilog.Formatting.Datadog
{
    public static class DatadogLogging
    {
        public static Serilog.Core.Logger CreateLogger(Action<DatadogLogOptions>? configure = null, LogEventLevel minimumLevel = LogEventLevel.Information) =>
            CreateSerilogLogger(DatadogLogOptions.From(configure), minimumLevel);

        public static ILoggerFactory CreateLoggerFactory(Action<DatadogLogOptions>? configure = null, LogLevel minimumLevel = LogLevel.Information) =>
            LoggerFactory.Create(logging => logging.SetMinimumLevel(minimumLevel).AddDatadogJsonConsole(configure));

        internal static Serilog.Core.Logger CreateSerilogLogger(DatadogLogOptions options, LogEventLevel minimumLevel)
        {
            var configuration = new LoggerConfiguration()
                .MinimumLevel.Is(minimumLevel)
                .Enrich.FromLogContext()
                .WriteTo.Sink(new DatadogStdoutSink(new DatadogJsonFormatter(options), options.Output));
            options.ConfigureLogger?.Invoke(configuration);
            return configuration.CreateLogger();
        }
    }
}
