using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.SqlClient;

namespace TomatoApi;

public sealed record SupportAskRequest(Guid Order_id, string Question);

public static class SupportEndpoints
{
    private const string GeminiModel = "gemini-2.5-flash";

    public static void MapSupportEndpoints(this WebApplication app)
    {
        app.MapPost("/api/support/ask", async (
            SupportAskRequest req,
            ClaimsPrincipal user,
            IConfiguration config,
            IHttpClientFactory httpClientFactory) =>
        {
            var userId = JwtTokenService.GetUserId(user);
            var role = JwtTokenService.GetRole(user);

            if (req.Order_id == Guid.Empty || string.IsNullOrWhiteSpace(req.Question))
                throw new ApiException(400, "VALIDATION_ERROR", "order_id and question are required.");

            var connStr = config.GetConnectionString("Default")!;
            await using (var authConn = new SqlConnection(connStr))
            {
                var order = await authConn.QuerySingleOrDefaultAsync<OrderRow>(
                    "SELECT * FROM Orders WHERE Id = @Id;",
                    new { Id = req.Order_id });

                if (order is null)
                    throw new ApiException(404, "ORDER_NOT_FOUND", "Order not found.");

                var allowed = role == "admin"
                    || (role == "customer" && order.CustomerId == userId)
                    || (role == "restaurant" && order.RestaurantId == userId)
                    || (role == "rider" && order.AssignedRiderId == userId);

                if (!allowed)
                    throw new ApiException(403, "FORBIDDEN", "You do not have access to this order.");
            }

            var delayReason = await ClassifyDelayReasonAsync(connStr, req.Order_id);
            var apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                ?? config["GeminiApiKey"];

            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                var aiAnswer = await RunGeminiToolLoopAsync(
                    httpClientFactory,
                    apiKey,
                    connStr,
                    req.Order_id,
                    req.Question,
                    delayReason);

                if (!string.IsNullOrWhiteSpace(aiAnswer))
                {
                    return Results.Ok(new
                    {
                        order_id = req.Order_id,
                        answer = aiAnswer,
                        delay_reason = delayReason
                    });
                }
            }

            var statusData = await GetOrderStatusToolAsync(connStr, req.Order_id);
            var etaData = await GetRiderEtaToolAsync(connStr, req.Order_id);
            var fallbackAnswer =
                $"Order {req.Order_id} is currently {statusData["status"]} (payment: {statusData["payment_status"]}). " +
                $"Ops delay classification: {delayReason}. " +
                (etaData["eta_seconds"] is JsonNode etaNode
                    ? $"Estimated arrival is about {Math.Max(1, (int)Math.Ceiling(etaNode.GetValue<int>() / 60.0))} minute(s)."
                    : "No live rider ETA is available yet.");

            return Results.Ok(new
            {
                order_id = req.Order_id,
                answer = fallbackAnswer,
                delay_reason = delayReason
            });
        }).RequireAuthorization();
    }

    private static async Task<string> ClassifyDelayReasonAsync(string connStr, Guid orderId)
    {
        await using var conn = new SqlConnection(connStr);
        var order = await conn.QuerySingleAsync<OrderRow>(
            "SELECT * FROM Orders WHERE Id = @Id;",
            new { Id = orderId });

        if (order.Status is "DELIVERED" or "CANCELLED")
            return "ON_TIME";

        if (order.Status == "PLACED" && order.PaymentStatus != "SUCCEEDED")
            return "PAYMENT_PENDING";

        var now = DateTime.UtcNow;

        if (order.Status == "ACCEPTED" && order.AcceptedAt is DateTime acceptedAt
            && (now - acceptedAt).TotalMinutes > 15)
            return "RESTAURANT_PREP_DELAY";

        if (order.Status == "READY" && order.AssignedRiderId is null)
        {
            var expiredCount = await conn.ExecuteScalarAsync<int>(
                "SELECT COUNT(1) FROM DispatchOffers WHERE OrderId = @OrderId AND Status = 'EXPIRED';",
                new { OrderId = orderId });

            return expiredCount > 0 ? "OFFER_EXPIRY_LOOP" : "NO_RIDER_AVAILABLE";
        }

        if (order.AssignedRiderId is Guid riderId)
        {
            var lastPing = await conn.ExecuteScalarAsync<DateTime?>(
                "SELECT LastPingAt FROM Riders WHERE Id = @RiderId;",
                new { RiderId = riderId });

            if (lastPing is null || (now - lastPing.Value).TotalSeconds > 60)
                return "RIDER_OFFLINE";

            if (order.Status == "PICKED_UP" && order.PickedUpAt is DateTime pickedUpAt
                && (now - pickedUpAt).TotalMinutes > 25)
                return "TRAFFIC_OR_SLOW_TRANSIT";
        }

        return "ON_TIME";
    }

    private static async Task<JsonObject> GetOrderStatusToolAsync(string connStr, Guid orderId)
    {
        await using var conn = new SqlConnection(connStr);
        var order = await conn.QuerySingleOrDefaultAsync<OrderRow>(
            "SELECT * FROM Orders WHERE Id = @Id;",
            new { Id = orderId });

        if (order is null)
            return new JsonObject { ["found"] = false };

        return new JsonObject
        {
            ["found"] = true,
            ["order_id"] = order.Id.ToString(),
            ["status"] = order.Status,
            ["payment_status"] = order.PaymentStatus,
            ["total"] = order.Total,
            ["assigned_rider_id"] = order.AssignedRiderId?.ToString()
        };
    }

    private static async Task<JsonObject> GetOrderTimelineToolAsync(string connStr, Guid orderId)
    {
        await using var conn = new SqlConnection(connStr);
        var order = await conn.QuerySingleOrDefaultAsync<OrderRow>(
            "SELECT * FROM Orders WHERE Id = @Id;",
            new { Id = orderId });

        if (order is null)
            return new JsonObject { ["found"] = false };

        var expiredOffers = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(1) FROM DispatchOffers WHERE OrderId = @OrderId AND Status = 'EXPIRED';",
            new { OrderId = orderId });

        return new JsonObject
        {
            ["found"] = true,
            ["created_at"] = order.CreatedAt.ToString("O"),
            ["accepted_at"] = order.AcceptedAt?.ToString("O"),
            ["ready_at"] = order.ReadyAt?.ToString("O"),
            ["picked_up_at"] = order.PickedUpAt?.ToString("O"),
            ["delivered_at"] = order.DeliveredAt?.ToString("O"),
            ["expired_offer_count"] = expiredOffers
        };
    }

    private static async Task<JsonObject> GetRiderEtaToolAsync(string connStr, Guid orderId)
    {
        await using var conn = new SqlConnection(connStr);
        var order = await conn.QuerySingleOrDefaultAsync<OrderRow>(
            "SELECT * FROM Orders WHERE Id = @Id;",
            new { Id = orderId });

        if (order is null || order.AssignedRiderId is null)
            return new JsonObject { ["assigned"] = false, ["eta_seconds"] = null };

        var rider = await conn.QuerySingleOrDefaultAsync<(double? Lat, double? Lng, DateTime? LastPingAt)?>(
            "SELECT Lat, Lng, LastPingAt FROM Riders WHERE Id = @RiderId;",
            new { RiderId = order.AssignedRiderId.Value });

        var eta = EtaCalculator.ComputeEtaSeconds(order, rider?.Lat, rider?.Lng);
        var online = rider?.LastPingAt is DateTime ping && (DateTime.UtcNow - ping).TotalSeconds <= 60;

        return new JsonObject
        {
            ["assigned"] = true,
            ["rider_online"] = online,
            ["eta_seconds"] = eta
        };
    }

    private static async Task<string?> RunGeminiToolLoopAsync(
        IHttpClientFactory httpClientFactory,
        string apiKey,
        string connStr,
        Guid orderId,
        string question,
        string delayReason)
    {
        var client = httpClientFactory.CreateClient();
        var url = $"https://googleapis.com{GeminiModel}:generateContent?key={Uri.EscapeDataString(apiKey)}";

        var contents = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["text"] = $"Order ID: {orderId}\nOps delay_reason: {delayReason}\nCustomer question: {question}"
                    }
                }
            }
        };

        var tools = new JsonArray
        {
            new JsonObject
            {
                ["functionDeclarations"] = new JsonArray
                {
                    BuildToolDecl("get_order_status", "Fetch current order status, payment status, and assigned rider."),
                    BuildToolDecl("get_order_timeline", "Fetch order timestamps and expired dispatch offer count."),
                    BuildToolDecl("get_rider_eta", "Fetch whether the assigned rider is online and live ETA in seconds.")
                }
            }
        };

        for (var turn = 0; turn < 4; turn++)
        {
            var body = new JsonObject
            {
                ["systemInstruction"] = new JsonObject
                {
                    ["parts"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["text"] = "You are Tomato support. Always call the provided order tools before answering. Never invent or guess a status, timestamp, or ETA. State only facts returned by tool outputs and include the ops delay_reason."
                        }
                    }
                },
                ["contents"] = JsonNode.Parse(contents.ToJsonString()),
                ["tools"] = JsonNode.Parse(tools.ToJsonString())
            };

            using var resp = await client.PostAsync(
                url,
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));

            if (!resp.IsSuccessStatusCode)
                return null;

            var respJson = JsonNode.Parse(await resp.Content.ReadAsStringAsync());
            var modelContent = respJson?["candidates"]?[0]?["content"]?.AsObject();
            var parts = modelContent?["parts"]?.AsArray();
            if (modelContent is null || parts is null)
                return null;

            contents.Add(JsonNode.Parse(modelContent.ToJsonString()));

            var functionCalls = parts
                .Select(p => p?["functionCall"]?.AsObject())
                .Where(fc => fc is not null)
                .ToList();

            if (functionCalls.Count == 0)
            {
                return string.Join(
                    " ",
                    parts.Select(p => p?["text"]?.GetValue<string>()).Where(t => !string.IsNullOrWhiteSpace(t)));
            }

            var responseParts = new JsonArray();
            foreach (var fc in functionCalls)
            {
                var name = fc!["name"]?.GetValue<string>() ?? "";
                var toolResult = name switch
                {
                    "get_order_status" => await GetOrderStatusToolAsync(connStr, orderId),
                    "get_order_timeline" => await GetOrderTimelineToolAsync(connStr, orderId),
                    "get_rider_eta" => await GetRiderEtaToolAsync(connStr, orderId),
                    _ => new JsonObject { ["error"] = "Unknown tool" }
                };

                responseParts.Add(new JsonObject
                {
                    ["functionResponse"] = new JsonObject
                    {
                        ["name"] = name,
                        ["response"] = toolResult
                    }
                });
            }

            contents.Add(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = responseParts
            });
        }

        return null;
    }

    private static JsonObject BuildToolDecl(string name, string description) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["parameters"] = new JsonObject
        {
            ["type"] = "OBJECT",
            ["properties"] = new JsonObject
            {
                ["order_id"] = new JsonObject { ["type"] = "STRING" }
            },
            ["required"] = new JsonArray { "order_id" }
        }
    };
}
