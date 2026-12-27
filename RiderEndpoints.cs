using System.Security.Claims;
using Dapper;
using Microsoft.Data.SqlClient;

namespace TomatoApi;

public sealed record RiderLocationRequest(double Lat, double Lng);

public static class RiderEndpoints
{
    public static void MapRiderEndpoints(this WebApplication app)
    {
        app.MapPost("/api/riders/{id:guid}/location", async (
            Guid id,
            RiderLocationRequest req,
            ClaimsPrincipal user,
            IConfiguration config) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);
            if (role != "admin" && (role != "rider" || userId != id))
                throw new ApiException(403, "FORBIDDEN", "You can only update your own rider location.");

            if (req.Lat is < -90 or > 90 || req.Lng is < -180 or > 180)
                throw new ApiException(400, "VALIDATION_ERROR", "Lat must be in [-90, 90] and Lng in [-180, 180].");

            await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
            var rows = await conn.ExecuteAsync(
                """
                UPDATE Riders
                SET Lat = @Lat,
                    Lng = @Lng,
                    LastPingAt = SYSUTCDATETIME()
                WHERE Id = @Id;
                """,
                new { Id = id, req.Lat, req.Lng });

            if (rows == 0)
                throw new ApiException(404, "RIDER_NOT_FOUND", "Rider not found.");

            return Results.Ok(new { rider_id = id, lat = req.Lat, lng = req.Lng, online = true });
        }).RequireAuthorization();

        app.MapGet("/api/riders/{id:guid}/offers", async (
            Guid id,
            ClaimsPrincipal user,
            IConfiguration config) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);
            if (role != "admin" && (role != "rider" || userId != id))
                throw new ApiException(403, "FORBIDDEN", "You can only view your own offers.");

            await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
            var offers = await conn.QueryAsync(
                """
                SELECT Id AS offer_id, OrderId AS order_id
                FROM DispatchOffers
                WHERE RiderId = @RiderId
                  AND Status = 'PENDING'
                  AND ExpiresAt > SYSUTCDATETIME()
                ORDER BY CreatedAt ASC;
                """,
                new { RiderId = id });

            return Results.Ok(new { offers });
        }).RequireAuthorization();

        app.MapPost("/api/riders/{id:guid}/offers/{offerId:guid}/accept", async (
            Guid id,
            Guid offerId,
            ClaimsPrincipal user,
            IConfiguration config) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);
            if (role != "admin" && (role != "rider" || userId != id))
                throw new ApiException(403, "FORBIDDEN", "You can only accept your own offers.");

            await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
            await conn.OpenAsync();

            var orderId = await conn.QuerySingleOrDefaultAsync<Guid?>(
                "SELECT OrderId FROM DispatchOffers WHERE Id = @OfferId AND RiderId = @RiderId;",
                new { OfferId = offerId, RiderId = id });

            if (orderId is null)
                throw new ApiException(404, "OFFER_NOT_FOUND", "Offer not found for this rider.");

            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

            var now = await conn.ExecuteScalarAsync<DateTime>(
                "SELECT SYSUTCDATETIME();", transaction: tx);

            // Fixed lock order: Riders -> Orders -> DispatchOffers (prevents deadlocks)
            var rider = await conn.QuerySingleOrDefaultAsync<(int Capacity, int ActiveOrders)?>(
                """
                SELECT Capacity, ActiveOrders
                FROM Riders WITH (UPDLOCK, HOLDLOCK)
                WHERE Id = @RiderId;
                """,
                new { RiderId = id }, tx);

            if (rider is null)
                throw new ApiException(404, "RIDER_NOT_FOUND", "Rider not found.");

            var order = await conn.QuerySingleOrDefaultAsync<(string Status, Guid? AssignedRiderId)?>(
                """
                SELECT Status, AssignedRiderId
                FROM Orders WITH (UPDLOCK, HOLDLOCK)
                WHERE Id = @OrderId;
                """,
                new { OrderId = orderId.Value }, tx);

            if (order is null)
                throw new ApiException(404, "ORDER_NOT_FOUND", "Order not found.");

            var offer = await conn.QuerySingleOrDefaultAsync<(string Status, DateTime ExpiresAt)?>(
                """
                SELECT Status, ExpiresAt
                FROM DispatchOffers WITH (UPDLOCK, HOLDLOCK)
                WHERE Id = @OfferId AND RiderId = @RiderId AND OrderId = @OrderId;
                """,
                new { OfferId = offerId, RiderId = id, OrderId = orderId.Value }, tx);

            if (offer is null)
                throw new ApiException(404, "OFFER_NOT_FOUND", "Offer not found.");

            if (offer.Value.Status != "PENDING" || offer.Value.ExpiresAt <= now)
            {
                if (offer.Value.Status == "PENDING")
                {
                    await conn.ExecuteAsync(
                        "UPDATE DispatchOffers SET Status = 'EXPIRED' WHERE Id = @OfferId;",
                        new { OfferId = offerId }, tx);
                    await tx.CommitAsync();
                }
                throw new ApiException(409, "OFFER_EXPIRED", "Offer is no longer active or has timed out.");
            }

            if (order.Value.Status != "READY" || order.Value.AssignedRiderId is not null)
                throw new ApiException(409, "ORDER_ALREADY_ASSIGNED", "Order is no longer available for assignment.");

            var riderUpdated = await conn.ExecuteAsync(
                """
                UPDATE Riders
                SET ActiveOrders = ActiveOrders + 1
                WHERE Id = @RiderId AND ActiveOrders < Capacity;
                """,
                new { RiderId = id }, tx);

            if (riderUpdated == 0)
                throw new ApiException(409, "RIDER_AT_CAPACITY", "Rider has reached maximum active order capacity.");

            var orderUpdated = await conn.ExecuteAsync(
                """
                UPDATE Orders
                SET AssignedRiderId = @RiderId,
                    UpdatedAt = @Now
                WHERE Id = @OrderId
                  AND AssignedRiderId IS NULL
                  AND Status = 'READY';
                """,
                new { RiderId = id, OrderId = orderId.Value, Now = now }, tx);

            if (orderUpdated == 0)
                throw new ApiException(409, "ORDER_ALREADY_ASSIGNED", "Order was already assigned to another rider.");

            await conn.ExecuteAsync(
                """
                UPDATE DispatchOffers
                SET Status = 'ACCEPTED'
                WHERE Id = @OfferId AND Status = 'PENDING' AND ExpiresAt > @Now;
                """,
                new { OfferId = offerId, Now = now }, tx);

            await conn.ExecuteAsync(
                """
                UPDATE DispatchOffers
                SET Status = 'CANCELLED'
                WHERE OrderId = @OrderId AND Id <> @OfferId AND Status = 'PENDING';
                """,
                new { OrderId = orderId.Value, OfferId = offerId }, tx);

            await tx.CommitAsync();

            return Results.Ok(new
            {
                offer_id = offerId,
                order_id = orderId.Value,
                rider_id = id,
                status = "ACCEPTED"
            });
        }).RequireAuthorization();
    }
}
