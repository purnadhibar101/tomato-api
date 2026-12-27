using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace TomatoApi;

public static class PaymentEndpoints
{
    private const long ReplayWindowSeconds = 300;

    public static void MapPaymentEndpoints(this WebApplication app)
    {
        app.MapPost("/api/payments/webhook", async (
            HttpRequest request,
            IConfiguration config) =>
        {
            request.EnableBuffering();
            using var reader = new StreamReader(request.Body, Encoding.UTF8, leaveOpen: true);
            var rawBody = await reader.ReadToEndAsync();
            request.Body.Position = 0;

            var sigHeader = request.Headers["X-Signature"].FirstOrDefault();
            if (!TryParseSignature(sigHeader, out var timestamp, out var providedHex))
                throw new ApiException(401, "INVALID_SIGNATURE", "Missing or malformed X-Signature header.");

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (Math.Abs(nowUnix - timestamp) > ReplayWindowSeconds)
                throw new ApiException(401, "SIGNATURE_EXPIRED", "Webhook timestamp is outside the allowed window.");

            var secret = Environment.GetEnvironmentVariable("WEBHOOK_SECRET")
                ?? config["WebhookSecret"]
                ?? "whsec_aiopen_r2_test";

            var signedPayload = $"{timestamp}.{rawBody}";
            var expectedBytes = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(secret),
                Encoding.UTF8.GetBytes(signedPayload));

            byte[] providedBytes;
            try
            {
                providedBytes = Convert.FromHexString(providedHex);
            }
            catch (FormatException)
            {
                throw new ApiException(401, "INVALID_SIGNATURE", "Signature hex is invalid.");
            }

            if (providedBytes.Length != expectedBytes.Length
                || !CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes))
                throw new ApiException(401, "INVALID_SIGNATURE", "Webhook signature verification failed.");

            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            var eventId = root.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var eventType = root.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : null;

            if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(eventType))
                throw new ApiException(400, "INVALID_WEBHOOK", "Webhook id and type are required.");

            await using var conn = new SqlConnection(config.GetConnectionString("Default")!);
            await conn.OpenAsync();
            await using var tx = (SqlTransaction)await conn.BeginTransactionAsync();

            var inserted = await conn.ExecuteScalarAsync<int>(
    """
    IF NOT EXISTS (SELECT 1 FROM ProcessedWebhooks WITH (UPDLOCK, HOLDLOCK) WHERE EventId = @EventId)
    BEGIN
        INSERT INTO ProcessedWebhooks (EventId) VALUES (@EventId);
        SELECT 1;
    END
    ELSE
    BEGIN
        SELECT 0;
    END
    """,
    new { EventId = eventId }, tx);

            if (inserted == 0)
            {
                await tx.CommitAsync();
                return Results.Ok(new { received = true, duplicate = true });
            }


            if (eventType == "payment.succeeded"
                && root.TryGetProperty("data", out var dataProp)
                && dataProp.TryGetProperty("order_id", out var orderIdProp)
                && Guid.TryParse(orderIdProp.GetString(), out var orderId))
            {
                await conn.ExecuteAsync(
                    """
                    UPDATE Orders
                    SET PaymentStatus = 'SUCCEEDED',
                        UpdatedAt = SYSUTCDATETIME()
                    WHERE Id = @OrderId;
                    """,
                    new { OrderId = orderId }, tx);
            }

            await tx.CommitAsync();
            return Results.Ok(new { received = true });
        });
    }

    private static bool TryParseSignature(string? header, out long timestamp, out string v1Hex)
    {
        timestamp = 0;
        v1Hex = "";
        if (string.IsNullOrWhiteSpace(header))
            return false;

        long? parsedT = null;
        string? parsedV1 = null;

        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0) continue;

            var key = part[..idx];
            var val = part[(idx + 1)..];
            if (key == "t" && long.TryParse(val, out var t))
                parsedT = t;
            else if (key == "v1")
                parsedV1 = val;
        }

        if (parsedT is null || string.IsNullOrWhiteSpace(parsedV1))
            return false;

        timestamp = parsedT.Value;
        v1Hex = parsedV1;
        return true;
    }
}
