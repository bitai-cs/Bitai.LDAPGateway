# Plan (v5): RabbitMQ account-event notifications for Bitai.LDAPGateway

v5 applies `temp/observaciones_3_plan.md`: routing key with profile and catalog, `LdapCompletedUtc`, heartbeat spec, proactive
circuit breaker, batch reconciler, trace context, logging/metrics, RPO/RTO, spike ordering. Sized for **~3 gateway instances**.

History: v1 initial; v2 architecture review (outbox in scope, typed events, gateway-owned exchange); v3 applies
`temp/observaciones_plan.md` (lease-based reconciler, event snapshot, two-phase delivery, consistency fixes, docs/ops); v4 applies
`temp/observaciones_2_plan.md` (lease fencing + first-hand-evidence precedence, `whenCreated` and `pwdLastSet` rules, ambiguity
policy, retention per status, capacity thresholds, event semantics, earlier resilience tests).

## 1. Goal

Notify other services, through RabbitMQ, when one of these actions **succeeds**:

| Action | Handler / operation name | Event | Routing key |
|---|---|---|---|
| Create account | `CreateMsAdUserCommandHandler` / `CreateMsAdUser` | `AccountCreated` | `account.{profile}.{catalog}.created` |
| Disable account | `DisableMsAdUserCommandHandler` / `DisableMsAdUser` | `AccountDisabled` | `account.{profile}.{catalog}.disabled` |
| Change account password | `SetMsAdUserPasswordCommandHandler` / `SetMsAdUserPassword` | `AccountPasswordChanged` | `account.{profile}.{catalog}.password-changed` |
| Delete account | `DeleteMsAdUserCommandHandler` / `DeleteMsAdUser` | `AccountDeleted` | `account.{profile}.{catalog}.deleted` |

Requirement: **end-to-end persistence** — an event for a successful LDAP change must survive an outage of this service, of the broker,
or of both, and be delivered **at-least-once** (never advertised as exactly-once).

Out of scope: inbound commands from the broker (§10); HTTP idempotency keys and strict per-account ordering (§11, deferred).

## 2. Current state (verified)

- .NET 10, Clean Architecture, Wolverine 6.44.0 (Api, Application, Infrastructure reference `WolverineFx`).
- `LdapHandlerBase.PublishCompletedAsync` raises a generic `OperationCompletedDomainEvent` (operation, profile, catalog, success, free
  text message, time) **after** the LDAP call. It has **no account identifier**.
- `WolverineDomainEventPublisher` maps it to `OperationCompletedNotification` and calls `IMessageBus.InvokeAsync` (in-process only).
  `OperationCompletedNotificationHandler` only logs.
- Gateway is stateless today: no database, no outbox (README). Redis is used for FusionCache only (no Wolverine involvement).
- Wolverine handlers are pre-generated and committed (`TypeLoadMode.Static`, `AssertAllPreGeneratedTypesExist`).
- `/health/ready` filters on tag `ready`; `/health/live` never depends on dependencies.

## 3. ADR: message store, intent record and reconciler

### 3.1 Problem and decision

Dual write: LDAP mutation, then publish. Broker down or crash between the two = account changed, event lost. Durable queues do not
help (message never reached the broker); Wolverine's default sender buffer is in-memory.

| | Option | Persistence | Cost |
|---|---|---|---|
| A | Wolverine durable outbox in PostgreSQL | Survives service and broker outages | Gateway stops being stateless |
| B | `SendInline()` + publisher confirms, no DB | Only while service is up | None |
| C | Raw client publish | Worse than B | — |

**Decision (approved): A, PostgreSQL** (`WolverineFx.Postgresql`). Shared store required for multi-instance (node agents / outbox
recovery). **Residual window decision (approved): intent-record approach.**

**Backup/restore (RPO/RTO):** losing PostgreSQL loses intents and the Outbox; a restore can bring back an intent `Confirmed` whose
Outbox row was already drained (duplicate, harmless: same `EventId`) or, worse, lose a confirmed-but-undrained event. ADR must set
RPO/RTO, PostgreSQL HA/replication (synchronous replica for the message store recommended) and a post-restore procedure: reconcile
`Confirmed` intents without a matching sent message and re-enqueue by `EventId`.

