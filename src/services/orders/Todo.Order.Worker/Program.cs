using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using Todo.Observability;
using Todo.Orders.Data;
using Todo.Messaging;
using Npgsql;
using Todo.Order.Worker.Services;

var builder = Host.CreateApplicationBuilder(args);
builder.AddTodoOpenTelemetry(
    "Todo.Order.Worker",
    tracing => tracing.AddSource("Todo.Order.Worker"),
    metrics => metrics
        .AddRuntimeInstrumentation()
        .AddProcessInstrumentation());

OrderWorker.Configure(builder);

var host = builder.Build();
// ponytail: startup migration is for the local learning cluster; use a migration Job before multi-replica deployment.
await using (var scope = host.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<OrderDbContext>().Database.MigrateAsync();
}
await host.RunAsync();

public static class OrderWorker
{
    public static void Configure(IHostApplicationBuilder builder)
    {
        builder.AddTodoMessaging<InventoryResultHandler>(WorkerRole.Orders);
        builder.Services.AddDbContext<OrderDbContext>((services, options) =>
        {
            options.UseNpgsql(
                services.GetRequiredService<NpgsqlDataSource>(),
                postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory_orders"));
        });

        builder.Services.AddHostedService<OrderTimeoutWorker>();
    }
}
