using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace TomatoApi;

public sealed record CreateOrderRequest(
    Guid Restaurant_id,
    decimal Total,
    double Pickup_lat,
    double Pickup_lng,
    double Dropoff_lat,
    double Dropoff_lng);

public sealed record UpdateStatusRequest(string Status);

public sealed class OrderRow
{
    public Guid Id { get; set; }
    public Guid CustomerId { get; set; }
    public Guid RestaurantId { get; set; }
    public Guid? AssignedRiderId { get; set; }
    public string Status { get; set; } = "";
    public string PaymentStatus { get; set; } = "";
    public decimal Total { get; set; }
    public double PickupLat { get; set; }
    public double PickupLng { get; set; }
    public double DropoffLat { get; set; }
    public double DropoffLng { get; set; }
    public DateTime? AcceptedAt { get; set; }
    public DateTime? ReadyAt { get; set; }
    public DateTime? PickedUpAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public static class OrderEndpoints
{
    private static readonly Dictionary<string, HashSet<string>> AllowedTransitions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["PLACED"] = new(StringComparer.OrdinalIgnoreCase) { "ACCEPTED", "CANCELLED" },
            ["ACCEPTED"] = new(StringComparer.OrdinalIgnoreCase) { "READY", "CANCELLED" },
            ["READY"] = new(StringComparer.OrdinalIgnoreCase) { "PICKED_UP", "CANCELLED" },
            ["PICKED_UP"] = new(StringComparer.OrdinalIgnoreCase) { "DELIVERED" },
            ["DELIVERED"] = new(StringComparer.OrdinalIgnoreCase),
            ["CANCELLED"] = new(StringComparer.OrdinalIgnoreCase)
        };

    public static object ToOrderResponse(OrderRow o) => new
    {
        id = o.Id,
        status = o.Status,
        total = o.Total,
        payment_status = o.PaymentStatus,
        customer_id = o.CustomerId,
        restaurant_id = o.RestaurantId,
        assigned_rider_id = o.AssignedRiderId,
        pickup = new { lat = o.PickupLat, lng = o.PickupLng },
        dropoff = new { lat = o.DropoffLat, lng = o.DropoffLng },
        accepted_at = o.AcceptedAt,
        ready_at = o.ReadyAt,
        picked_up_at = o.PickedUpAt,
        delivered_at = o.DeliveredAt,
        created_at = o.CreatedAt,
        updated_at = o.UpdatedAt
    };

    public static void MapOrderEndpoints(this WebApplication app)
    {
        app.MapPost("/api/orders", async (
            HttpRequest httpReq,
            CreateOrderRequest req,
            ClaimsPrincipal user,
            IConfiguration config) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);
            if (role is not ("customer" or "admin"))
                throw new ApiException(403, "FORBIDDEN", "Only customers or admins can place orders.");

            var idemKey = httpReq.Headers["Idempotency-Key"].FirstOrDefault()?.Trim();
            if (string.IsNullOrWhiteSpace(idemKey) || idemKey.Length > 128)
                throw new ApiException(400, "MISSING_IDEMPOTENCY_KEY", "Idempotency-Key header is required (max 128 chars).");

            if (req.Restaurant_id == Guid.Empty || req.Total <= 0)
                throw new ApiException(400, "VALIDATION_ERROR", "Valid restaurant_id and positive total are required.");

            var payloadBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(req));
            var requestHash = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();

            await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
            await conn.OpenAsync();
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

            var existing = await conn.QuerySingleOrDefaultAsync<(string RequestHash, Guid OrderId)?>(
                """
                SELECT RequestHash, OrderId
                FROM OrderIdempotency WITH (UPDLOCK, HOLDLOCK)
                WHERE UserId = @UserId AND IdempotencyKey = @Key;
                """,
                new { UserId = userId, Key = idemKey }, tx);

            if (existing is not null)
            {
                if (!string.Equals(existing.Value.RequestHash, requestHash, StringComparison.Ordinal))
                    throw new ApiException(409, "IDEMPOTENCY_CONFLICT", "Idempotency-Key was already used with a different payload.");

                var existingOrder = await conn.QuerySingleAsync<OrderRow>(
                    "SELECT * FROM Orders WHERE Id = @Id;",
                    new { Id = existing.Value.OrderId }, tx);

                await tx.CommitAsync();
                return Results.Ok(ToOrderResponse(existingOrder));
            }

