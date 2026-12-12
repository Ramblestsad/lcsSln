using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using Todo.Messaging;
using Npgsql;
using Todo.Inventory.Worker.Data;
using Todo.Inventory.Worker.Services;
using Todo.Observability;

var builder = Host.CreateApplicationBuilder(args);
builder.AddTodoOpenTelemetry(
    "Todo.Inventory.Worker",
    tracing => tracing.AddSource("Todo.Inventory.Worker"),
    metrics => metrics
        .AddRuntimeInstrumentation()
        .AddProcessInstrumentation());

InventoryWorker.Configure(builder);

var host = builder.Build();
// ponytail: startup migration is for the local learning cluster; use a migration Job before multi-replica deployment.
await using (var scope = host.Services.CreateAsyncScope())
{
    await scope.ServiceProvider.GetRequiredService<InventoryDbContext>().Database.MigrateAsync();
}
await host.RunAsync();

public static class InventoryWorker
{
    public static void Configure(IHostApplicationBuilder builder)
    {
        builder.AddTodoMessaging<InventoryHandler>(WorkerRole.Inventory);
        builder.Services.AddDbContext<InventoryDbContext>((services, options) =>
        {
            options.UseNpgsql(
                services.GetRequiredService<NpgsqlDataSource>(),
                postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory_inventory"));
        });
    }
}
