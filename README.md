# Chronoline

**Event timeline & dispatch service** — register events from any domain, keep
them as a queryable timeline, and immediately dispatch each event to the
destinations configured for its type: a message broker or an HTTP callback.

Chronoline is a **modular monolith** built with **.NET 10**, PostgreSQL and
RabbitMQ, with a Blazor admin UI. It is dual-licensed: AGPL-3.0 for open
source use, commercial license available (see [LICENSING.md](LICENSING.md)).

## The idea

Clients register events with:

- **origin domain** (e.g. `orders`)
- **external id** of the entity in that domain (e.g. order `123`)
- **event type** (e.g. `order.paid`)
- **timestamp** of when the fact happened
- an **arbitrary JSON payload** (stored as `jsonb`, no imposed schema)

For each event type, administrators configure one or more **destinations**:

- **Broker destination** — publish the payload to a message broker
  (RabbitMQ today, behind an `IMessageBroker` abstraction so Kafka/SQS can be
  added later; the broker choice is part of the destination configuration).
- **HTTP callback destination** — call another API. The response matters:
  status code, response body and duration are stored for every attempt, with
  **smart retry** (exponential backoff with jitter; no retry on 4xx except
  408/429; retry on 5xx, timeouts and network errors, up to a configured
  maximum) and structured logs.

Everything is queryable as a **timeline** per domain + external id, including
the full dispatch attempt history.

Dispatch is immediate but reliable: the event and its dispatch intents are
written in one transaction (**transactional outbox**), and a background
worker publishes/calls right away, retrying when a destination is down —
nothing is silently lost.

## Architecture

Modular monolith: one deployable, clear module boundaries. Each module owns
its PostgreSQL schema and exposes contracts; modules never touch each
other's tables.

| Module | Responsibility | Owns |
| --- | --- | --- |
| `Chronoline.Modules.Configuration` | Event types and destinations (CRUD) | schema `configuration` |
| `Chronoline.Modules.Ingestion` | `POST /api/events`, idempotency, transactional outbox | schema `ingestion` |
| `Chronoline.Modules.Dispatch` | Outbox worker, broker publishing, HTTP callbacks, retry, attempt history, ops dashboard service | schema `dispatch` |
| `Chronoline.Modules.Timeline` | Timeline queries composing events + attempts | — (read model) |
| `Chronoline.SharedKernel` | Minimal shared abstractions (clock) | — |
| `Chronoline.Host` | ASP.NET Core host: minimal APIs + Blazor admin | — |

Key design points:

- **Destination snapshots**: when an event is registered, the destination
  configuration is snapshotted into the outbox row. Later configuration
  changes never affect events already in flight.
- **Broker abstraction**: `IMessageBroker` with a `BrokerKind` per
  destination. RabbitMQ is implemented; adding Kafka/SQS means a new
  implementation + enum value, no changes to ingestion or configuration.
- **HTTP API**: ASP.NET Core minimal APIs. The Blazor admin (interactive
  server) talks to the same module services in-process.
- **Multi-instance outbox claiming**: workers claim due rows with
  `SELECT ... FOR UPDATE SKIP LOCKED`, stamping each row with the claiming
  instance id (`ClaimedBy`/`ClaimedAt`). Only the claimer may finalize a
  row (conditional update on `Status = Processing AND ClaimedBy = instance`).
  A row stuck in `Processing` past the claim visibility timeout
  (`Dispatch:ClaimVisibilityTimeoutSeconds`, default 600s — keep it above
  the worst time to process one batch) is reclaimable, which recovers work
  from crashed instances. Running several host instances against the same
  database is therefore safe.
- **Ops dashboard** (`/ops` in the admin, "Operations"): outbox counts by
  status, oldest pending age, throughput (last hour/24h), average attempts,
  recent errors (filterable by destination/kind) and the dead-letter queue
  with detail (payload + attempt history), **requeue** and **discard**
  actions. Requeue resets `Attempts` to 0 and increments `Generation`
  (attempt history is kept); discard marks the row `Discarded`. Both are
  conditional updates on `Status = Failed`, so concurrent operators cannot
  double-apply them. The page auto-refreshes every 5s (toggleable).

## Running locally

Prerequisites: .NET 10 SDK and Docker.

```bash
# 1. Infrastructure: PostgreSQL + RabbitMQ (management UI on :15672)
docker compose up -d

# 2. Run the host (API + Blazor admin)
dotnet run --project src/Chronoline.Host
```

Then open the URL printed in the console (default `http://localhost:5000`).
EF Core migrations for each module schema (`configuration`, `ingestion`,
`dispatch`) are applied automatically on startup when `Database:AutoMigrate`
is `true` (default).

### Try it

