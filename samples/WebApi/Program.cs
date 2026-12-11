var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddDatadogJsonConsole();

var app = builder.Build();

app.MapGet("/orders/{id:int}", (int id, ILogger<Program> log) =>
{
    using var scope = log.BeginScope(new Dictionary<string, object> { ["OrderId"] = id });
    log.LogInformation("Fetching order {OrderId}", id);
    if (id == 0)
    {
        log.LogError(new InvalidOperationException("order 0 is reserved"), "Order lookup failed");
        return Results.Problem();
    }
    return Results.Ok(new { id });
});

app.Run();
