using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Todo.Contracts;
using Todo.Orders.Data;
using Todo.Orders.Domain;
using Todo.Orders.Messaging;

namespace Todo.Order.Worker.Services;

public sealed class OrderTimeoutWorker(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<OrderDbContext>();
            await ExpireAsync(db, stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public static async Task ExpireAsync(OrderDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var expired = await db.Orders.FromSqlInterpolated($"""
            SELECT * FROM orders
            WHERE "Status" = {(int)OrderStatus.Pending} AND "ExpiresAtUtc" <= now()
            ORDER BY "ExpiresAtUtc" LIMIT 100 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        foreach (var order in expired)
        {
            Cancel(db, order, DateTimeOffset.UtcNow);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    internal static void Cancel(OrderDbContext db, Orders.Domain.Order order, DateTimeOffset now)
    {
        order.Status = OrderStatus.Cancelled;
        order.FailureReason = "Order timed out.";
        order.UpdatedAtUtc = now;
        var cancelled = new OrderCancelledEvent(Guid.NewGuid(), order.Id);
        db.OrderOutboxMessages.Add(new OrderOutboxMessage
        {
            MessageId = cancelled.MessageId,
            CorrelationId = order.Id,
            EventType = MessagingEventTypes.OrderCancelled,
            Payload = JsonSerializer.Serialize(cancelled),
            OccurredOnUtc = now
        });
    }
}