1. In the admin UI, go to **Event types** and create domain `orders`,
   name `order.paid`.
2. Add a destination — e.g. a broker destination with exchange
   `chronoline.events` and routing key `orders.order.paid`, or a callback
   URL such as `https://webhook.site/<your-id>`.
3. Register an event:

```bash
curl -X POST http://localhost:5000/api/events \
  -H "Content-Type: application/json" \
  -H "Idempotency-Key: order-123-paid" \
  -d '{
    "domain": "orders",
    "externalId": "123",
    "eventType": "order.paid",
    "occurredAt": "2026-12-21T18:00:00Z",
    "payload": { "amount": 199.90, "currency": "BRL" }
  }'
```

4. See the timeline and dispatch attempts:

```bash
curl http://localhost:5000/api/timeline/orders/123
```

…or open **Timeline** in the admin UI. Repeating the POST with the same
`Idempotency-Key` returns the existing event instead of duplicating it.

## API summary

| Method | Route | Required Scope | Description |
| --- | --- | --- | --- |
| `POST` | `/api/events` | `events:write` | Register an event (optional `Idempotency-Key` header) |
| `GET` | `/api/timeline/{domain}/{externalId}` | `timeline:read` | Timeline with dispatch attempts |
| `GET` | `/api/events/{id}` | `timeline:read` | Single event with dispatch attempts |
| `GET/POST` | `/api/configuration/event-types` | `admin` | List / create event types |
| `GET/PATCH/DELETE` | `/api/configuration/event-types/{id}` | `admin` | Get / update (or pause/resume) / delete an event type |
| `POST` | `/api/configuration/event-types/{id}/destinations` | `admin` | Add a destination |
| `PATCH/DELETE` | `/api/configuration/destinations/{id}` | `admin` | Update (or pause/resume) / delete a destination |
| `GET/POST` | `/api/configuration/api-keys` | `admin` | List / create scoped API keys |
| `POST` | `/api/configuration/api-keys/{id}/revoke` | `admin` | Revoke an API key |
| `GET` | `/api/ops/outbox/stats` | `admin` | Outbox health (counts, oldest pending, throughput) |
| `GET` | `/api/ops/errors?take=&destination=&kind=` | `admin` | Recent failed attempts |
| `GET` | `/api/ops/dead-letters` | `admin` | Dead letters (retries exhausted) |
| `GET` | `/api/ops/dead-letters/{outboxId}` | `admin` | Dead letter detail: payload + attempts |
| `POST` | `/api/ops/dead-letters/{outboxId}/requeue` | `admin` | Requeue a dead letter (409 if not Failed) |
| `POST` | `/api/ops/dead-letters/{outboxId}/discard` | `admin` | Discard a dead letter (409 if not Failed) |
| `GET` | `/health` · `/health/live` | anonymous | Liveness probe (JSON) |
| `GET` | `/health/ready` | anonymous | Readiness probe checking PostgreSQL & RabbitMQ (JSON, 503 if unhealthy) |

The `admin` scope (or an authorized OIDC admin session cookie) grants access to all API routes.

## Security

- **API Keys**: send via `X-Api-Key: <key>` or `Authorization: Bearer <key>`. Keys are stored as SHA-256 hashes in `configuration."ApiKeys"` with fine-grained scopes (`events:write`, `timeline:read`, `admin`), optional expiration, and revocation via `/api-keys` or `/api/configuration/api-keys`. Set `Security__BootstrapApiKey` to idempotently seed an initial `admin` key on startup.
- **OIDC Admin UI**: configure `Security:Oidc` (`Enabled=true`, `Authority`, `ClientId`, optional `ClientSecret` and `RequiredRole`) for Keycloak, Auth0, Microsoft Entra ID, etc. (PKCE enabled; Keycloak `realm_access.roles` is unpacked automatically). In production (`Security:RequireAuthentication=true`), the admin UI fails closed until OIDC is enabled. In `Development` (`appsettings.Development.json`), `Security:RequireAuthentication` defaults to `false` for frictionless local runs.
- **Callback secret encryption**: `AuthHeaderValue` is encrypted at rest using ASP.NET Core Data Protection (`Security:DataProtectionKeysPath` recommended for persistent/multi-replica deployments) and is never copied into `ingestion."Outbox"`; credentials are resolved by `DestinationId` at dispatch time.
- **SSRF protection**: when `Dispatch:AllowPrivateCallbackAddresses` is `false` (production default), private, loopback, CGNAT, link-local (including `169.254.169.254`), IPv6 ULA/link-local, and IPv4-mapped IPv6 addresses are blocked at both destination creation and TCP connect time (with HTTP redirects disabled). `appsettings.Development.json` sets it to `true` for local testing.

## Observability & Retention

