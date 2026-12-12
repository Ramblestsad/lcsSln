using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Todo.Contracts;
using Todo.Orders.Contracts;
using Todo.Orders.Data;
using Todo.Orders.Domain;
using Todo.Orders.Messaging;

namespace Todo.Orders;

public sealed class OrderService(OrderDbContext dbContext)
{
    public async Task<CreateOrderResponse?> CreateAsync(
        string ownerId,
        CreateOrderRequest request,
        CancellationToken cancellationToken)
    {
        // Use millisecond precision so the first receipt matches a PostgreSQL replay.
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var id = Guid.NewGuid();
        var sku = request.Sku.Trim();
        await using var tx = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        var inserted = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO orders ("Id", "OwnerId", "ClientRequestId", "Sku", "Quantity", "SimulateInventoryFailure",
                                "Status", "CreatedAtUtc", "UpdatedAtUtc", "ExpiresAtUtc")
            VALUES ({id}, {ownerId}, {request.ClientRequestId}, {sku}, {request.Quantity},
                    {request.SimulateInventoryFailure}, {(int)OrderStatus.Pending}, {now}, {now}, {now.AddMinutes(15)})
            ON CONFLICT ("OwnerId", "ClientRequestId") DO NOTHING
            """, cancellationToken);
        if (inserted == 0)
        {
            var existing = await dbContext.Orders.AsNoTracking().SingleAsync(
                x => x.OwnerId == ownerId && x.ClientRequestId == request.ClientRequestId, cancellationToken);
            if (existing.Sku != sku || existing.Quantity != request.Quantity ||
                existing.SimulateInventoryFailure != request.SimulateInventoryFailure)
            {
                return null;
            }
            return new CreateOrderResponse(existing.Id, nameof(OrderStatus.Pending), existing.CreatedAtUtc);
        }

        var createdEvent = new OrderCreatedEvent
        {
            MessageId = Guid.NewGuid(),
            OrderId = id,
            Sku = sku,
            Quantity = request.Quantity,
            SimulateInventoryFailure = request.SimulateInventoryFailure,
            OccurredOnUtc = now
        };

        dbContext.OrderOutboxMessages.Add(new OrderOutboxMessage
        {
            MessageId = createdEvent.MessageId,
            CorrelationId = id,
            EventType = MessagingEventTypes.OrderCreated,
            Payload = JsonSerializer.Serialize(createdEvent),
            OccurredOnUtc = now
        });

        await dbContext.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new CreateOrderResponse(id, nameof(OrderStatus.Pending), now);
    }

    public async Task<OrderDetailsResponse?> GetAsync(string ownerId, Guid orderId, CancellationToken cancellationToken)
    {
        var order = await dbContext.Orders
            .AsNoTracking()
            .Where(candidate => candidate.OwnerId == ownerId && candidate.Id == orderId)
            .SingleOrDefaultAsync(cancellationToken);
        return order is null
            ? null
            : new OrderDetailsResponse(
                order.Id,
                order.Sku,
                order.Quantity,
                order.Status.ToString(),
                order.FailureReason,
                order.CreatedAtUtc,
                order.UpdatedAtUtc);
    }
}
