# Account events (RabbitMQ)

When an account is **created, disabled, has its password changed or is deleted**, the gateway publishes an event to RabbitMQ so
other services can react. Design and decisions: [`sdd/spec-20261202-rabbitmq/plan.md`](../../sdd/spec-20261202-rabbitmq/plan.md).

> **Status: Phase 3 (complete).** Consumers: read the [consumer guide](consumer-guide.md); the contract is published as
> [JSON Schema](schemas) and checked by tests against the real messages. Implemented: intent record, durable outbox, publishing, circuit breaker, health, metrics, lease
> heartbeat, previous-state snapshots and the **reconciler** that recovers the event of an operation whose outcome is unknown
> (process died between the directory call and the confirmation). See [Recovery](#recovery-the-reconciler) and
> [Known gaps](#known-gaps).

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

## Recovery: the reconciler

The directory and PostgreSQL cannot share a transaction, so a crash between the directory call and the confirmation leaves an
intent open (`Pending`). Every gateway instance runs a reconciler that picks such intents once they are **orphans**: the lease the
request held ran out (`MessageStore:IntentLease`, renewed every third of it by a heartbeat while the directory call runs) plus
`Reconciler:OrphanAge` (2 min). It claims a batch with `FOR UPDATE SKIP LOCKED` and a new lease token, so instances never work on
the same intent, and every later write is fenced by that token. Lease comparisons use the database clock.

It then looks at the directory (the same connector the requests use) and decides:

| Operation | Directory shows | Result |
|---|---|---|
| Create | account exists and `whenCreated` is not older than the intent (`CreateClockSkew`, 5 s) | published (`verified=true`), `occurredOnUtc` = `whenCreated` |
| Create | account is older than that, but within `CreateAmbiguousWindow` (5 min) | published as **ambiguous** (`verified=false`): it may be ours if the directory clock runs behind the database's |
| Create | account is older than the window | **abandoned, no event**: it was not created by this operation; review it |
| Create | account missing | abandoned |
| Disable | enabled before, disabled now | published (`verified=true`) |
| Disable | disabled now, but it may already have been | published as **ambiguous** (`verified=false`) |
| Disable | still enabled / account missing | abandoned |
| Delete | existed before, gone now | published (`verified=true`) |
| Delete | gone, prior existence unknown | published as **ambiguous** (`verified=false`) |
| Delete | still exists | abandoned |
| Password | *(not checked, owner decision)* | always published **unverified** (`origin=Reconciled`, `verified=false`) |
| any | directory does not answer | retried later with backoff (10 s doubling up to `MaxRetryDelay`) |

Recovered events keep the original `eventId` and carry `origin=Reconciled`; `occurredOnUtc` is the best evidence available (the account's
creation time) and otherwise the time of the recovery, so it is approximate. A spurious notice is considered cheaper than a lost one,
which is why ambiguous cases are published. The check is heuristic, not a causal proof: another actor producing the same observable
state cannot be told apart. The cache of the profile is invalidated **before** the recovered event is committed (the invalidation of the
original request died with it), so a consumer reacting to the event never reads a stale entry.

A request that was merely slow and finishes after the reconciler abandoned its intent still wins: the handler's first-hand evidence
moves the intent from `Abandoned` to `Confirmed` and publishes the event once.

The state of the account is recorded **before** a Disable or Delete (one best-effort directory read; if it fails or exceeds
`Reconciler:DirectoryTimeoutSeconds` the request goes ahead and the recovery is simply less conclusive). Create has no previous
state and passwords are never read.

Closed intents (`Confirmed`, `Failed`, `Abandoned`) are deleted `Reconciler:Retention` (7 days) after they were closed (an abandoned
intent counts from the reconciler's last attempt, not from its creation); `Pending` and `Processing` intents are never deleted.
If a confirmation ever finds its intent gone, the event cannot be published: it is logged as an error and counted in
`ldap_intents_missing_on_confirm` (alert on it; it needs a request that outlives the retention period).

## Contract

Machine-readable schemas (draft 2020-12, one per event): [`schemas/`](schemas). Every message the gateway sends is validated against them in the tests.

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
| `MessageStore:IntentLease` | `00:01:00` | Lease of the request on its intent; a heartbeat renews it every third of this time while the directory call runs. |
| `MessageStore:CommandTimeoutSeconds` | `5` | PostgreSQL wait before a request answers 503. |
| `MessageStore:CircuitBreaker:*` | 250,000 rows / 500 MB / 60 min | See below. |
| `MessageStore:Health:*` | 10,000 rows, 5 min / 50,000 rows, 15 min | Degraded / unhealthy thresholds of `/health/messaging`. |
| `MessageStore:Reconciler:Enabled` | `true` | Runs in every instance; exclusion is by lease. |
| `MessageStore:Reconciler:BatchSize` / `PollInterval` / `MaxIdleInterval` | `50` / `00:00:15` / `00:01:00` | Intents per cycle (oldest first); wait between cycles, growing up to the maximum while idle. |
| `MessageStore:Reconciler:CreateClockSkew` / `CreateAmbiguousWindow` | `00:00:05` / `00:05:00` | Clock difference tolerated between directory and database when deciding whether a Create made the account; beyond it and up to the window the event is published as ambiguous instead of lost. |
| `MessageStore:Reconciler:Lease` / `DirectoryTimeoutSeconds` | `00:00:30` / `10` | Lease held while checking the directory (must be longer than the timeout). |
| `MessageStore:Reconciler:OrphanAge` | `00:02:00` | Wait after a request's lease ended before the intent is reconciled. |
| `MessageStore:Reconciler:AlertAfterAttempts` / `MaxRetryDelay` | `10` / `00:15:00` | Attempts before `reconciler_attempts_exceeded` fires; longest backoff. |
| `MessageStore:Reconciler:Retention` / `RetentionInterval` | `7.00:00:00` / `01:00:00` | Age at which closed intents are deleted; how often the job runs. |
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
| `reconciler_picked_count`, `reconciler_cycle_duration_seconds` | Reconciler activity |
| `reconciler_confirmed` (tag `ambiguous`), `reconciler_abandoned` | Orphans published / closed without an event |
| `reconciler_retries`, `reconciler_attempts_exceeded`, `reconciler_errors` | Directory unreachable / attempt threshold reached (event) / unexpected failures |
| `ldap_intents_stuck` | **Gauge**: open intents tried at least `AlertAfterAttempts` times. Returns to 0 once they are recovered: alert on it, not on the counter |
| `ldap_intent_heartbeat_failures` | Lease renewals that failed (the directory call is never affected) |
| `ldap_intents_purged` | Closed intents deleted by retention |
| `ldap_cache_invalidation_failures` | The cache could not be invalidated after a successful mutation (the request still succeeds; reads may be stale until the TTL). Alert on `increase(...[15m]) > 0` |
| `ldap_intents_missing_on_confirm` | A completed directory change whose intent had been deleted: its event was lost. Alert |

Counters only ever grow: alert on their **increase over a window** (`increase(metric[15m]) > 0`), never on `> 0`, or the alert keeps firing
after the problem is solved. For "currently unresolved" conditions use the gauges (`ldap_intents_orphaned`, `ldap_intents_stuck`).

Register the meter with OpenTelemetry (`AddMeter("Bitai.LDAPGateway.Messaging")`) and Wolverine's (`AddMeter("Wolverine*")`).

| Alert | Condition | Goes to |
|---|---|---|
| Critical (page, 5 min ack) | PostgreSQL unreachable; `outbox_circuit_breaker_open = 1`; `outbox_oldest_message_age` > 15 min or `outbox_pending_messages` > 50,000; broker disconnected | platform/ops |
| Warning (ticket) | `outbox_oldest_message_age` > 5 min or rows > 10,000; `outbox_max_attempts` > 5; catch-all queue not empty; `ldap_intents_orphaned` > 0; `increase(ldap_intent_confirm_failures[15m]) > 0`; `increase(reconciler_abandoned[1h]) > 0` (a person must review it); `ldap_intents_stuck` > 0; `increase(reconciler_errors[15m]) > 0` | development team |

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
  with the consumers. The automatic re-enqueue and directory sweep are **not implemented yet** (see `BACKLOG.md`, B-03): until then
  this comparison is manual.
- **Intent abandoned (`reconciler_abandoned`).** The log names the operation, profile and reason (`Review it`). Typical cases: a Create
  whose account already existed (somebody else created it: no event is correct), or an operation whose directory change did not happen
  (nothing to do). If the directory change did happen and an event is needed, publish it by hand from the intent row
  (`ldap_operation_intent.event_id` keeps the id consumers deduplicate on).
- **Intents stuck in `Processing` / `reconciler_attempts_exceeded`.** The directory does not answer the reconciler's check: fix the
  connectivity of the profile; the intent is retried with backoff (up to `MaxRetryDelay`) and recovered by itself afterwards.
- **Regenerate Wolverine code** after changing a handler's signature or middleware: `dotnet run --project src/Api -- codegen write`
  and commit `src/Api/Internal/Generated`. CI should run `scripts/check-generated-code.sh`.

## Known gaps

1. **Recovery takes minutes, not milliseconds.** An orphaned operation is published after `IntentLease` + `OrphanAge` (about 3 minutes)
   plus the reconciler cycle; its event can arrive long after the change.
2. **Reconciliation is heuristic** (see the table above); ambiguous recoveries are flagged with `verified=false`. A concurrent actor
   producing the same state cannot be told apart. The attribute formats (`userAccountControl`, `whenCreated`) were checked against the Samba AD
   test server only; repeat the check on Microsoft AD before relying on it in production.
3. Password orphans are published unverified (`origin=Reconciled`, `verified=false`) by decision.
4. `reason`, DN and sAMAccountName travel in clear text on the bus: restrict who may bind queues to the exchange.
