Set-Content ARCHITECTURE.md @"
# Tomato Backend Architecture

## Components
- **HTTP API (``Program.cs``, ``*Endpoints.cs``):** ASP.NET Core Minimal API with JWT Bearer auth (``customer``, ``restaurant``, ``rider``, ``admin``), unified JSON errors (``{"error":{"code","message","details"}}``), and Swagger UI at ``/docs`` [0.1.2, 0.1.10].
- **Order & Payment Store (MSSQL):** Tables ``Users``, ``Riders``, ``Orders``, ``OrderIdempotency``, ``DispatchOffers`` (with filtered unique index ``UX_DispatchOffers_OneAcceptedPerOrder``), and ``ProcessedWebhooks``.
- **Async Dispatch (``DispatchQueue.cs``, ``DispatchWorker.cs``):** ``POST /api/orders/:id/status`` enqueues ``READY`` orders onto an unbounded ``Channel<Guid>`` without dispatching inside the HTTP request [0.1.5, 0.1.8]; a ``BackgroundService`` offers orders to the nearest online rider (``LastPingAt`` within 60 seconds, within 10 km) and scans expired 30-second offers every second [0.1.6].
- **Live Tracking (``TrackingEndpoints.cs``):** ``GET /api/orders/:id/track`` streams Server-Sent Events (``text/event-stream``) with live rider location, online state, and Haversine ETA at 25 km/h.
- **AI Support (``SupportEndpoints.cs``):** ``POST /api/support/ask`` runs Gemini tool calling (``get_order_status``, ``get_order_timeline``, ``get_rider_eta``) against live SQL state and classifies ops ``delay_reason``.

## Concurrency & Security Guarantees
- **Zero double assignment & capacity safety:** ``POST /api/riders/:id/offers/:offerId/accept`` acquires ``UPDLOCK, HOLDLOCK`` in fixed order (``Riders -> Orders -> DispatchOffers``), runs conditional updates (``ActiveOrders < Capacity`` and ``AssignedRiderId IS NULL``), and is backed by ``CK_Riders_Capacity`` and filtered unique index ``UX_DispatchOffers_OneAcceptedPerOrder``.
- **30-second timeout enforcement:** Evaluated against database ``SYSUTCDATETIME()`` (``ExpiresAt > @Now``) inside the accept transaction so late accepts fail with ``409 OFFER_EXPIRED``.
- **Webhook verification:** ``POST /api/payments/webhook`` buffers raw request bytes, verifies ``X-Signature: t=<unix>,v1=<hex HMAC-SHA256(secret, "<t>.<raw body>")>`` with ``CryptographicOperations.FixedTimeEquals``, enforces a 300-second replay window, and deduplicates event IDs in ``ProcessedWebhooks`` [0.1.9].
"@