**Approved targets: RPO 1 hour, RTO 30 minutes (PostgreSQL message store).** Consequences:
- RTO 30 min: during a PostgreSQL outage mutations return 503 (reads/auth keep working); the 30 min is the accepted mutation
  downtime budget.
- RPO 1 h is weaker than the "no lost event" goal for a *disaster* (restore from backup): up to 1 h of intents/Outbox rows can be
  lost while the LDAP changes remain. Mitigations: (1) PostgreSQL HA with a **synchronous replica** so a node failure loses nothing
  (RPO ~0 in the common case; the 1 h applies only to site/backup restore); (2) continuous WAL archiving/PITR so the restore point
  is as recent as possible; (3) a **post-restore directory sweep**: scan AD for changes since the restore point (`whenChanged` /
  `uSNChanged`, limited to the 4 operations' observable effects) and emit `Origin=Reconciled` events for them; some effects (e.g. a
  password change) cannot be proven from the directory and are documented as possibly missed in that disaster case.
- Post-restore procedure (runbook): reconcile `Confirmed` intents without a sent message and re-enqueue by `EventId`, then run the
  directory sweep; duplicates are harmless (same `EventId`, consumer dedup).

Responsibilities (kept independent, no unification): LDAP = source of truth; PostgreSQL = intents + pending messages; RabbitMQ =
distribution; Redis/FusionCache = cache + invalidation.

### 3.2 `ldap_operation_intent` (PostgreSQL)

```text
EventId            uuid PK     (also the integration event id)
OperationId        uuid null   (reserved, additive; see §11)
Operation          text        CreateMsAdUser | DisableMsAdUser | SetMsAdUserPassword | DeleteMsAdUser
Profile, Catalog, IdentifierAttribute, Identifier
PreviousState      jsonb       (see 3.4)
ExpectedState      jsonb
EventPayload       jsonb       full snapshot needed to build the integration event; NEVER the password or LDAP secrets
Status             Pending | Processing | Confirmed | Failed | Abandoned
Ambiguous          bool        set when the result was attributed heuristically (see 3.4)
CreatedUtc, ConfirmedUtc
LdapCompletedUtc   timestamptz null  set by the handler when the LDAP call returns (source of `OccurredOnUtc`); null if reconciled
LeaseToken         uuid/long   new value on every lease acquisition (fencing token)
LeaseOwner         text        instance + actor (handler | reconciler)
LeaseUntilUtc, AttemptCount, LastAttemptUtc
```

### 3.3 Flow

1. Insert intent `Pending` with a new `LeaseToken`, `LeaseOwner=handler`, `LeaseUntilUtc = now + LDAP operation timeout + margin`.
   The LDAP call runs under a `CancellationToken` bound to the LDAP timeout, which MUST be lower than the lease.
2. LDAP call. The handler records `LdapCompletedUtc` the moment the call returns. While the call runs a **heartbeat** renews the
   lease: interval = lease / 3 (e.g. lease 90 s -> every 30 s), a timer task scoped to the call and stopped when it ends. The
   heartbeat is **best-effort**: a failure (PostgreSQL slow/unavailable) logs a warning and NEVER cancels or blocks the LDAP call;
   if the lease expires anyway, the precedence rule below applies. The lease must be sized from the maximum LDAP timeout (measured
   in the spike; if LDAP can take minutes, lease and heartbeat scale accordingly). Dedicated integration test (§13).
3. Success -> in ONE PostgreSQL transaction: `UPDATE intent SET Status='Confirmed' ... WHERE EventId=@id AND LeaseToken=@token` (or,
   by the precedence rule below, from `Processing`/`Abandoned`) and enqueue the event (built from `EventPayload`) in the Wolverine
   outbox. If the intent is already `Confirmed` (reconciler won), do not enqueue again (same `EventId`).
   **Precedence rule (first-hand evidence beats heuristics):** the handler knows first-hand that LDAP succeeded, so it may move the
   intent to `Confirmed` from `Pending`, `Processing` **or `Abandoned`** (clearing `Ambiguous`). A reconciler `Abandoned`/`Ambiguous`
   decision is never final against a handler that completes later. The reconciler's own transitions are always fenced by `LeaseToken`.
   An in-flight LDAP call cannot be cancelled from outside; the lease is only a coordination mechanism, expiry never proves that the
   original operation finished.
4. Failure (Result failure or exception) -> `Failed`, no event.
5. If the intent insert fails (PostgreSQL down) the LDAP call is NOT executed; request fails with an explicit 503 (§8).

