# Tomato Delivery Backend (ASP.NET Core + MSSQL)

Single-deployable ASP.NET Core Minimal API backed by Microsoft SQL Server.
OpenAPI / Swagger UI is served at `/docs`.

## Environment Variables
- `ConnectionStrings__Default`: SQL Server connection string
- `Jwt__Secret`: Signing secret for Bearer JWTs (32+ chars)
- `WEBHOOK_SECRET`: `whsec_aiopen_r2_test`
- `ENABLE_EVAL_HOOKS`: `true`
- `GEMINI_API_KEY`: Gemini API key for tool-calling support (`POST /api/support/ask`)

## Run Locally
1. Execute `TomatoApi/schema.sql` against your SQL Server instance to create `TomatoDb` and all tables.
2. Start `TomatoApi` from Visual Studio (`F5`) or `dotnet run --project TomatoApi`.
3. Open `/docs` for Swagger UI or run `python simulator.py http://localhost:5008`.

## Key Endpoints
- `POST /api/orders` (requires `Idempotency-Key` header)
- `GET /api/orders/:id`
- `POST /api/orders/:id/status` (`PLACED -> ACCEPTED -> READY -> PICKED_UP -> DELIVERED`, plus `CANCELLED`)
- `POST /api/riders/:id/location` (riders silent for 60s go offline)
- `GET /api/riders/:id/offers` (`{"offers": [{"offer_id", "order_id"}]}`)
- `POST /api/riders/:id/offers/:offerId/accept`
- `GET /api/orders/:id/track` (SSE `text/event-stream` with live location and Haversine ETA)
- `POST /api/payments/webhook` (`X-Signature: t=<unix>,v1=<hex HMAC-SHA256(secret, "<t>.<raw body>")>`)
- `POST /api/support/ask` (Gemini tool calls against live SQL state + ops `delay_reason`)
- `POST /api/eval/actors` (gated by `ENABLE_EVAL_HOOKS=true`)
