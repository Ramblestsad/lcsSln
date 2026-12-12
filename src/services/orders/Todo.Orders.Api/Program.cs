using Todo.Auth;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Todo.Observability;
using Todo.Orders;
using Todo.Orders.Api;
using Todo.Orders.Data;

var builder = WebApplication.CreateBuilder(args);
builder.AddTodoOpenTelemetry(
    "Todo.Orders.Api",
    tracing => tracing.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation(),
    metrics => metrics.AddRuntimeInstrumentation().AddProcessInstrumentation());

var connectionString = builder.Configuration.GetConnectionString("postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:postgres is required.");
builder.Services.AddDbContext<OrderDbContext>(options => options.UseNpgsql(
    connectionString,
    postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory_orders")));
builder.Services.AddScoped<OrderService>();
builder.Services.AddOpenApi();

builder.Services.AddTodoJwt(builder.Configuration);

var app = builder.Build();

// ponytail: startup migration is for the local learning cluster; use a migration Job before multi-replica deployment.
if (!app.Environment.IsEnvironment("Testing"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<OrderDbContext>().Database.MigrateAsync();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapOrderEndpoints();
app.MapGet("/healthz", () => Results.Ok()).AllowAnonymous();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

await app.RunAsync();

public partial class Program;