### 3.4 Previous-state snapshot (recorded before the LDAP call)

| Operation | `PreviousState` | Reconciler check |
|---|---|---|
| Create | none (no extra read; LDAP already rejects an existing account) | account exists AND its `whenCreated` >= intent `CreatedUtc`. If the account exists but `whenCreated` < `CreatedUtc` it was not created by this operation -> `Abandoned` + alert, **no event** |
| Disable | `userAccountControl` | ACCOUNTDISABLE set and previous value was not disabled; if it was already disabled -> ambiguous |
| Password | `pwdLastSet` (see table below) | see table below |
| Delete | last known DistinguishedName/sAMAccountName | account absent (previous existence known from the snapshot); otherwise ambiguous |

`pwdLastSet` semantics (AD): `0` = user must change password at next logon; `-1` on write = "set to now". It is NOT a monotonically
increasing counter.

| `MustChangeAtNextLogon` | Previous | Reconciler check | Result |
|---|---|---|---|
| true | != 0 | current == 0 | confirm (heuristic) |
| true | == 0 | current == 0 | ambiguous |
| false | any | FILETIME(current) >= `CreatedUtc` and current != previous | confirm (heuristic) |
| false | any | otherwise | not observed -> `Abandoned` (handler can still override, see 3.3) |

The spike must verify against real AD how the connector writes the password and `pwdLastSet` (one step or two non-atomic steps).

**Ambiguity policy (approved):** ambiguous but plausible cases (Disable already disabled, Password with previous 0/expected 0, Delete
with unknown prior existence) are **published** with the envelope field `Origin=Reconciled` (normal path: `Origin=Direct`), the intent
gets `Ambiguous=true`, and a metric + structured log are emitted. Rationale: for security-relevant changes a spurious notification is
cheaper than a lost one, and consumers only need the resulting state. The Create case where attribution is refuted (`whenCreated`
older than the intent) is **not published**: `Abandoned` + alert for manual review.

**Documented limitation:** reconciliation is heuristic, not a causal proof (concurrent actors on the same account can produce the
same observable state). LDAP offers no distributed transaction with PostgreSQL.

### 3.5 Reconciler (phase 2)

- Picks intents with `Status IN (Pending, Processing)` and `LeaseUntilUtc < now`, using `FOR UPDATE SKIP LOCKED` or a conditional
  `UPDATE ... WHERE Status=... AND LeaseUntilUtc < now`, setting a new `LeaseToken`, `LeaseOwner=reconciler`, a short lease and
  `Status='Processing'`. Every later write of the reconciler checks its `LeaseToken` (fencing). One reconciler owns an intent at a
  time; expired leases are recoverable; age alone is never the exclusion mechanism. Lease expiry is not proof that the original
  operation ended: rely on the precedence rule of 3.3 for late handlers.
- Verifies the directory per §3.4 -> confirm + enqueue event from `EventPayload` (same transaction as 3.3.3), or `Abandoned`.
- Scale (~3 instances): every instance runs the reconciler; exclusion is by lease/`SKIP LOCKED`, not by leader election. Each cycle
  takes a **batch** of N intents (configurable) ordered by `CreatedUtc ASC`; idle backoff when nothing is eligible. Metrics:
  `reconciler_cycle_duration`, `reconciler_picked_count`, `reconciler_idle`.
- `OccurredOnUtc` of a reconciled event is the best available evidence (`whenCreated`, `whenChanged`, `pwdLastSet`) and otherwise
  the reconciliation time; `Origin=Reconciled` tells consumers it is approximate.
- Directory unreachable -> release lease, `AttemptCount++`, retry with backoff; alert past a max attempts value.
- Confirmed orphans also call `DirectoryCache.InvalidateProfileAsync` (the original invalidation died with the crash).
- Orphan threshold: 2 minutes after lease expiry reference (approved value 2 min applies to the lease/orphan age).
- **Retention (approved, v6: uniform 7 days), independent of Outbox retention:** `Confirmed`, `Failed`, `Abandoned` and
  `Ambiguous` -> **7 days**. `Pending`/`Processing` are never purged. Purge only after the event is in the Outbox
  (guaranteed for `Confirmed`: same transaction) and requires no open alert. The Outbox keeps its own Wolverine-managed retention.
