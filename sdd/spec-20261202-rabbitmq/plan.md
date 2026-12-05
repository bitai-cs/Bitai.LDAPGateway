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
| Password | **none (decision S2b: no verification, no previous-state read)** | an orphan password intent is **not verified**: it is published as `AccountPasswordChanged` with `Origin=Reconciled`, `Verified=false` (see below) |
| Delete | last known DistinguishedName/sAMAccountName | account absent (previous existence known from the snapshot); otherwise ambiguous |

**Password reconciliation (owner decision, spike S2b = no-go on verification):** the earlier `pwdLastSet` rule table was removed. Reasons: weakest evidence
of the four operations, extra LDAP round trip on every password change, and the `MustChangeAtNextLogon` behaviour of the helper is unexplained (see §15 and
`pending_tasks.md`). An orphan password intent (crash after the intent insert, outcome unknown) is therefore published unverified: `Origin=Reconciled`,
`Verified=false`, `Ambiguous=true`, metric + log. At-least-once bias: a spurious "password changed" notice is cheap, a lost one is not; consumers re-sync/force
re-authentication. The handler-first-hand-evidence precedence of 3.3 is unchanged (a handler that really completed publishes `Origin=Direct`).

**Ambiguity policy (approved):** ambiguous but plausible cases (Disable already disabled, every orphan Password intent, Delete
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
(`Direct` | `Reconciled`), `Verified` (bool, only meaningful when `Origin=Reconciled`; `false` for orphan password events), `Publisher` (constant `Bitai.LDAPGateway`; identifies the publishing service, stable across versions and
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
8. Previous-state snapshots + new connector read methods (exists / userAccountControl). **No `pwdLastSet` read: password orphans are published unverified (S2b).**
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
- **S2b (owner, 2026-12-04): no verification of `AccountPasswordChanged` orphans** – published unverified (`Origin=Reconciled`, `Verified=false`); no `pwdLastSet` rule, no previous-state read for passwords.
- Spike results S1/S1b/S2 recorded in §15; Phase 0 in progress (S3 heartbeat and S4 Outbox limits pending). Follow-ups outside this plan: `pending_tasks.md`.
- Phase 0 complete (S1, S1b, S2/S2b, S3, S4). **Phase 1 implemented (2026-12-04), see §16.**
- To verify in the spike: all Wolverine 6.44.0 API names and the shared-transaction behaviour; outbox table used for oldest-age metric.

## 15. Spike results (written back as the plan requires)

### S1 – shared transaction intent + Outbox, Wolverine 6.44.0 (run 2026-12-03, spike project `spikes/Bitai.LDAPGateway.Spikes`)
Environment: RabbitMQ 4.4.1 (Docker, vhost `test_vhost`), PostgreSQL 18.7 (Docker), Wolverine 6.44.0.

**Verified (real broker + real PostgreSQL):**
| Scenario | Result |
|---|---|
| Intent update + outbox insert in one Npgsql transaction, **rollback** | Intent unchanged, Outbox empty, nothing at the broker. Atomicity holds. |
| Same, **commit** without flushing (simulates crash before relay) | Intent `Confirmed` and Outbox row persisted together; row invisible to other connections before commit. |
| Restart of the host with that persisted row | The row was recovered and delivered to the broker (~14 s after start). Recovery after crash works. |
| Commit + flush | Delivered in ~2.5-5 s. |
| Per-message routing key (`account.corp.users.created`) over a durable topic exchange | Routed to a queue bound with `account.#`. |

**Confirmed API (6.44.0):**
- Packages: `WolverineFx`, `WolverineFx.RabbitMQ`, `WolverineFx.Postgresql`, and **`WolverineFx.RuntimeCompilation` is required** whenever
  `TypeLoadMode.Dynamic` is used (core no longer ships Roslyn); the gateway already has it for Debug.
- Transport/outbox: `UseRabbitMq(uri).AutoProvision()`, `PersistMessagesWithPostgresql(conn, schema)`,
  `PublishMessage<T>().ToRabbitTopics(exchange, e => { e.ExchangeType = Wolverine.RabbitMQ.ExchangeType.Topic; e.IsDurable = true; }).UseDurableOutbox()`,
  `IMessageBus.BroadcastToTopicAsync(topic, message)` (per-message routing key).
- **Shared transaction (not a one-line helper in 6.44.0):** there is no `EnlistInOutboxAsync(NpgsqlTransaction)` extension. Working form:
  `var db = (IMessageDatabase)runtime.Storage; await ((MessageBus)ctx).EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(db, npgsqlTx));`
  then publish, commit, `((MessageContext)ctx).FlushOutgoingMessagesAsync()`. `MessageBus`, `MessageContext`, `DatabaseEnvelopeTransaction` and
  `IMessageDatabase` are public (`Wolverine.Runtime`, `Wolverine.RDBMS`). Must be wrapped behind our own abstraction (Infrastructure) and covered by a
  regression test, because it relies on Wolverine internals-adjacent types.
- Members present for later checks: `UseQuorumQueues`, `DeclareExchange`, `RabbitMqExchange.Arguments` (alternate exchange via the
  `alternate-exchange` argument), `PublisherConfirmationsEnabled` / `PublisherConfirmationTrackingEnabled`, `DeadLetterQueueing`.
- Gateway wiring note: Wolverine declares a `wolverine-dead-letter-queue` exchange/queue by itself in the vhost; with
  least-privilege production permissions (§5) this must be disabled (`DisableDeadLetterQueueing`) or pre-declared by IaC.

### S1b – broker outage, alternate exchange, quorum queues (disposable RabbitMQ 4 via Testcontainers; PostgreSQL schema `spike_s1b`)
| Scenario | Result |
|---|---|
| Routable event to a **quorum** queue bound `account.corp.*.created` | Delivered. |
| Unroutable key (`account.corp.users.deleted`), exchange declared with argument `alternate-exchange` | Captured by the alternate exchange into the catch-all (quorum) queue; consumer queue untouched. **Alternate exchange works** and is configurable from Wolverine through `RabbitMqExchange.Arguments["alternate-exchange"]`; the unrouted exchange/queue are declared by IaC beforehand. |
| **Broker stopped** while an event is committed | The commit succeeds; the row stays in the Outbox (1 row). Wolverine logs channel/connection failures and keeps retrying. |
| Broker restarted (same app process, no restart) | Outbox drained and the event delivered ~9 s after the broker came back; durable queue contents survived the restart. **The outage scenario is solved by the Outbox as designed.** |

**Findings that change or refine the plan**
1. **The Wolverine Outbox table has no creation timestamp.** `wolverine_outgoing_envelopes` columns: `id, owner_id, destination, deliver_by, body, attempts, message_type`.
   `outbox_oldest_message_age` cannot be read from it. Options for the ADR: (a) derive it from our own table: oldest `ConfirmedUtc` of intents whose
   `EventId` still appears in an Outbox body (JSON `eventId`, join on `convert_from(body,'UTF8')::jsonb`); (b) keep an `event_outbox_watch` row written in the same
   transaction and deleted by a Wolverine post-send hook/audit; (c) use `attempts` and the Outbox row count only. **Recommendation (a) is SUPERSEDED by S4: the `body` column is Wolverine's binary envelope, not plain JSON, so the join does not work; use the envelope id (see S4).** Do not abuse `deliver_by`
   (it is an expiry deadline and would discard events).
2. Wolverine keeps one row per pending message with `attempts`; `attempts` growing is a usable "stuck" signal.
3. Publisher confirms: no direct way to inject a lost confirm in this spike. The outbox deletes a row only after a successful send (observed). The confirm settings are
   configurable (`ConfigureChannelCreation`, `PublisherConfirmationsEnabled`/`PublisherConfirmationTrackingEnabled` exist); the plan requires setting them
   **explicitly** (do not rely on defaults) and a Phase 1 test that asserts the effective values.
4. Wolverine auto-declares `wolverine-dead-letter-queue` (see S1 notes) and, with `AutoProvision`, exchanges/queues; production uses explicit IaC topology.

**S1 status: complete.** Remaining S1 items are implementation details for Phase 1 (explicit confirm settings test, quorum/IaC declarations, wrapper around
`DatabaseEnvelopeTransaction`).

### S2 / S2b – directory behaviour with the gateway's own code path (Samba AD at the test server; run 2026-12-04)
Method: `BitaiLdapHelperProvider` + `NovellLdapConnectionFactoryAdapter` (same classes the gateway uses), attributes read back with an independent
raw LDAP client over LDAPS. Only `spk_s2_*` accounts in `OU=Dev_Test`; all removed (0 left). **Limitation: Samba AD, not Microsoft AD** – accepted
for now; repeat the password/`pwdLastSet` checks on Microsoft AD before production.

| Check | Observed |
|---|---|
| Bind format | The Novell adapter authenticates only with `DOMAIN\user` (e.g. `BITAIVA\test.user`); UPN (`user@domain`) gives *Invalid Credentials* through the adapter although a raw LDAPS bind accepts it. Profile `BindAccountName` must be `DOMAIN\user`. |
| Permissions | `test.user` can create, set password, disable and delete inside `OU=Dev_Test`. |
| Create | Success; `whenCreated` has **1-second resolution** (truncated); `pwdLastSet` is set at creation. Creating the same sAMAccountName again fails (LDAP rejects it, as assumed). |
| Normal password change | **One single write** (`uSNChanged` +1) that sets the password and `pwdLastSet` = DC time of the change (100 ns resolution). `pwdLastSet` increased strictly on every change (4 consecutive changes). |
| `MustChangeAtNextLogon=true` through the helper | **Two writes** (`uSNChanged` +2) and the final `pwdLastSet` is **a timestamp, not 0** – on accounts with and without `DONT_EXPIRE_PASSWORD`. A raw `pwdLastSet=0` modify on the same server is accepted and persists (value 0). So the helper path does **not** leave the account in "must change at next logon" state on this server. Calling it twice in a row = one write. |
| Disable | `userAccountControl` 66048 -> 514 (bit 0x2). Disabling an already disabled account **succeeds** (idempotent): the ambiguous case really occurs. |
| Delete | Account absent afterwards. Deleting an absent account fails with "User account not found". |
| Clock | Gateway-vs-DC skew observed in the order of tens to hundreds of milliseconds (one `pwdLastSet` later than the gateway clock at call return). |

**S2b decision gate – OWNER DECISION (2026-12-04): NO-GO on verification.** Orphan password intents are published unverified (`Origin=Reconciled`, `Verified=false`),
no previous-state read for passwords, no `pwdLastSet` rule. Follow-up on the helper's must-change behaviour is tracked in `pending_tasks.md`.
The simplified GO rule below is kept only as the analysed alternative (reopen if the owner wants verification later):
- Rule: confirm when `pwdLastSet(now) > PreviousState.pwdLastSet` (both values come from the DC, so gateway/DC clock skew is irrelevant),
  with `pwdLastSet >= CreatedUtc - tolerance` (default 5 s) only as a secondary sanity check.
- **Drop** the "expected 0 when `MustChangeAtNextLogon=true`" rule: the helper does not produce 0, so that branch would wrongly mark real changes as not observed.
  Both modes use the same rule. Keep the previous-state read (one cheap read) – it is what makes the rule independent of clocks.
- Create rule: `whenCreated >= CreatedUtc - 2 s` (1-s truncation + skew tolerance), not strict equality.
- The two-write behaviour of must-change means a crash between the writes can leave the password changed but must-change not applied; the event is still
  correct for "password changed". Not worth extra machinery.
- Residual ambiguity (another actor changed the password in the same window) is unavoidable and already covered by `Origin=Reconciled`.
- No-go alternative (publish orphans unverified, `Verified=false`) remains valid if the owner prefers to drop the previous-state read.

**Separate finding for the gateway (not caused by this plan):** `SetMsAdUserPassword` with `MustChangeAtNextLogon=true` does not result in `pwdLastSet=0` on
the test Samba server. Either the helper (`Bitai.LDAPHelper` `SetMsADUserAccountPassword`) or Samba's handling differs from Microsoft AD; needs a separate
check before relying on that flag.

**Phase 0 status:** S1 and S1b complete; S2/S2b complete (decision: no verification for passwords); S3 (heartbeat) and S4 (Outbox drain/limits) pending – they tune parameters and
may run in parallel with Phase 1 as planned.

### S3 – lease, heartbeat, fencing and precedence (real PostgreSQL, 4 concurrent handlers + 3 concurrent reconcilers; run 2026-12-04)
Time-compressed: lease 30 s, heartbeat = lease/3 = 10 s, reconciler lease 10 s; the LDAP call is a non-cancellable delay.
| Scenario | Result |
|---|---|
| LDAP 25 s / 60 s / 120 s, heartbeat working | 2 / 5 / 12 renewals; **reconciler never picked the intent**; handler confirmed; exactly 1 event each. |
| LDAP 60 s, heartbeat **broken** (every renewal throws, simulated slow/unavailable PostgreSQL) | The LDAP call was **not cancelled or blocked** (completed at 62 s). The lease expired, a reconciler picked it once and, finding the directory unchanged, marked it `Abandoned`; at 62 s the handler **overrode it** (precedence rule: first-hand evidence) -> `Confirmed`, `ambiguous=false`, exactly 1 event, emitted by the handler. |
| Handler crashed after LDAP (lease already expired), 3 reconcilers racing | Exactly **one** reconciler picked it (`FOR UPDATE SKIP LOCKED`, 1 pick), confirmed it as `ambiguous=true`, exactly 1 event. |
| Totals | 5 intents -> 5 events (one event per intent, no duplicate, no loss). |

Conclusions / parameters:
- The design in §3.3/§3.5 holds: heartbeat renewal + conditional updates + `SKIP LOCKED` + handler precedence give one event per intent under the simulated races.
- Heartbeat must catch **all** exceptions except cancellation and stop with the handler (a first version of the spike let a tick racing with shutdown escape; covered by a unit test in Phase 1).
- Sizing proposal for production: real LDAP calls observed at ~0.4-1.1 s (S2) and the profile `ConnectionTimeout` is 10 s, so **lease = 60 s, heartbeat = 20 s, reconciler lease = 30 s, orphan age 2 min (approved)**; the heartbeat is insurance for slow directories, not the normal path.
- Use the database clock (`now()`) for every lease comparison (as the spike did) so instance clock skew does not matter.

### S4 – Outbox backlog, drain rate and monitoring cost (100,000 events; Wolverine 6.44.0, PostgreSQL 18, disposable RabbitMQ 4; run 2026-12-04)
Method: broker stopped; 100,000 events persisted (intent row + outbox row per event, same transaction, batches of 1,000); service stopped;
broker started; **a new service instance started** (worst case: recovery from the database); then 20,000 events in normal operation.

| Measure | Result |
|---|---|
| Persist rate with the broker down | ~1,390 events/s (intent + Outbox, one transaction). The broker outage does not slow the mutation path. |
| Outbox size | 64 MB per 100,000 events (table + indexes), ~640 bytes/event (1 M events ≈ 640 MB). |
| Monitoring queries on a 100k backlog | `count(*)` 20 ms; max(attempts) 31 ms; size 4 ms; **oldest age 5 ms** (below). Cheap enough for `/health/messaging`, the circuit breaker and metrics. |
| Drain after restart, **Wolverine defaults** (5,000-event test) | **~19 events/s** (200 events per 10 s; `RecoveryBatchSize` default 100): a 100k backlog would take > 80 min. **Defaults are not acceptable.** |
| Drain after restart, **tuned** (`Durability.RecoveryBatchSize=5000`, `StoreOutgoingBatchSize=1000`, `ScheduledJobPollingTime=1 s`) | 100,000 events in **83 s (~1,200 events/s)** including ~13 s before the first recovery cycle; 5,000-event test: exactly 5,000 delivered, 0 lost. |
| Duplicates | The consumer queue received **105,000 messages for 100,000 events** (≈5% duplicates, one recovery batch sent twice). **At-least-once with duplicates is real**: consumer dedup on `EventId` is mandatory (already in the design). No event was lost. |
| Normal operation (broker up, publish + flush per 500) | ~287 events/s end-to-end per instance (confirm-bound). Gateway mutation rates are orders of magnitude lower; ×3 instances still ample. |

**`outbox_oldest_message_age` – corrected approach.** The Outbox `body` is Wolverine's binary envelope (headers + payload), not JSON, so joining on the payload is not viable.
The envelope `id` is a sequential GUID whose first 16 hex digits are the creation time in .NET ticks (UTC). Oldest age =
`select id from <schema>.wolverine_outgoing_envelopes order by id limit 1`, then decode the first 16 hex digits as ticks (0001-01-01 epoch, 100 ns) -> 5 ms on 100k rows, uses the primary key.
Caveats: relies on Wolverine's id generator (not a documented contract) -> Phase 1 adds a regression test; fallback = `min(confirmed_utc)` of our own intent table (also ~18 ms) for intents not yet delivered.
`attempts` > 0 is the "stuck" signal. PostgreSQL 18 has no `min(uuid)`; use `ORDER BY id LIMIT 1`.

**Parameters adopted (initial values, to be tuned with real mutation rates):**
- Wolverine durability: `RecoveryBatchSize=5000`, `StoreOutgoingBatchSize=1000`, `ScheduledJobPollingTime=1 s` (set explicitly in `UseWolverine`; assert them in a test). `OrphanedMessageSweepPollingTime`/`StaleNodeTimeout` (5 s / 60 s) govern how fast a dead node's rows are taken over: document ~1-2 min worst case.
- Alerts (page platform/ops, 5-min ack): oldest age > 15 min or rows > 50,000; warning (dev team): oldest age > 5 min or rows > 10,000; any `attempts` > 5.
- **Circuit breaker (mutations -> 503):** opens at rows >= 250,000 **or** oldest age >= 60 min **or** Outbox table >= 500 MB; closes (hysteresis) below 50% of each limit. 250,000 events drain in ~3.5 min at the measured bulk rate, which fits the RTO of 30 min.
- Gateway mutation rate in production is unknown; thresholds are a starting point and must be revisited with real traffic.

**Phase 0 status: S1, S1b, S2/S2b (decision: no password verification), S3 and S4 are complete.** Phase 1 can start when instructed.

## 16. Phase 1 implementation (branch `feature/20261202-rabbitmq-phase1`)

Scope delivered: plan steps 3-7 (basic flow without reconciler). Docs: `docs/messaging/`.

| Plan step | Delivered |
|---|---|
| 3 Domain + handlers | `AccountCreated/Disabled/PasswordChanged/DeletedDomainEvent` (Domain); `AccountMutationHandlerBase` + `IAccountOperationJournal` (Application, no Wolverine reference); the four handlers record the intent, call the directory, invalidate the cache, then confirm. |
| 4 Infrastructure | Integration events + explicit mapper, `RabbitMqOptions`/`MessageStoreOptions` + validators, `PostgresAccountOperationJournal` (Npgsql; intent + outbox in one transaction), schema initializer, `OutboxBacklogMonitor` (circuit breaker), no-op journal when the feature is off. |
| 5 Api | `ConfigureAccountEventMessaging` in `UseWolverine`, config defaults, `MessagingUnavailableException` -> 503 + `Retry-After`. |
| 6 Topology / codegen | `AutoProvision` (Development) declares exchange, alternate exchange and catch-all quorum queue; production topology in `docs/messaging/rabbitmq-definitions.json`; generated handlers regenerated; `scripts/check-generated-code.sh`. |
| 7 Health / metrics | `/health/messaging` (administrator), custom meter `Bitai.LDAPGateway.Messaging`, thresholds from S4. |

Tests added: 10 handler tests (Application), 59 contract/options/breaker/doc-drift tests (Infrastructure.UnitTests), 11 profile-rule and HTTP tests (Api), and
**12 integration tests with real PostgreSQL and RabbitMQ** (`tests/Infrastructure.IntegrationTests`): delivery with the wire shape, catch-all queue,
double confirm, failed operation, outbox-write failure rolls the intent back, PostgreSQL unreachable, broker outage, restart with pending
outbox, two instances sharing the store, circuit breaker open/close, outbox age derivation, publish-only broker user.

### Decisions and findings during implementation

- **Wolverine inlines services in generated code.** The first regenerated handlers contained `new NoOpAccountOperationJournal()`: with `TypeLoadMode.Static`
  that would have ignored the runtime configuration and published nothing in Production. Fixed with
  `opts.CodeGeneration.AlwaysUseServiceLocationFor<IAccountOperationJournal>()` (the handlers resolve it from the container). Covered by the 503
  functional test, which swaps the journal in the container.
- **Exception from the directory call leaves the intent `Pending`** (plan 3.3.4 said `Failed`): the outcome is unknown, so the reconciler decides; only a
  `Result` failure marks `Failed`.
- **Confirmation failure does not fail the request**: the directory change already happened; the error is logged and counted
  (`ldap_intent_confirm_failures`) and the intent stays `Pending`. Until Phase 2 the event of that narrow window is not recovered (documented gap).
- **Confirm/fail ignore the request cancellation token** (the directory call already returned).
- **Wire format:** Wolverine serializes camelCase (`System.Text.Json` web defaults), `content-type: application/json`, persistent delivery; the AMQP `type`
  is the stable alias from `[MessageIdentity]` (`bitai.ldapgateway.account.*.v1`). Verified against a real broker.
- **Least privilege:** `DisableSystemRequestReplyQueueDeclaration()`; a user with `configure ^$`, `write ^<exchange>$`, `read ^$` can publish with the topology declared by IaC (integration test).
- **Oldest outbox age:** derived from the envelope id (S4); the integration test fails if a Wolverine upgrade changes the id format.
- **Correlation:** `correlationId` is the W3C trace id of the request when there is an activity, otherwise the `eventId`.
- `RabbitMq:Enabled` is ignored in Production; Production also requires TLS, a password and `AutoProvision=false`.
- Deferred to Phase 2 by design: reconciler, lease heartbeat, previous-state snapshots, retention job, `Origin=Reconciled` publishing.

### Open points for the owner

- **CI:** the repository has only `codeql.yml`; no workflow builds/tests or runs `scripts/check-generated-code.sh`. Add one when ready (the integration tests need Docker).
- The validator test that wrongly expected GC to be valid was corrected (GC is invalid and LC valid for Create).

## 17. Phase 2 implementation (branch `feature/20261204-rabbitmq-phase2`)

Scope delivered: plan steps 8-9 plus the lease heartbeat (§3.3.2). Docs: `docs/messaging/README.md` ("Recovery: the reconciler").

| Item | Delivered |
|---|---|
| Heartbeat | `IAccountOperationJournal.StartHeartbeat` (lease / 3, fenced by `LeaseToken`, best effort: exceptions logged and counted, never reach the directory call; stopped when the call returns, also on exception). Used by `AccountMutationHandlerBase`. |
| Previous state | The journal reads the account (`IAccountStateProbe`, backed by the gateway's own connector, attribute set `All`) before **Disable** and **Delete** and stores `{exists, disabled}` in `previous_state`. Best effort and bounded by `Reconciler:DirectoryTimeoutSeconds`: a failure never blocks the request. Create has none; password is never read (S2b). |
| Reconciler | `IntentReconciler` (hosted service in every instance): claims a batch (`FOR UPDATE SKIP LOCKED`, new `lease_token`, oldest first), decides with the pure `ReconciliationRules`, confirms through the shared `IntentConfirmer` (same transaction as the handler's confirmation), abandons, or postpones with exponential backoff. Eligibility: `Pending` with lease + `OrphanAge` (2 min) expired, or `Processing` with lease expired. |
| Retention | Closed intents (`Confirmed`, `Failed`, `Abandoned`) deleted after 7 days; `Pending`/`Processing` never. |
| Cache | A recovered event invalidates the profile cache (`IProfileCacheInvalidator`, implemented by `DirectoryCache`); not for passwords. |
| Metrics | `reconciler_picked_count`, `reconciler_confirmed{ambiguous}`, `reconciler_abandoned`, `reconciler_retries`, `reconciler_attempts_exceeded`, `reconciler_errors`, `reconciler_cycle_duration_seconds`, `ldap_intent_heartbeat_failures`, `ldap_intents_purged`. |

Tests added: 24 rule/heartbeat/parsing/options unit tests (Infrastructure), 2 handler heartbeat tests (Application), and **17 integration tests** with real
PostgreSQL and RabbitMQ and a scripted directory (`ReconciliationFlowTests`): recovery of each operation, previous-state capture, ambiguous and
abandoned outcomes, unreachable directory with retry, in-flight and orphan-age eligibility, slow handler overriding an abandoned intent, handler
confirming while the reconciler checks, three concurrent reconcilers (exactly one event per intent), background loop, heartbeat keeping a lease alive past its
duration, retention.

### Decisions and findings during implementation

- **Verified flag:** a recovered event says `verified=true` only when the directory corroborates the change conclusively (Create after the intent; Disable enabled -> disabled;
  Delete existed -> gone). Ambiguous cases and every password orphan say `verified=false`. All recovered events say `origin=Reconciled`.
- **`whenCreated` time zone:** the helper returns it with the machine's local offset (`2026-12-03T20:49:41-05:00`); `DirectoryAccountStateProbe.ToUtc` normalizes it.
  Without it a Create would have been classified wrongly by the machine's offset (found by reading a real account through the API). `userAccountControl` arrives
  numeric (`66048`) and the parser also accepts flag names.
- **Previous state captured before the intent insert** (not after) so that a crash in between leaves nothing behind; the cost is one directory read on Disable/Delete.
- **Reconciler lease** (30 s) must exceed the directory timeout (10 s): validated at startup.
- **Directory unreachable** does not abandon: the intent stays `Processing` with its lease pushed out (10 s doubling up to 15 min) and an alert counter after 10 attempts.
- Not implemented: "purge requires no open alert" (retention is by age only); (done in Phase 3, §18).
- Attribute formats were verified against the Samba test server only; repeat on Microsoft AD before production.

## 18. Phase 3 implementation (branch `feature/20261204-rabbitmq-phase3`)

- **Consumer guide** `docs/messaging/consumer-guide.md` (mandatory rules: persistent dedup in the same transaction as the effect, no ordering assumptions, park unknown schema versions, manual acks, own quorum queue + DLQ, replay).
- **JSON Schema** of the four events in `docs/messaging/schemas/*.v1.schema.json`. Tests validate real serialized events (unit and over the real broker), check that the schema lists exactly the event properties (a rename cannot go unnoticed), and that unknown properties are tolerated.
- **Reference consumer** `tests/Infrastructure.IntegrationTests/Samples/SampleAccountConsumer.cs` with real-broker tests: duplicate has no second effect, unknown schema version goes to the DLQ, recovered event carries `origin=Reconciled`, `verified=false`.
- Added the `ldap_cache_invalidation_failures` counter (§7) and tests for trace propagation and `occurredOnUtc`.
- Pending outside the code: repeat directory-format checks on Microsoft AD; CI workflow; ops-owned broker definitions in production.