- **Health probes**: `/health/live` (process liveness) and `/health/ready` (PostgreSQL connectivity + RabbitMQ TCP reachability, configurable via `HealthChecks:CheckRabbitMq` and `HealthChecks:TimeoutSeconds`).
- **Metrics**: OpenTelemetry-compatible `System.Diagnostics.Metrics` emitted under meter `Chronoline` (`chronoline.events.ingested`, `chronoline.dispatch.attempts`, `chronoline.dispatch.duration`, `chronoline.dlq.actions`, `chronoline.retention.purged`) — observable via `dotnet-counters` or any OpenTelemetry exporter.
- **Retention cleanup**: opt-in background worker (`Retention:Enabled`, default `false`) that purges aged `Completed` and `Discarded` outbox rows and old dispatch attempt records in bounded batches (`Retention:BatchSize`). Timeline events (`ingestion."Events"`) and active/dead-letter (`Pending`, `Processing`, `Failed`) outbox rows are never purged.

## Configuration

`src/Chronoline.Host/appsettings.json` (override with environment variables
in real deployments; `appsettings.Development.json` relaxes auth and SSRF
for local development only):

- `ConnectionStrings:Chronoline` — PostgreSQL connection string
- `Database:AutoMigrate` — apply EF Core migrations on startup (default `true`;
  set to `false` if running migrations out-of-band in production)
- `Security:RequireAuthentication` — enforce API Key / OIDC auth (default `true` in `appsettings.json`)
- `Security:BootstrapApiKey` — optional initial `admin` API key seeded idempotently on startup
- `Security:DataProtectionKeysPath` — optional persistent directory for Data Protection keys
- `Security:Oidc:*` — `Enabled`, `Authority`, `ClientId`, `ClientSecret`, `Scopes`, `RequiredRole`, `RoleClaimType`, `RequireHttpsMetadata`
- `RabbitMq:*` — broker host, port, credentials, virtual host
- `Dispatch:*` — outbox poll interval, batch size, callback timeout,
  claim visibility timeout, max degree of parallelism per batch,
  `AllowPrivateCallbackAddresses`, optional stable instance id
- `Retention:*` — `Enabled` (default `false`), `CompletedOutboxRetentionDays`,
  `DiscardedOutboxRetentionDays`, `DispatchAttemptsRetentionDays`, `IntervalMinutes`, `BatchSize`
- `HealthChecks:*` — `CheckRabbitMq` (default `true`), `TimeoutSeconds` (default `3`)

### Database migrations

Each write module owns its schema and its own `__EFMigrationsHistory` table.
To add a new migration or generate an idempotent SQL script:

```bash
# Example for Ingestion (swap context/project for Configuration or Dispatch)
dotnet ef migrations add <Name> \
  --context IngestionDbContext \
  --project src/Chronoline.Modules.Ingestion \
  --startup-project src/Chronoline.Host \
  --output-dir Migrations

dotnet ef migrations script --idempotent \
  --context IngestionDbContext \
  --project src/Chronoline.Modules.Ingestion \
  --startup-project src/Chronoline.Host
```

If you have an older local database created before EF Core migrations were
introduced, recreate the local Postgres volume (`docker compose down -v && docker compose up -d`)
or baseline the `__EFMigrationsHistory` tables per schema.

## Tests

```bash
# Fast unit + HTTP API tests (no Docker required)
dotnet test tests/Chronoline.Tests

# Real PostgreSQL 17 integration tests via Testcontainers (requires Docker)
dotnet test tests/Chronoline.IntegrationTests

# Run everything
dotnet test
```

- `tests/Chronoline.Tests` covers retry classification/backoff, `ConfigurationService`,
  `CallbackExecutor`, `OutboxWorker` (parallel batching, retries, lost claims),
  `OpsService`, `TimelineService`, callback secret encryption/dispatch resolution,
  SSRF guards, hashed API keys, OIDC/scope policies, and end-to-end HTTP API
  authorization via `WebApplicationFactory<Program>`.
- `tests/Chronoline.IntegrationTests` boots a real PostgreSQL 17 container via
  Testcontainers to verify per-schema EF Core migrations, Ops/DLQ indexes,
  multi-instance `FOR UPDATE SKIP LOCKED` claiming, concurrent `Idempotency-Key`
  `23505` conflict recovery, and `ExecuteUpdateAsync` DLQ/API key updates.

## TODOs / known limitations

- **More brokers**: Kafka/SQS implementations behind `IMessageBroker`.
- **Payload transformation/templates** per destination: payloads are
  dispatched as received for now.

## License

AGPL-3.0 with dual commercial licensing — see [LICENSE](LICENSE) and
[LICENSING.md](LICENSING.md). Copyright (c) Jorge Hamilton Carboni.