- Duplicate events from reconciliation reuse the same `EventId`; consumers dedupe.

## 4. Message contract

Four typed integration events (Infrastructure, `Messaging/Events`; no Wolverine reference in Domain), mapped explicitly from four new
domain events. Published **only on success**. Consumers need to know only the public contract (published as JSON Schema/document;
a separate `Contracts` package is optional).

**Event semantics:** an event means "the operation completed successfully", NOT "the account state changed because of this request".
A Disable on an already-disabled account still publishes `AccountDisabled`. Consumers must not infer a causal transition.
`OccurredOnUtc` is the LDAP completion time (`LdapCompletedUtc`, not publish time, not reconciler time, not receive time); for
`Origin=Reconciled` it is an approximation (§3.5). Re-sent events keep the same `EventId`.

Envelope (all events): `EventType`, `EventId` (GUID, dedup key), `SchemaVersion` (**int**: 1, 2, 3...), `OccurredOnUtc` (LDAP completion time), `TraceParent` (W3C Trace Context, propagated from
the HTTP request; check what Wolverine already propagates in headers), `Origin`
(`Direct` | `Reconciled`), `Publisher` (constant `Bitai.LDAPGateway`; identifies the publishing service, stable across versions and
environments), `PublisherInstance` (instance identity: host/pod name + process id or startup GUID; diagnostics only, never used
for routing or dedup), `CorrelationId`, `ServerProfile`, `CatalogType`, `IdentifierAttribute`, `Identifier`. Contract is independent of
the Wolverine envelope (Wolverine headers may duplicate some of it).

Specific fields:
- `AccountCreated`: `SamAccountName`, `DistinguishedName` (approved; nothing else).
- `AccountDisabled`: `Reason` (nullable, max length enforced).
- `AccountPasswordChanged`: `MustChangeAtNextLogon`. **Never the password**; no free-text `Message`.
- `AccountDeleted`: identifier fields + last known `DistinguishedName`.
- `SamAccountName`/`DistinguishedName` also in the envelope of the other events when known.

Versioning policy: additive, compatible changes keep `SchemaVersion`; incompatible changes increment it (and publish both during
migration); consumers must ignore unknown properties and define behaviour for an unknown version (park in their DLQ, alert).

Rules: `ToString()` must not leak secrets (pattern in `SetMsAdUserPasswordCommand`); do not log payloads indiscriminately; `Reason`,
DN and sAMAccountName are treated as sensitive.

Proposed layout:
```text
Domain/Events/            AccountCreated|Disabled|PasswordChanged|DeletedDomainEvent.cs
Application/Common/Interfaces/IDomainEventPublisher.cs (existing)
Infrastructure/Messaging/Events/       *IntegrationEvent.cs
Infrastructure/Messaging/Mappers/      AccountIntegrationEventMapper.cs
Infrastructure/Messaging/Publishers/   WolverineDomainEventPublisher.cs (moved/extended)
Infrastructure/Messaging/Intents/      intent store, lease, reconciler
```

## 5. Topology and routing

- Gateway owns **one durable topic exchange** `bitai.ldapgateway.events`. **Routing key (approved):**
  `account.{profile}.{catalog}.{action}`, e.g. `account.corp.users.created`; the body still carries profile and catalog (source of
  truth). Consumers bind e.g. `account.corp.*.*`, `account.*.*.disabled` or `account.#`.
  - Because `.` is the topic word separator and keys are limited to 255 bytes, the key segments are **normalized**: lowercase,
    only `[a-z0-9-_]`. `LdapServerProfilesValidator` gets a rule so a profile name that cannot form a valid segment fails at startup
    (no silent escaping/collisions). `catalog` is the `CatalogType` enum name lowercased.
  - Routing keys are part of the public contract: changing them is a breaking change (versioned like the schema).
  - To verify in the spike: per-message routing key with Wolverine (topic routing / per-message topic API) while keeping outbox +
    publisher confirms.
- **Consumers own their queues, bindings and DLQs.** Gateway declares no consumer queues.
- Alternate exchange `bitai.ldapgateway.events.unrouted` -> durable catch-all queue. Lifecycle: cluster availability = platform/ops; queue content, alerts and replay runbook = development team (see §8 ownership); message TTL/
  retention defined; alert on any message; runbook to replay after fixing a binding.
