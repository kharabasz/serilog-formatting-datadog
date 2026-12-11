using Amazon.Lambda.Core;
using Microsoft.Extensions.Logging;
using Serilog.Formatting.Datadog;

[assembly: LambdaSerializer(typeof(Amazon.Lambda.Serialization.SystemTextJson.DefaultLambdaJsonSerializer))]

namespace LambdaFunction;

public record Request(string Name);

public class Function
{
    private static readonly ILoggerFactory Logs = DatadogLogging.CreateLoggerFactory();
    private readonly ILogger<Function> _log = Logs.CreateLogger<Function>();

    public string Handler(Request request, ILambdaContext context)
    {
        _log.LogInformation("Handling {Name} in {RequestId}", request.Name, context.AwsRequestId);
        _log.LogWarning("Careful with {Name}", request.Name);
        try
        {
            throw new InvalidOperationException("boom");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed for {Name}", request.Name);
        }
        Console.WriteLine("{\"via\":\"Console.Out\"}");
        return "ok";
    }
}
