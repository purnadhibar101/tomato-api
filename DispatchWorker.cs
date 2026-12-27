using Dapper;
using Microsoft.Data.SqlClient;

namespace TomatoApi;

public static class GeoMath
{
    public static double HaversineKm(double lat1, double lng1, double lat2, double lng2)
    {
        const double r = 6371.0;
        var dLat = ToRad(lat2 - lat1);
        var dLng = ToRad(lng2 - lng1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
            + Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2))
            * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return r * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private static double ToRad(double deg) => deg * (Math.PI / 180.0);
}

public sealed class DispatchWorker(
    DispatchQueue queue,
    IConfiguration config,
    ILogger<DispatchWorker> logger) : BackgroundService
{
    private const double SearchRadiusKm = 10.0;
    private const int OfferTimeoutSeconds = 30;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(
            ProcessQueueAsync(stoppingToken),
            ExpireOffersLoopAsync(stoppingToken));

    private async Task ProcessQueueAsync(CancellationToken ct)
    {
        await foreach (var orderId in queue.ReadAllAsync(ct))
        {
            try
            {
                await TryOfferOrderAsync(orderId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Dispatch failed for order {OrderId}", orderId);
            }
        }
    }

    private async Task ExpireOffersLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
                var expiredOrderIds = (await conn.QueryAsync<Guid>(
                    """
                    UPDATE DispatchOffers
                    SET Status = 'EXPIRED'
                    OUTPUT INSERTED.OrderId
                    WHERE Status = 'PENDING' AND ExpiresAt <= SYSUTCDATETIME();
                    """)).Distinct().ToList();

                foreach (var orderId in expiredOrderIds)
                    await queue.EnqueueAsync(orderId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Error expiring pending dispatch offers");
            }
        }
    }

    private async Task TryOfferOrderAsync(Guid orderId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        var order = await conn.QuerySingleOrDefaultAsync<OrderRow>(
            "SELECT * FROM Orders WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id;",
            new { Id = orderId }, tx);

        if (order is null || order.Status != "READY" || order.AssignedRiderId is not null)
        {
            await tx.CommitAsync(ct);
            return;
        }

        var hasActiveOffer = await conn.ExecuteScalarAsync<int>(
            """
            SELECT COUNT(1)
            FROM DispatchOffers WITH (UPDLOCK, HOLDLOCK)
            WHERE OrderId = @OrderId
              AND Status = 'PENDING'
              AND ExpiresAt > SYSUTCDATETIME();
            """,
            new { OrderId = orderId }, tx);

        if (hasActiveOffer > 0)
        {
            await tx.CommitAsync(ct);
            return;
        }

        var candidates = await conn.QueryAsync<(Guid Id, double Lat, double Lng)>(
            """
            SELECT r.Id, r.Lat, r.Lng
            FROM Riders r WITH (UPDLOCK, READPAST)
            WHERE r.ActiveOrders < r.Capacity
              AND r.Lat IS NOT NULL
              AND r.Lng IS NOT NULL
              AND r.LastPingAt >= DATEADD(SECOND, -60, SYSUTCDATETIME())
              AND NOT EXISTS (
                  SELECT 1
                  FROM DispatchOffers d
                  WHERE d.OrderId = @OrderId
                    AND d.RiderId = r.Id
                    AND d.Status IN ('PENDING', 'EXPIRED', 'CANCELLED')
              );
            """,
            new { OrderId = orderId }, tx);

        var nearest = candidates
            .Select(c => new
            {
                c.Id,
                DistanceKm = GeoMath.HaversineKm(order.PickupLat, order.PickupLng, c.Lat, c.Lng)
            })
            .Where(c => c.DistanceKm <= SearchRadiusKm)
            .OrderBy(c => c.DistanceKm)
            .FirstOrDefault();

        if (nearest is not null)
        {
            await conn.ExecuteAsync(
                """
                INSERT INTO DispatchOffers (Id, OrderId, RiderId, Status, ExpiresAt)
                VALUES (
                    @OfferId,
                    @OrderId,
                    @RiderId,
                    'PENDING',
                    DATEADD(SECOND, @TimeoutSeconds, SYSUTCDATETIME())
                );
                """,
                new
                {
                    OfferId = Guid.NewGuid(),
                    OrderId = orderId,
                    RiderId = nearest.Id,
                    TimeoutSeconds = OfferTimeoutSeconds
                }, tx);
        }

        await tx.CommitAsync(ct);
    }
}