- Broker: quorum queues, persistent delivery, clustered in production, TLS, dedicated vhost.
- Permissions: gateway user may only publish (write) to its exchange; in production the topology is declared by infrastructure/IaC,
  not by the gateway (auto-provision only in Development).
- Unrouted alerting: no internal consumer in the gateway (it does not consume its own events); alert on the catch-all queue depth
  from broker monitoring.
- Consumer guidance (separate doc, **mandatory for every consumer**, not gateway code; persistent dedup is required, not optional): quorum + durable queues, DLX, retry policy, prefetch limits, manual acks,
  persistent dedup table with unique `(ConsumerName, EventId)` inserted atomically with the business effect (check-then-process is
  not enough), tolerate duplicates and out-of-order events.

## 6. Delivery guarantees (document in ADR/README)

| Mechanism | Guarantees |
|---|---|
| PostgreSQL outbox | Local persistence of the pending message |
| Publisher confirm | Broker accepted the message (not that it reached a given queue, not that anyone processed it) |
| Durable exchange / queue | Persistence of definitions |
| Persistent message | Request to persist on broker |
| Alternate exchange | Unroutable messages are retained, not dropped |
| Consumer ack | Consumer processed it |

**The system offers at-least-once delivery, not exactly-once**: a broker may accept a message and the confirm be lost; the outbox then
re-sends it. Wolverine: `UseDurableOutbox()` on the endpoint, `IMessageBus.PublishAsync` with explicit
`PublishMessage<T>().ToRabbitExchange(...)` (`InvokeAsync` is in-process only).

## 7. Cache interaction

No conflict: FusionCache/Redis does not use Wolverine messaging; independent failure domains (do not use RabbitMQ for cache
invalidation, nor Redis for pending events).
- `DirectoryCache.InvalidateProfileAsync` already swallows and logs failures (`DirectoryCache.cs:165-181`): a Redis/backplane failure
  after a successful LDAP call never changes the HTTP response and never blocks the event. Failed invalidations are NOT retried
  durably (best-effort, bounded by TTL, as documented in the README); add a counter `ldap_cache_invalidation_failures` (today only a
  log) and a regression test. Crash cases are covered by the reconciler (below).
- Handlers invalidate the cache **before** the event is enqueued (keep the order).
- Other instances can serve stale L1 for up to ~60 s: this is part of the service's operational contract. A consumer reacting to an
  event may read stale data from the gateway; use the event payload, and do not base security decisions (is the account enabled?) on
  a cache with eventual consistency.
- Reconciler invalidates the profile cache for confirmed orphans (§3.5).

## 8. Health and availability

- `/health/live`: process only (unchanged). `/health/ready`: unchanged and **not** dependent on PostgreSQL or RabbitMQ (reads/auth
  keep working when mutations cannot).
- New `/health/messaging` (not `ready`-tagged, informational/degraded): RabbitMQ connectivity, outbox backlog, oldest-message age,
  pending/orphan intents, PostgreSQL reachability. Restricted output; not anonymous detail.
- Behaviour: PostgreSQL down -> mutations return explicit 503 (map in `ExceptionHandlingMiddleware`), nothing is sent to LDAP; broker
  down -> events accumulate in PostgreSQL; LDAP down -> as today.
- Toggle: `RabbitMq:Enabled` exists only for Development/Testing/Staging. It is not evaluated in Production: startup requires a
  valid RabbitMQ and message-store configuration and fails fast otherwise.
- Capacity (thresholds defined in the ADR, values per environment): a broker outage never blocks LDAP mutations while PostgreSQL
  accepts rows. Defined limits and alerts for Outbox row count/age, PostgreSQL disk, max message size, broker disk alarm; runbook
  for recovery after prolonged outage (drain rate, replay). If PostgreSQL reaches its operational limit, mutations fail with 503
  (nothing is sent to LDAP) rather than risk unrecorded changes.
- **Proactive circuit breaker:** if the Outbox exceeds a configurable row count, size or oldest-message age (values from the spike
  drain measurements), mutations are rejected with 503 **before** the intent insert and before LDAP; reads/auth unaffected. The state
  is exposed in `/health/messaging` and a metric, and recovers automatically (with hysteresis) once the backlog drains.
