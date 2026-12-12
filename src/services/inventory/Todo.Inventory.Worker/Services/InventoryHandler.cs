using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Todo.Contracts;
using Todo.Inventory.Worker.Data;
using Todo.Messaging;

namespace Todo.Inventory.Worker.Services;

public sealed class InventoryHandler(InventoryDbContext db) : IMessageHandler
{
    private const string Consumer = "inventory-order-created-consumer";

    public async Task HandleAsync(string routingKey, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        var created = routingKey == MessagingEventTypes.OrderCreated
            ? JsonSerializer.Deserialize<OrderCreatedEvent>(body.Span) : null;
        var cancelled = routingKey == MessagingEventTypes.OrderCancelled
            ? JsonSerializer.Deserialize<OrderCancelledEvent>(body.Span) : null;
        var id = created?.OrderId ?? cancelled?.OrderId ?? Guid.Empty;
        var messageId = created?.MessageId ?? cancelled?.MessageId ?? Guid.Empty;
        if (id == Guid.Empty || messageId == Guid.Empty || (created is not null &&
            (created.Quantity <= 0 || string.IsNullOrWhiteSpace(created.Sku) || created.Sku.Length > 128)))
        {
            throw new InvalidDataException("Invalid inventory request.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inventory_inbox_messages ("MessageId", "Consumer", "ProcessedAtUtc")
            VALUES ({messageId}, {Consumer}, now()) ON CONFLICT DO NOTHING
            """, ct);
        if (inserted == 0)
        {
            return;
        }

        // A cancellation arriving first leaves a zero-quantity row that blocks a late reservation.
        var first = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO inventory_reservations ("OrderId", "Quantity")
            VALUES ({id}, 0) ON CONFLICT DO NOTHING
            """, ct);
        if (created is not null && first == 1)
        {
            await ReserveAsync(created, ct);
        }
        else if (cancelled is not null && first == 0)
        {
            var reservation = await db.Reservations.FromSqlInterpolated($"""
                SELECT * FROM inventory_reservations WHERE "OrderId" = {id} FOR UPDATE
                """).SingleAsync(ct);
            if (reservation.Quantity > 0)
            {
                var updated = await db.InventoryStocks.Where(stock => stock.Sku == reservation.Sku)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.AvailableQuantity, x => x.AvailableQuantity + reservation.Quantity)
                        .SetProperty(x => x.UpdatedAtUtc, DateTimeOffset.UtcNow), ct);
                if (updated != 1)
                {
                    throw new InvalidDataException("Cannot release reservation for missing stock.");
                }
                reservation.Quantity = 0;
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task ReserveAsync(OrderCreatedEvent order, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var reserved = !order.SimulateInventoryFailure &&
            await db.InventoryStocks
                .Where(x => x.Sku == order.Sku && x.AvailableQuantity >= order.Quantity)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.AvailableQuantity, x => x.AvailableQuantity - order.Quantity)
                    .SetProperty(x => x.UpdatedAtUtc, now), ct) == 1;
        if (reserved)
        {
            await db.Reservations.Where(x => x.OrderId == order.OrderId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Sku, order.Sku)
                    .SetProperty(x => x.Quantity, order.Quantity), ct);
        }

        var result = new InventoryResultEvent
        {
            MessageId = Guid.NewGuid(),
            OrderId = order.OrderId,
            OccurredOnUtc = now,
            EventType = reserved ? MessagingEventTypes.InventoryReserved : MessagingEventTypes.InventoryFailed,
            FailureReason = reserved ? null : order.SimulateInventoryFailure
                ? "Simulated inventory failure." : $"Insufficient stock for SKU {order.Sku}."
        };
        db.InventoryOutboxMessages.Add(new InventoryOutboxMessage
        {
            MessageId = result.MessageId,
            CorrelationId = order.OrderId,
            EventType = result.EventType,
            Payload = JsonSerializer.Serialize(result),
            OccurredOnUtc = now
        });
    }
}
