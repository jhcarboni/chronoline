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
- **Ops dashboard** (`/ops` in the admin, "Operações"): outbox counts by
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

| Method | Route | Description |
| --- | --- | --- |
| `POST` | `/api/events` | Register an event (optional `Idempotency-Key` header) |
| `GET` | `/api/timeline/{domain}/{externalId}` | Timeline with dispatch attempts |
| `GET` | `/api/events/{id}` | Single event with dispatch attempts |
| `GET/POST` | `/api/configuration/event-types` | List / create event types |
| `GET/DELETE` | `/api/configuration/event-types/{id}` | Get / delete an event type |
| `POST` | `/api/configuration/event-types/{id}/destinations` | Add a destination |
| `DELETE` | `/api/configuration/destinations/{id}` | Delete a destination |
| `GET` | `/api/ops/outbox/stats` | Outbox health (counts, oldest pending, throughput) |
| `GET` | `/api/ops/errors?take=&destination=&kind=` | Recent failed attempts |
| `GET` | `/api/ops/dead-letters` | Dead letters (retries exhausted) |
| `GET` | `/api/ops/dead-letters/{outboxId}` | Dead letter detail: payload + attempts |
| `POST` | `/api/ops/dead-letters/{outboxId}/requeue` | Requeue a dead letter (409 if not Failed) |
| `POST` | `/api/ops/dead-letters/{outboxId}/discard` | Discard a dead letter (409 if not Failed) |
| `GET` | `/health` | Health check |

## Configuration

`src/Chronoline.Host/appsettings.json` (override with environment variables
in real deployments):

- `ConnectionStrings:Chronoline` — PostgreSQL connection string
- `Database:AutoMigrate` — apply EF Core migrations on startup (default `true`;
  set to `false` if running migrations out-of-band in production)
- `RabbitMq:*` — broker host, port, credentials, virtual host
- `Dispatch:*` — outbox poll interval, batch size, callback timeout,
  claim visibility timeout, max degree of parallelism per batch, optional stable instance id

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
dotnet test
```

Unit tests cover retry classification/backoff, idempotent ingestion (including
concurrent unique-index conflict recovery), outbox queueing per destination,
claim ownership/stale-claim reclaim, dead-letter requeue/discard semantics, and
parallel outbox batch dispatch. The `SKIP LOCKED` claim SQL itself needs a real
PostgreSQL to exercise end-to-end (the in-memory provider uses a fallback path
with the same semantics).

## TODOs / known limitations

- **Authentication/authorization**: none yet — do not expose publicly.
  Planned: API keys for ingestion, admin login for Blazor.
- **More brokers**: Kafka/SQS implementations behind `IMessageBroker`.
- **Payload transformation/templates** per destination: payloads are
  dispatched as received for now.

## License

AGPL-3.0 with dual commercial licensing — see [LICENSE](LICENSE) and
[LICENSING.md](LICENSING.md). Copyright (c) Jorge Hamilton Carboni.