- **Ownership and support (approved):**
  - platform/ops (internal infrastructure team, 24/7 on-call, 5-minute acknowledge for critical incidents raised by our monitoring)
    owns RabbitMQ and PostgreSQL cluster availability and their infrastructure runbooks (nodes, memory, disk).
  - The development team owns the application runbooks, Dead Letter Queue handling and message reprocessing procedures: intent/
    reconciler/Outbox/circuit-breaker runbook, the catch-all (unrouted) queue and its replay, post-restore procedure (§3.1), and the
    gateway's own dead-lettered messages. DLQs of **consumer** queues belong to each consumer's team (they own their queues, §5);
    this team provides the reprocessing guidance for the events it publishes.
  - Critical alerts (must page platform/ops via the monitoring system, 5-min ack): PostgreSQL unavailable, broker disconnected for
    > threshold, Outbox oldest age over threshold, circuit breaker open, disk alarms. Alerts for the development team (ticket/
    on-call per its own rota): catch-all queue not empty, Abandoned/Ambiguous intents, reconciliation attempts exhausted, lease
    expirations spike, cache invalidation failures.
- Sizing (~3 instances): size the PostgreSQL connection pool for 3 instances x (handlers + heartbeat + reconciler + Wolverine
  relay/node agent); Wolverine node agents/leader election run on the shared store; lease/heartbeat parameters are validated with 3
  concurrent instances in the integration tests.
- Security checklist additions: dedicated least-privilege PostgreSQL user (intent + Wolverine tables only), protected backups of
  PostgreSQL and RabbitMQ, RabbitMQ Management UI restricted, secrets in a secret manager, TLS certificate validation, account
  identifiers (DN, sAMAccountName, Reason) redacted in logs/traces and never used as metric labels.

## 9. Observability

Wolverine metrics/traces as base, plus custom `System.Diagnostics.Metrics`:
`ldap_intents_pending`, `ldap_intents_orphaned`, `ldap_intents_reconciliation_failures`, `ldap_event_reconciliation_duration`,
`outbox_pending_messages`, `outbox_oldest_message_age` (key one; confirm source table/column in the spike),
`rabbitmq_publish_failures`, `ldap_intent_lease_expirations`, `ldap_intent_ambiguous_total`, `ldap_cache_invalidation_failures`,
`rabbitmq_publish_confirm_duration` (if exposed by Wolverine). Publish failures are tagged by class (connection, auth, missing
exchange, unroutable) but retries stay Wolverine's. No account identifiers as labels. Also: `ldap_operation_duration_seconds` (histogram per operation),
`ldap_intent_time_to_confirm_seconds` (CreatedUtc -> ConfirmedUtc), reconciler metrics (§3.5), `outbox_circuit_breaker_open`.
Structured log fields (always): `Operation`, `IdentifierAttribute`, `EventId`, `Status`, `LeaseToken`, `Origin`, `CorrelationId`.
The account `Identifier` is logged only as a short stable hash, never raw nor truncated (DN, sAMAccountName and Reason stay
redacted); payloads are never logged. `rabbitmq_unrouted_messages` is monitored on the broker (catch-all queue depth), not in the app.
Alerts: intent pending too long, outbox oldest age over threshold, PostgreSQL unavailable, broker disconnected, catch-all queue
non-empty, reconciliation attempts exhausted. Correlation id propagated from the HTTP request.

## 10. Deferred: inbound consumption

"Remote create-account" over the broker is a different feature (passwords on the wire, message authorization, non-idempotent LDAP
creates, reply handling). Separate plan. This service does not consume its own events.

## 11. Deferred (with rationale)

- **HTTP idempotency key (`OperationId`)**: a retried create fails in LDAP ("already exists"), so no duplicate event; disable/password/
  delete are state-idempotent and consumers dedupe. Adding it would extend the API scope. The column/field is reserved (additive).
- **`AccountEventSequence`**: a sequence assigned at intent time reflects intent order, not LDAP execution order, so it would promise
  an ordering that does not hold. Events are state-change notices with `OccurredOnUtc`; consumers must tolerate disorder. Revisit if
  a consumer proves the need (would also require per-account serialization).

## 12. Implementation steps and phases

