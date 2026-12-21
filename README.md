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
| `Chronoline.Modules.Dispatch` | Outbox worker, broker publishing, HTTP callbacks, retry, attempt history | schema `dispatch` |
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

## Running locally

Prerequisites: .NET 10 SDK and Docker.

```bash
# 1. Infrastructure: PostgreSQL + RabbitMQ (management UI on :15672)
docker compose up -d

# 2. Run the host (API + Blazor admin)
dotnet run --project src/Chronoline.Host
```

Then open the URL printed in the console (default `http://localhost:5000`).
Schemas/tables are created automatically on first run (scaffold convenience —
see TODOs).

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
| `GET` | `/health` | Health check |

## Configuration

`src/Chronoline.Host/appsettings.json` (override with environment variables
in real deployments):

- `ConnectionStrings:Chronoline` — PostgreSQL connection string
- `RabbitMq:*` — broker host, port, credentials, virtual host
- `Dispatch:*` — outbox poll interval, batch size, callback timeout

## Tests

```bash
dotnet test
```

Unit tests cover retry classification/backoff, idempotent ingestion and
outbox queueing per destination.

## TODOs / known limitations

- **Authentication/authorization**: none yet — do not expose publicly.
  Planned: API keys for ingestion, admin login for Blazor.
- **EF Core migrations**: schema creation is automatic for the scaffold;
  switch to migrations before production.
- **Outbox claiming** is single-instance friendly; multi-instance deployment
  needs `FOR UPDATE SKIP LOCKED` claiming.
- **Dead-letter handling**: permanently failed dispatches are recorded;
  a requeue action in the admin UI is planned.
- **More brokers**: Kafka/SQS implementations behind `IMessageBroker`.
- **Payload transformation/templates** per destination: payloads are
  dispatched as received for now.

## License

AGPL-3.0 with dual commercial licensing — see [LICENSE](LICENSE) and
[LICENSING.md](LICENSING.md). Copyright (c) Jorge Hamilton Carboni.
