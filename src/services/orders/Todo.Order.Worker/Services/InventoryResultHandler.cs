using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Todo.Contracts;
using Todo.Messaging;
using Todo.Orders.Data;
using Todo.Orders.Domain;

namespace Todo.Order.Worker.Services;

public sealed class InventoryResultHandler(OrderDbContext db) : IMessageHandler
{
    private const string Consumer = "order-result-consumer";

    public async Task HandleAsync(string routingKey, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var result = JsonSerializer.Deserialize<InventoryResultEvent>(body.Span);
        if (result is null || result.OrderId == Guid.Empty || result.MessageId == Guid.Empty
            || routingKey != result.EventType || result.FailureReason?.Length > 512
            || routingKey is not (MessagingEventTypes.InventoryReserved or MessagingEventTypes.InventoryFailed))
        {
            throw new InvalidDataException("Invalid inventory result.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO order_inbox_messages ("MessageId", "Consumer", "ProcessedAtUtc")
            VALUES ({result.MessageId}, {Consumer}, now()) ON CONFLICT DO NOTHING
            """, ct);
        if (inserted == 0)
        {
            return;
        }

        // The timeout worker takes the same row lock before transitioning Pending.
        var order = await db.Orders.FromSqlInterpolated($"""
            SELECT * FROM orders WHERE "Id" = {result.OrderId} FOR UPDATE
            """).SingleOrDefaultAsync(ct) ?? throw new InvalidDataException("Order not found.");
        if (order.Status == OrderStatus.Pending)
        {
            var now = DateTimeOffset.UtcNow;
            if (order.ExpiresAtUtc <= now)
            {
                OrderTimeoutWorker.Cancel(db, order, now);
            }
            else
            {
                var reserved = routingKey == MessagingEventTypes.InventoryReserved;
                order.Status = reserved ? OrderStatus.Reserved : OrderStatus.Cancelled;
                order.FailureReason = reserved ? null : result.FailureReason;
                order.UpdatedAtUtc = now;
            }
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}