**Phase 0 (P0) – design and spike**
1. ADR (this §3, §6) + PostgreSQL design: intent table, Wolverine tables, migrations, sizing, backup, HA, README "stateless" wording.
2. Spike on Wolverine 6.44.0: exact package name (`WolverineFx.RabbitMQ`), `UseRabbitMq`, `PublishMessage().ToRabbitExchange`,
   publisher confirms, `UseDurableOutbox`, alternate exchange, `PersistMessagesWithPostgresql`, and **enlisting the intent update
   and outbox insert in the same PostgreSQL transaction** (manual Npgsql vs thin EF Core context) – with a real rollback test.

**Spike order and gating (Phase 0)**
- Blocking for Phase 1 design: **(S1)** shared transaction intent + Outbox with rollback/kill test, together with the exact
  Wolverine 6.44.0 API names (package, `UseRabbitMq`, per-message routing key, `UseDurableOutbox`, `PersistMessagesWithPostgresql`,
  publisher confirms, alternate exchange; record every confirmed API); **(S2)** real password change with the
  `Bitai.LDAPHelper.LdapAdapters.Novell` adapter reading `pwdLastSet` before/after (atomic or two steps; if not atomic document the
  limitation or add a `PasswordChangeIsAtomic` capability flag and adjust §3.4).
- May run in parallel with Phase 1 (they tune parameters, not structure): **(S3)** heartbeat with simulated slow LDAP (25/60/120 s)
  and slow PostgreSQL, under 3 instances; **(S4)** Outbox drain throughput with ~100k messages, query impact, circuit-breaker
  thresholds, and the table/column behind `outbox_oldest_message_age`.
