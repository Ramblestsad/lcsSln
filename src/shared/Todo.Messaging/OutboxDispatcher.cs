using System.Text;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;

namespace Todo.Messaging;

public sealed class OutboxDispatcher(RabbitMqTopology broker, NpgsqlDataSource database,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    private const int BatchSize = 20;
    private sealed record Message(long Id, Guid MessageId, Guid CorrelationId, string Type, string Payload);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var connection = await broker.ConnectAsync(stoppingToken);
        await using var channel = await broker.OpenAsync(connection, stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            var batch = await ClaimAsync(stoppingToken);
            foreach (var message in batch)
            {
                using var activity = broker.Activities.StartActivity("outbox.dispatch", System.Diagnostics.ActivityKind.Producer);
                activity?.SetTag("messaging.system", "rabbitmq");
                activity?.SetTag("messaging.destination.name", broker.Exchange);
                activity?.SetTag("messaging.message.id", message.MessageId);
                try
                {
                    var properties = new BasicProperties
                    {
                        MessageId = message.MessageId.ToString(),
                        CorrelationId = message.CorrelationId.ToString(),
                        Persistent = true,
                        Type = message.Type
                    };
                    await RabbitMqTopology.PublishAsync(channel, broker.Exchange, message.Type, properties,
                        Encoding.UTF8.GetBytes(message.Payload), stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error, ex.Message);
                    await using var failed = database.CreateCommand($"""
                        UPDATE {broker.OutboxTable}
                        SET "RetryCount" = "RetryCount" + 1, "LastError" = left($2, 1000),
                            "LockedUntilUtc" = now() + (1 + "RetryCount") * interval '2 seconds'
                        WHERE "Id" = $1 AND "PublishedOnUtc" IS NULL
                        """);
                    failed.Parameters.AddWithValue(message.Id);
                    failed.Parameters.AddWithValue(ex.Message);
                    await failed.ExecuteNonQueryAsync(stoppingToken);
                    logger.LogError(ex, "Outbox publish failed {MessageId}", message.MessageId);
                    if (!channel.IsOpen)
                    {
                        throw;
                    }
                    continue;
                }

                await using var published = database.CreateCommand($"""
                    UPDATE {broker.OutboxTable}
                    SET "PublishedOnUtc" = now(), "LockedUntilUtc" = NULL, "LastError" = NULL
                    WHERE "Id" = $1
                    """);
                published.Parameters.AddWithValue(message.Id);
                await published.ExecuteNonQueryAsync(stoppingToken);
            }
            if (batch.Count < BatchSize)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
    }

    private async Task<List<Message>> ClaimAsync(CancellationToken ct)
    {
        // Table names come only from the worker role. One statement claims a batch atomically.
        await using var claim = database.CreateCommand($"""
            WITH picked AS (
                SELECT "Id" FROM {broker.OutboxTable}
                WHERE "PublishedOnUtc" IS NULL AND "RetryCount" <= $1
                  AND ("LockedUntilUtc" IS NULL OR "LockedUntilUtc" <= now())
                ORDER BY "Id" LIMIT $2 FOR UPDATE SKIP LOCKED
            )
            UPDATE {broker.OutboxTable} AS m
            SET "LockedUntilUtc" = now() + interval '5 minutes'
            FROM picked WHERE m."Id" = picked."Id"
            RETURNING m."Id", m."MessageId", m."CorrelationId", m."EventType", m."Payload"
            """);
        claim.Parameters.AddWithValue(broker.RetryCount);
        claim.Parameters.AddWithValue(BatchSize);
        var messages = new List<Message>();
        await using var reader = await claim.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            messages.Add(new Message(reader.GetInt64(0), reader.GetGuid(1), reader.GetGuid(2),
                reader.GetString(3), reader.GetString(4)));
        }
        return messages;
    }
}