            var restaurantExists = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(1) FROM Users WHERE Id = @Id AND Role = 'restaurant';",
                new { Id = req.Restaurant_id }, tx);

            if (restaurantExists == 0)
                throw new ApiException(404, "RESTAURANT_NOT_FOUND", "Restaurant does not exist.");

            var orderId = Guid.NewGuid();
            await conn.ExecuteAsync(
                """
                INSERT INTO Orders (
                    Id, CustomerId, RestaurantId, Status, PaymentStatus, Total,
                    PickupLat, PickupLng, DropoffLat, DropoffLng
                )
                VALUES (
                    @Id, @CustomerId, @RestaurantId, 'PLACED', 'PENDING', @Total,
                    @PickupLat, @PickupLng, @DropoffLat, @DropoffLng
                );
                """,
                new
                {
                    Id = orderId,
                    CustomerId = userId,
                    RestaurantId = req.Restaurant_id,
                    req.Total,
                    PickupLat = req.Pickup_lat,
                    PickupLng = req.Pickup_lng,
                    DropoffLat = req.Dropoff_lat,
                    DropoffLng = req.Dropoff_lng
                }, tx);

            await conn.ExecuteAsync(
                """
                INSERT INTO OrderIdempotency (UserId, IdempotencyKey, RequestHash, OrderId)
                VALUES (@UserId, @Key, @Hash, @OrderId);
                """,
                new { UserId = userId, Key = idemKey, Hash = requestHash, OrderId = orderId }, tx);

            var created = await conn.QuerySingleAsync<OrderRow>(
                "SELECT * FROM Orders WHERE Id = @Id;",
                new { Id = orderId }, tx);

            await tx.CommitAsync();
            return Results.Created($"/api/orders/{orderId}", ToOrderResponse(created));
        }).RequireAuthorization();

        app.MapGet("/api/orders/{id:guid}", async (
            Guid id,
            ClaimsPrincipal user,
            IConfiguration config) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);

            await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
            var order = await conn.QuerySingleOrDefaultAsync<OrderRow>(
                "SELECT * FROM Orders WHERE Id = @Id;",
                new { Id = id });

            if (order is null)
                throw new ApiException(404, "ORDER_NOT_FOUND", "Order not found.");

            var allowed = role == "admin"
                || (role == "customer" && order.CustomerId == userId)
                || (role == "restaurant" && order.RestaurantId == userId)
                || (role == "rider" && order.AssignedRiderId == userId);

            if (!allowed)
                throw new ApiException(403, "FORBIDDEN", "You do not have access to this order.");

            return Results.Ok(ToOrderResponse(order));
        }).RequireAuthorization();

        app.MapPost("/api/orders/{id:guid}/status", async (
            Guid id,
            UpdateStatusRequest req,
            ClaimsPrincipal user,
            IConfiguration config,
            DispatchQueue dispatchQueue) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);
            var target = (req.Status ?? string.Empty).Trim().ToUpperInvariant();

            if (!AllowedTransitions.ContainsKey(target))
                throw new ApiException(400, "INVALID_STATUS", $"Unknown status '{req.Status}'.");

            await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
            await conn.OpenAsync();
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

            var order = await conn.QuerySingleOrDefaultAsync<OrderRow>(
                "SELECT * FROM Orders WITH (UPDLOCK, HOLDLOCK) WHERE Id = @Id;",
                new { Id = id }, tx);

            if (order is null)
                throw new ApiException(404, "ORDER_NOT_FOUND", "Order not found.");

            if (role == "restaurant" && order.RestaurantId != userId)
                throw new ApiException(403, "FORBIDDEN", "Order belongs to another restaurant.");
            if (role == "rider" && order.AssignedRiderId != userId)
                throw new ApiException(403, "FORBIDDEN", "Order is not assigned to this rider.");
            if (role == "customer" && (order.CustomerId != userId || target != "CANCELLED"))
                throw new ApiException(403, "FORBIDDEN", "Customers may only cancel their own orders.");

            if (!AllowedTransitions[order.Status].Contains(target))
                throw new ApiException(409, "INVALID_TRANSITION", $"Cannot transition from {order.Status} to {target}.");

            if (target == "ACCEPTED" && !string.Equals(order.PaymentStatus, "SUCCEEDED", StringComparison.OrdinalIgnoreCase))
                throw new ApiException(409, "PAYMENT_REQUIRED", "Order cannot be accepted before payment succeeds.");

            if (target == "PICKED_UP" && order.AssignedRiderId is null)
                throw new ApiException(409, "RIDER_NOT_ASSIGNED", "Order cannot be picked up before a rider is assigned.");

            await conn.ExecuteAsync(
                """
                UPDATE Orders
                SET Status = @Status,
                    AcceptedAt = CASE WHEN @Status = 'ACCEPTED' THEN SYSUTCDATETIME() ELSE AcceptedAt END,
                    ReadyAt = CASE WHEN @Status = 'READY' THEN SYSUTCDATETIME() ELSE ReadyAt END,
                    PickedUpAt = CASE WHEN @Status = 'PICKED_UP' THEN SYSUTCDATETIME() ELSE PickedUpAt END,
                    DeliveredAt = CASE WHEN @Status = 'DELIVERED' THEN SYSUTCDATETIME() ELSE DeliveredAt END,
                    UpdatedAt = SYSUTCDATETIME()
                WHERE Id = @Id;
                """,
                new { Id = id, Status = target }, tx);

            if (target is "DELIVERED" or "CANCELLED" && order.AssignedRiderId is Guid riderId)
            {
                await conn.ExecuteAsync(
                    """
                    UPDATE Riders
                    SET ActiveOrders = CASE WHEN ActiveOrders > 0 THEN ActiveOrders - 1 ELSE 0 END
                    WHERE Id = @RiderId;
                    """,
                    new { RiderId = riderId }, tx);
            }

            if (target == "CANCELLED")
            {
                await conn.ExecuteAsync(
                    "UPDATE DispatchOffers SET Status = 'CANCELLED' WHERE OrderId = @OrderId AND Status = 'PENDING';",
                    new { OrderId = id }, tx);
            }

            var updated = await conn.QuerySingleAsync<OrderRow>(
                "SELECT * FROM Orders WHERE Id = @Id;",
                new { Id = id }, tx);

            await tx.CommitAsync();

            if (target == "READY")
                await dispatchQueue.EnqueueAsync(id);

            return Results.Ok(ToOrderResponse(updated));
        }).RequireAuthorization();
    }
}