- Results are written back into this plan/ADR before the dependent step is implemented.
- **(S2b) Is reconciling `AccountPasswordChanged` worth it? Validate aggressively, with a go/no-go gate.** Password has the weakest
  evidence of the four operations (`pwdLastSet` is not a counter, may be written in two steps, can be changed by other actors, and
  `MustChangeAtNextLogon` writes 0) and the previous-state read adds an LDAP round trip to every password change. Against real AD
  with the Novell adapter, run a scenario matrix: normal change; change with `MustChange=true`; previous `pwdLastSet=0`; change by
  another actor inside the window; two changes in a row; clock skew between gateway and DC (FILETIME vs `CreatedUtc`); replication
  delay across DCs; crash simulated after LDAP before confirm. Measure false-positive and false-negative rate of the §3.4 rule.
  - **Go** (keep §3.4 password rule + previous-state read) only if the rule discriminates correctly in the matrix and the extra read
    cost is acceptable.
  - **No-go (recommended default if the matrix shows ambiguity or non-atomic writes):** do not verify. An orphan password intent is
    published as `AccountPasswordChanged` with `Origin=Reconciled` and `Verified=false` (at-least-once bias: a spurious "password
    changed" notice is cheap, consumers just re-sync/force re-auth), the previous-state read is dropped, and the handler path gets
    simpler and faster. Alternative (not recommended): `Abandoned` + alert, which loses real events.
  - The decision and measurements are recorded in the ADR; the same exercise is repeated more lightly for Disable (`userAccountControl`).

**Phase 1 (P1) – basic flow, no reconciler**
3. Domain: four domain events; handlers publish them; Application unit tests.
4. Infrastructure: integration events + mapper, `RabbitMqOptions` / message-store options (validated), intent store (with lease
   columns already present), publisher mapping.
5. Api: `UseWolverine` wiring (transport, exchange, outbox, toggle), config files, env var docs; 503 mapping.
6. Topology (exchange, alternate exchange, catch-all queue, permissions), codegen regeneration (`codegen write`, CI drift check).
7. Health `/health/messaging`, metrics, alerts.
   Flow validated: HTTP -> intent -> LDAP -> confirm + outbox -> relay -> RabbitMQ.
   Basic resilience tests ship in this phase (not later): broker unavailable, service restart with pending outbox, duplicate
   delivery / lost publisher confirm, delayed publication, PostgreSQL down before LDAP.

**Phase 2 (P1/P2) – recovery**
8. Previous-state snapshots + new connector read methods (exists / userAccountControl / pwdLastSet).
9. Reconciler with leases, retries, cache invalidation, retention job (7 days).

**Phase 3 (P2) – validation and docs**
10. Integration tests, README/ADR/runbook, consumer guide, JSON Schema of the contract.

## 13. Tests

| Area | Impact |
|---|---|
| Domain.UnitTests | Four new events (plain records) |
| Application.UnitTests | **Changed:** handlers publish the right event with identifier, only on success; intent lifecycle on failure |
| Infrastructure.UnitTests | Options validation, mapper, no-secret `ToString`, contract serialization snapshot, lease/conditional-update logic |
| Api.FunctionalTests | Transports disabled in host (`DisableAllExternalWolverineTransports`), tracked-session publish assertions, 503 on PostgreSQL failure |
| Integration (Testcontainers RabbitMQ + PostgreSQL) | Rollback proves intent+outbox atomicity; broker unavailable then restored: persisted outbox messages are eventually delivered, duplicates allowed; restart with pending outbox; crash between LDAP and confirm -> reconciler recovers; concurrent reconcilers (and slow handler) never double-confirm; unrouted event lands in catch-all queue; lease expires while LDAP still runs (reconciler abandons, handler later overrides with first-hand evidence, event published once); Create with account older than intent -> `Abandoned`, no event; password with `MustChangeAtNextLogon=true` (`pwdLastSet=0`) and with previous 0 (ambiguous, `Origin=Reconciled`); Redis/invalidator throwing after LDAP success -> HTTP success + counter; retention never purges `Pending`/`Processing` nor 7-day statuses early; Outbox growth during long broker outage raises alerts |

Additional v5 tests: heartbeat keeps the lease alive for LDAP of 25/60/120 s and never cancels/blocks LDAP when PostgreSQL is slow
or down; 3 gateway instances + reconcilers concurrently (no double confirm, batch ordering oldest first); circuit breaker opens at
the threshold (503 before LDAP) and closes after drain; `OccurredOnUtc` equals `LdapCompletedUtc` for direct events and is flagged
approximate for reconciled ones; routing key normalization and startup failure for profile names that cannot form a valid segment;
`TraceParent` propagated end to end; restore-from-backup procedure re-enqueues confirmed-but-undrained events.

## 14. Decisions log

- Wolverine RabbitMQ transport in Infrastructure/composition root: **decided**.
- Dedicated integration events (four): **decided**.
- Local in-process notification handler: **keep** (logging).
- Durable outbox, PostgreSQL: **approved**. Intent-record approach: **approved**, with lease + snapshot + previous state (v3).
- Delete publishes `AccountDeleted`: **approved**. `AccountCreated` carries sAMAccountName + distinguishedName: **approved**.
- Orphan age 2 min: **approved**. Retention: all terminal intents (`Confirmed`, `Failed`, `Abandoned`, `Ambiguous`) 7 days: **approved (v6, was 1 day for `Confirmed`/`Failed`)**.
- Ambiguity policy: publish with `Origin=Reconciled` + metric/log; refuted Create attribution -> abandon + alert: **approved**.
- Lease fencing (`LeaseToken`), heartbeat renewal and first-hand-evidence precedence: **adopted (v4)**.
- Cache invalidation failure: stays best-effort (already swallowed), counter + test only: **adopted (v4)**.
- HTTP idempotency and event sequence: **deferred** (§11).
- Routing key `account.{profile}.{catalog}.{action}` (normalized segments): **approved (v5)**. Production: ~3 gateway instances.
- Adopted (v5): `LdapCompletedUtc`, heartbeat spec, proactive circuit breaker, batch reconciler, `TraceParent`, `SchemaVersion` int,
  RPO/RTO + restore procedure, mandatory consumer dedup, no internal consumer of the catch-all queue.
- Not adopted (v5): 1M-message outbox test (100k is enough), raw/truncated identifier in logs (hash instead), toggle in Production.
- Operations (approved): platform/ops owns cluster availability, 24/7 on-call, 5-min ack; development team owns application
  runbooks, DLQ handling and reprocessing; **RPO 1 h, RTO 30 min** (mitigations in §3.1: synchronous replica, WAL/PITR, post-restore
  directory sweep).
- Confirmed: a PostgreSQL **synchronous replica is available** (RPO ~0 for node failure; RPO 1 h only for site/backup restore, see
  §3.1); DLQ management of consumer queues belongs to each consumer team; Outbox, circuit-breaker and alert thresholds/windows are
  derived from spike S4 and written back into this plan/ADR (accepted).
- Nothing else open at plan level. Implementation not started; Phase 0 begins only on explicit instruction.
- To verify in the spike: all Wolverine 6.44.0 API names and the shared-transaction behaviour; outbox table used for oldest-age metric.
