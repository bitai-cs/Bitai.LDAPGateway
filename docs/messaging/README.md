# Account events (RabbitMQ)

When an account is **created, disabled, has its password changed or is deleted**, the gateway publishes an event to RabbitMQ so
other services can react. Design and decisions: [`sdd/spec-20261202-rabbitmq/plan.md`](../../sdd/spec-20261202-rabbitmq/plan.md).

> **Status: Phase 1 (basic flow).** Implemented: intent record, durable outbox, publishing, circuit breaker, health, metrics.
> **Not yet implemented (Phase 2): the reconciler** and the lease heartbeat. Until then, if the process dies between the directory
> call and the confirmation, the directory change stays without its event (the intent remains `Pending` and is counted in
> `ldap_intents_orphaned`). See [Known gaps](#known-gaps).

## How it works

```
HTTP request
  -> 1. insert intent (PostgreSQL, status Pending)          fails -> 503, directory NOT called
  -> 2. directory call (LDAP)
  -> 3. one PostgreSQL transaction: intent -> Confirmed  +  event written to the Wolverine outbox
  -> 4. relay to RabbitMQ (immediately, and retried by Wolverine until the broker confirms)
```

- **At-least-once**, never exactly-once: a broker that accepts a message and loses the confirm makes the outbox send it again.
  **Consumers must deduplicate on `eventId`** (persistently, atomically with their own effect).
- An event means "the operation **completed successfully**", not "the state changed because of this request" (disabling an
  already disabled account still publishes `AccountDisabled`). Only successful operations publish; failures publish nothing.
- Events never carry a password. DN, sAMAccountName and `reason` are sensitive.
- If PostgreSQL is down, or the outbox backlog is over its limit, **mutations answer `503` with `Retry-After` before the directory
  is touched** (safe to retry). Reads and authentication are unaffected. `/health/ready` does not depend on PostgreSQL or RabbitMQ.
- If RabbitMQ is down, mutations keep working and events accumulate in PostgreSQL; they are delivered when the broker returns
  (also after a restart of the service).

## Contract

Exchange `bitai.ldapgateway.events` (durable **topic**). Routing key: `account.{profile}.{catalog}.{action}`, lower case,
segments limited to `[a-z0-9-_]`:

| Event | Action | Extra fields |
|---|---|---|
| `AccountCreated` | `created` | `samAccountName`, `distinguishedName` |
| `AccountDisabled` | `disabled` | `reason` (nullable) |
| `AccountPasswordChanged` | `password-changed` | `mustChangeAtNextLogon` |
| `AccountDeleted` | `deleted` | `distinguishedName` (last known; null when the request identified the account by sAMAccountName) |

Bind e.g. `account.corp.*.*`, `account.*.*.disabled` or `account.#`. Message: JSON (`application/json`, **camelCase**), persistent,
AMQP `type` = `bitai.ldapgateway.account.{created|disabled|password-changed|deleted}.v1`. Envelope fields, in every event:

`eventType`, `eventId` (dedup key, stable across re-sends), `schemaVersion` (int), `occurredOnUtc` (when the directory call returned),
`traceParent`, `origin` (`Direct`; `Reconciled` in Phase 2), `verified`, `publisher` (`Bitai.LDAPGateway`), `publisherInstance`
(diagnostics only), `correlationId`, `serverProfile`, `catalogType`, `identifierAttribute`, `identifier`.

Additive changes keep `schemaVersion`; incompatible ones increment it. Consumers must ignore unknown properties.
Routing keys are part of the contract. A profile id that cannot form a valid segment (for example one containing `.`) or two ids that
differ only by case make **the startup fail** when messaging is on.

Events that match no binding go to the alternate exchange `bitai.ldapgateway.events.unrouted` and its catch-all quorum queue of the
same name: alert when it is not empty.

## Configuration

`appsettings.json` has the defaults; secrets come from environment variables or a secret manager (never the repository).

| Key | Default | Notes |
|---|---|---|
| `RabbitMq:Enabled` | `false` | Honoured only in Development/Testing/Staging. **In Production messaging is always on** and the startup fails if the configuration is invalid. |
| `RabbitMq:HostName` / `Port` / `VirtualHost` | `localhost` / `5672` / `/` | |
| `RabbitMq:UserName` / `Password` | `guest` / *(none)* | Production requires a password. Use a user that can only publish (below). |
| `RabbitMq:UseTls` | `false` | Required in Production. |
| `RabbitMq:ExchangeName` | `bitai.ldapgateway.events` | The alternate exchange and catch-all queue are `<name>.unrouted`. |
| `RabbitMq:AutoProvision` | `false` | Development only: declares exchanges and the catch-all queue. Must be `false` in Production. |
| `MessageStore:ConnectionString` | *(none)* | Required when messaging is on. Dedicated least-privilege user. |
| `MessageStore:Schema` / `WolverineSchema` | `ldapgateway` / `wolverine` | Lower-case identifiers; must differ. |
| `MessageStore:ApplySchemaOnStartup` | `true` | `false` where the app user cannot run DDL: apply [`schema.sql`](schema.sql) first. |
| `MessageStore:IntentLease` | `00:01:00` | Time before an open intent counts as orphaned by the reconciler (Phase 2). |
| `MessageStore:CommandTimeoutSeconds` | `5` | PostgreSQL wait before a request answers 503. |
| `MessageStore:CircuitBreaker:*` | 250,000 rows / 500 MB / 60 min | See below. |
| `MessageStore:Health:*` | 10,000 rows, 5 min / 50,000 rows, 15 min | Degraded / unhealthy thresholds of `/health/messaging`. |
| `MessageStore:Durability:*` | `5000` / `1000` / `00:00:01` | Wolverine's defaults drain a backlog at about 19 events/s after a restart; these reach about 1,200 events/s. Do not lower them. |

Environment variables use `__`: `RabbitMq__Password`, `MessageStore__ConnectionString`.

## Broker setup (production)

The topology is declared by infrastructure as code, not by the gateway: see [`rabbitmq-definitions.json`](rabbitmq-definitions.json)
(exchange with `alternate-exchange`, catch-all quorum queue, binding, publish-only user). The gateway user needs
`configure ^$`, `write ^<exchange>$`, `read ^$` (verified by an integration test). Consumers own their queues, bindings and DLQs.
Use quorum queues, a clustered broker, TLS and a dedicated vhost.

## Health, metrics and alerts

`GET /health/messaging` (administrator scope; **not** part of `/health/ready`): `Healthy`, `Degraded` (200) or `Unhealthy` (503). Body:
counts and ages only, never account identifiers.

| Metric (meter `Bitai.LDAPGateway.Messaging`) | Meaning |
|---|---|
| `outbox_pending_messages`, `outbox_oldest_message_age` (s), `outbox_size_bytes`, `outbox_max_attempts` | Outbox backlog |
| `outbox_circuit_breaker_open` | `1` while mutations answer 503 because of the backlog |
| `ldap_intents_pending`, `ldap_intents_orphaned` | Open intents / open for more than 2 min after the lease |
| `ldap_intents_started` / `confirmed` / `failed`, `ldap_intent_confirm_failures` | Intent lifecycle |
| `ldap_operation_duration_seconds`, `ldap_intent_time_to_confirm_seconds` | Latency |
| `outbox_circuit_breaker_rejections`, `message_store_unavailable` | 503s by cause |
| `rabbitmq_publish_failures` | Immediate relay failed (the outbox keeps retrying) |

Register the meter with OpenTelemetry (`AddMeter("Bitai.LDAPGateway.Messaging")`) and Wolverine's (`AddMeter("Wolverine*")`).

| Alert | Condition | Goes to |
|---|---|---|
| Critical (page, 5 min ack) | PostgreSQL unreachable; `outbox_circuit_breaker_open = 1`; `outbox_oldest_message_age` > 15 min or `outbox_pending_messages` > 50,000; broker disconnected | platform/ops |
| Warning (ticket) | `outbox_oldest_message_age` > 5 min or rows > 10,000; `outbox_max_attempts` > 5; catch-all queue not empty; `ldap_intents_orphaned` > 0; `ldap_intent_confirm_failures` increasing | development team |

The thresholds are initial values from load measurements (100,000 events: persisted at about 1,400/s with the broker down, drained in
83 s after a restart); revisit them with real traffic.

**Circuit breaker.** Evaluated every `RefreshInterval` from a cached measurement (no query per request). It opens when rows >=
`MaxRows`, or the Outbox >= `MaxSizeMegabytes`, or the oldest message >= `MaxOldestAge`; it closes when all three are below
`RecoveryRatio` (50%) of their limit. The oldest age is derived from the creation time that Wolverine embeds in its envelope id (an
integration test fails if a Wolverine upgrade changes that; the age then becomes unknown and the other two limits still apply).

## Runbook (development team)

- **503 on mutations.** `/health/messaging` says which: PostgreSQL unreachable (platform/ops) or circuit breaker open. For the
  breaker, find out why the broker is not draining (connection, permissions, missing exchange: `rabbitmq_publish_failures`,
  Wolverine logs); it closes by itself below 50% of the limits.
- **Catch-all queue not empty.** A consumer binding is missing or wrong. Fix the binding, then re-publish the messages from the
  queue to `bitai.ldapgateway.events` with their original routing key (shovel or management UI).
- **Outbox not draining after the broker returned.** Wait about 15 s (Wolverine recovers persisted messages on a timer); a dead
  instance's messages are taken over by the others within about 1-2 minutes. If `outbox_max_attempts` keeps growing, check the
  broker user permissions and the exchange.
- **Restore PostgreSQL from backup (RPO 1 h, RTO 30 min).** Confirmed intents whose event was already sent are re-sent
  (same `eventId`, harmless); events confirmed after the restore point are lost. After the restore, compare the directory
  with the consumers (a directory sweep is planned in Phase 2).
- **Regenerate Wolverine code** after changing a handler's signature or middleware: `dotnet run --project src/Api -- codegen write`
  and commit `src/Api/Internal/Generated`. CI should run `scripts/check-generated-code.sh`.

## Known gaps

1. **No reconciler yet (Phase 2).** If the process dies after the directory call and before step 3, or PostgreSQL fails exactly
   then, the account changed but no event is published; the intent stays `Pending` (`ldap_intents_orphaned`,
   `ldap_intent_confirm_failures`). The request itself still answers success (the directory change happened).
2. **No lease heartbeat** (Phase 2, needed only by the reconciler).
3. Password orphans will be published unverified (`origin=Reconciled`, `verified=false`) by decision; see the plan.
4. `reason`, DN and sAMAccountName travel in clear text on the bus: restrict who may bind queues to the exchange.
