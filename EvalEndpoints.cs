using Dapper;
using Microsoft.Data.SqlClient;

namespace TomatoApi;

public sealed record NearPoint(double Lat, double Lng);

public sealed record EvalActorsRequest(
    int Riders,
    int Restaurants,
    int Customers,
    NearPoint? Near,
    int Rider_capacity = 2);

public static class EvalEndpoints
{
    public static void MapEvalEndpoints(this WebApplication app)
    {
        app.MapPost("/api/eval/actors", async (
            EvalActorsRequest req,
            IConfiguration config,
            JwtTokenService jwt) =>
        {
            var enabled = config.GetValue<bool>("EnableEvalHooks")
                || string.Equals(
                    Environment.GetEnvironmentVariable("ENABLE_EVAL_HOOKS"),
                    "true",
                    StringComparison.OrdinalIgnoreCase);

            if (!enabled)
                return ApiErrors.Json(404, "NOT_FOUND", "Eval hooks are disabled.");

            if (req.Riders < 0 || req.Restaurants < 0 || req.Customers < 0 || req.Rider_capacity < 1)
                return ApiErrors.Json(400, "VALIDATION_ERROR", "Actor counts must be >= 0 and rider_capacity >= 1.");

            var baseLat = req.Near?.Lat ?? 22.5726;
            var baseLng = req.Near?.Lng ?? 88.3639;
            var connStr = config.GetConnectionString("Default")!;

            await using var conn = new SqlConnection(connStr);
            await conn.OpenAsync();
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

            var riders = new List<object>();
            for (var i = 0; i < req.Riders; i++)
            {
                var id = Guid.NewGuid();
                var lat = baseLat + (i % 10) * 0.0005;
                var lng = baseLng + (i / 10) * 0.0005;

                await conn.ExecuteAsync(
                    "INSERT INTO Users (Id, Role) VALUES (@Id, 'rider');",
                    new { Id = id }, tx);

                await conn.ExecuteAsync(
                    """
                    INSERT INTO Riders (Id, Capacity, ActiveOrders, Lat, Lng, LastPingAt)
                    VALUES (@Id, @Capacity, 0, @Lat, @Lng, SYSUTCDATETIME());
                    """,
                    new { Id = id, Capacity = req.Rider_capacity, Lat = lat, Lng = lng }, tx);

                riders.Add(new
                {
                    id,
                    token = jwt.CreateToken(id, "rider"),
                    capacity = req.Rider_capacity
                });
            }

            var restaurants = new List<object>();
            for (var i = 0; i < req.Restaurants; i++)
            {
                var id = Guid.NewGuid();
                await conn.ExecuteAsync(
                    "INSERT INTO Users (Id, Role) VALUES (@Id, 'restaurant');",
                    new { Id = id }, tx);

                restaurants.Add(new
                {
                    id,
                    token = jwt.CreateToken(id, "restaurant")
                });
            }

            var customers = new List<object>();
            for (var i = 0; i < req.Customers; i++)
            {
                var id = Guid.NewGuid();
                await conn.ExecuteAsync(
                    "INSERT INTO Users (Id, Role) VALUES (@Id, 'customer');",
                    new { Id = id }, tx);

                customers.Add(new
                {
                    id,
                    token = jwt.CreateToken(id, "customer")
                });
            }

            await tx.CommitAsync();

            return Results.Ok(new { riders, restaurants, customers });
        });
    }
}
