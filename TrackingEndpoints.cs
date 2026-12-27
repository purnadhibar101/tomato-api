using System.Security.Claims;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace TomatoApi;

public static class EtaCalculator
{
    private const double AverageCitySpeedKmh = 25.0;

    public static int? ComputeEtaSeconds(
        OrderRow order,
        double? riderLat,
        double? riderLng)
    {
        if (order.Status is "DELIVERED" or "CANCELLED")
            return 0;

        if (riderLat is null || riderLng is null)
            return null;

        double distanceKm;
        if (order.Status == "PICKED_UP")
        {
            distanceKm = GeoMath.HaversineKm(
                riderLat.Value, riderLng.Value,
                order.DropoffLat, order.DropoffLng);
        }
        else
        {
            var toPickup = GeoMath.HaversineKm(
                riderLat.Value, riderLng.Value,
                order.PickupLat, order.PickupLng);
            var toDropoff = GeoMath.HaversineKm(
                order.PickupLat, order.PickupLng,
                order.DropoffLat, order.DropoffLng);
            distanceKm = toPickup + toDropoff;
        }

        var seconds = (int)Math.Ceiling((distanceKm / AverageCitySpeedKmh) * 3600.0);
        return Math.Max(60, seconds);
    }
}

public static class TrackingEndpoints
{
    public static void MapTrackingEndpoints(this WebApplication app)
    {
        app.MapGet("/api/orders/{id:guid}/track", async (
            Guid id,
            HttpContext httpContext,
            ClaimsPrincipal user,
            IConfiguration config,
            CancellationToken ct) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);
            var connStr = config.GetConnectionString("Default")!;

            await using (var authConn = new SqlConnection(connStr))
            {
                var initial = await authConn.QuerySingleOrDefaultAsync<OrderRow>(
                    "SELECT * FROM Orders WHERE Id = @Id;",
                    new { Id = id });

                if (initial is null)
                    throw new ApiException(404, "ORDER_NOT_FOUND", "Order not found.");

                var allowed = role == "admin"
                    || (role == "customer" && initial.CustomerId == userId)
                    || (role == "restaurant" && initial.RestaurantId == userId)
                    || (role == "rider" && initial.AssignedRiderId == userId);

                if (!allowed)
                    throw new ApiException(403, "FORBIDDEN", "You do not have access to track this order.");
            }

            httpContext.Response.Headers.ContentType = "text/event-stream";
            httpContext.Response.Headers.CacheControl = "no-cache";
            httpContext.Response.Headers.Connection = "keep-alive";

            string? lastPayload = null;
            var ticksSinceSend = 0;

            while (!ct.IsCancellationRequested)
            {
                await using var conn = new SqlConnection(connStr);
                var order = await conn.QuerySingleOrDefaultAsync<OrderRow>(
                    "SELECT * FROM Orders WHERE Id = @Id;",
                    new { Id = id });

                if (order is null)
                    break;

                (double? Lat, double? Lng, DateTime? LastPingAt)? rider = null;
                if (order.AssignedRiderId is Guid riderId)
                {
                    rider = await conn.QuerySingleOrDefaultAsync<(double? Lat, double? Lng, DateTime? LastPingAt)?>(
                        "SELECT Lat, Lng, LastPingAt FROM Riders WHERE Id = @RiderId;",
                        new { RiderId = riderId });
                }

                var isOnline = rider?.LastPingAt is DateTime ping
                    && (DateTime.UtcNow - ping).TotalSeconds <= 60;

                var etaSeconds = EtaCalculator.ComputeEtaSeconds(order, rider?.Lat, rider?.Lng);

                var payloadObj = new
                {
                    order_id = order.Id,
                    status = order.Status,
                    assigned_rider_id = order.AssignedRiderId,
                    rider_online = isOnline,
                    rider_location = rider?.Lat is not null && rider?.Lng is not null
                        ? new { lat = rider.Value.Lat, lng = rider.Value.Lng }
                        : null,
                    eta_seconds = etaSeconds
                };

                var json = JsonSerializer.Serialize(payloadObj);
                if (json != lastPayload)
                {
                    await httpContext.Response.WriteAsync($"event: tracking\ndata: {json}\n\n", ct);
                    await httpContext.Response.Body.FlushAsync(ct);
                    lastPayload = json;
                    ticksSinceSend = 0;
                }
                else
                {
                    ticksSinceSend++;
                    if (ticksSinceSend >= 5)
                    {
                        await httpContext.Response.WriteAsync(": ping\n\n", ct);
                        await httpContext.Response.Body.FlushAsync(ct);
                        ticksSinceSend = 0;
                    }
                }

                if (order.Status is "DELIVERED" or "CANCELLED")
                    break;

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }).RequireAuthorization();
    }
}
