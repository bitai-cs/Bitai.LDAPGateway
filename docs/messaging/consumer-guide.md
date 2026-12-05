# Consuming the account events

For teams that react to the account events of Bitai.LDAPGateway. The gateway publishes; **you own your queue, your bindings and your
dead-letter handling**. Everything below is verified by a reference consumer that runs in the integration tests
([`SampleAccountConsumer.cs`](../../tests/Infrastructure.IntegrationTests/Samples/SampleAccountConsumer.cs) and `ConsumerSampleTests`).

Contract in one place: [README](README.md#contract) and the JSON Schemas in [`schemas/`](schemas).

## What you receive

| | |
|---|---|
| Exchange | `bitai.ldapgateway.events` (topic, durable) |
| Routing key | `account.{profile}.{catalog}.{action}` in lower case; `action` is `created`, `disabled`, `password-changed` or `deleted` |
| Body | JSON, `application/json`, **camelCase**, one event per message, persistent |
| AMQP `type` | `bitai.ldapgateway.account.{created\|disabled\|password-changed\|deleted}.v1` |
| Schemas | `account-created.v1`, `account-disabled.v1`, `account-password-changed.v1`, `account-deleted.v1` under `docs/messaging/schemas` |

Bind only what you need: `account.corp.*.*` (one profile), `account.*.*.disabled` (one action), `account.#` (everything). Routing keys
are part of the contract: a change is versioned like the schema. The `serverProfile` property keeps the original case of the profile.

## The rules (all mandatory)

1. **Delivery is at-least-once, never exactly-once.** A broker may accept a message and lose the confirmation; the gateway then sends it
   again. The same event arrives twice with the same `eventId`. **Deduplicate on `eventId`, persistently.**
2. **The dedup record must be written in the same transaction as the effect.** "Look up, then process" is not enough: two copies
   delivered at once, or a crash between the effect and the record, produce a double effect or a lost one. Use a unique key
   `(consumer, eventId)` and insert it with the business change; if the insert finds the row, acknowledge and do nothing.
3. **Do not rely on order.** Events of one account can arrive out of order or late: a recovered event (see below) can arrive minutes
   after a later event for the same account. Make your reaction idempotent and, when the final state matters, **read the current state**
   (the gateway or the directory) instead of trusting the sequence. `occurredOnUtc` is when the directory call returned; it is
   approximate for recovered events.
4. **Ignore properties you do not know.** Compatible changes only add properties and keep `schemaVersion`.
5. **Park events with an unknown `schemaVersion`.** Do not guess. Reject without requeue to your dead-letter queue and alert; a person
   decides once your code supports it. Same for a message that is not valid JSON, lacks `eventId`, or has an `eventType` you do not handle or fields of the wrong type: the version
   being right does not make the event one you can apply.
6. **Acknowledge manually, and only after the effect is committed.** Use a bounded prefetch. Requeue on transient errors **with a bound**: count the
   redeliveries (quorum queues put them in the `x-delivery-count` header, `x-acquired-count` in RabbitMQ 4) and, past your limit (for example 5),
   reject without requeue so the message goes to the dead-letter queue; send payloads that can never
   succeed (invalid JSON, missing properties) to the dead-letter queue at once, without retrying. A retry without a limit loops forever
   and starves newer work. Never auto-ack.
7. **Declare your own durable quorum queue with a dead-letter exchange/queue, and make dead-lettering at-least-once**
   (`x-dead-letter-strategy: at-least-once` with `x-overflow: reject-publish`). The default is at-most-once: if the dead-letter queue is
   unavailable or full when a message is rejected, the broker may drop it, and the event you meant to review is gone. The gateway never declares consumer queues. Keep the
   dead-letter queue monitored: unrouted or parked events are not self-healing.
8. **Treat the data as sensitive.** `identifier`, `samAccountName`, `distinguishedName` and `reason` identify people. Do not write whole
   payloads to logs. Events never contain a password.
9. **Prune the dedup table, with a retention longer than the replay horizon.** One row per event grows without bound. Delete rows older
   than the longest time a copy can still arrive: unrouted-queue retention + your dead-letter retention + the gateway's restore window
   (see [Replay and recovery](#replay-and-recovery)), plus margin; 30 days is a reasonable start, and partitioning the table by
   `processed_at` makes the deletion cheap at volume. A row removed too early lets a late duplicate apply its effect twice. Prune only
   the dedup rows, never the business data. The reference consumer has `PurgeProcessedAsync(retention)`.
10. **Make failures visible.** Count the failures and the messages you park, and alert on them (a consumer that fails quietly looks healthy
    while it falls behind): alert when the dead-letter queue is not empty and when failures keep increasing. Log the exception **type**, the
    queue and the attempt number; never the message text of an exception or the payload, which can contain identifiers. The reference
    consumer exposes `Failures` and `Parked` and logs this way.

## Semantics you must not over-read

- An event means **"the operation completed successfully"**, not "the state changed because of this request". Disabling an account that
  was already disabled still publishes `AccountDisabled`. Do not infer a transition.
- `origin`:
  - `Direct`: published by the request that did the work. `occurredOnUtc` is when the directory call returned.
  - `Reconciled`: the gateway lost track of the operation (for example the process died after the directory change) and recovered the
    event afterwards, typically about three minutes later. The `eventId` is the original one.
- `verified` only matters for `Reconciled` events. `true`: the directory confirmed the outcome. `false`: it could not (an ambiguous
  case, or any recovered password change, which is never verified). A spurious event was judged cheaper than a lost one, so if the
  decision is security-relevant, **re-read the account** when `verified` is `false`.
- `AccountDeleted.distinguishedName` is the last known DN and is `null` when the request identified the account by sAMAccountName.
- `AccountPasswordChanged` carries `mustChangeAtNextLogon` only; never the password.
- `publisherInstance` is for diagnostics. Never use it for routing or deduplication.
- `traceParent` (W3C) and `correlationId` let you continue the trace of the originating HTTP request.

## Queue setup

```text
queue            <yourservice>.account-events            durable, quorum
  x-queue-type                quorum
  x-dead-letter-exchange      ""                          (default exchange; routes by queue name)
  x-dead-letter-routing-key   <yourservice>.account-events.dlq
  x-dead-letter-strategy      at-least-once               (default is at-most-once: a rejected message can be lost)
  x-overflow                  reject-publish              (required by at-least-once dead-lettering)
queue            <yourservice>.account-events.dlq        durable, quorum
binding          bitai.ldapgateway.events -> <yourservice>.account-events   key: account.corp.*.*
```

Give your service a user that can read your queue and bind it to the exchange, and nothing else. The gateway's own user can only publish.

## Reference consumer

`SampleAccountConsumer` does what the rules ask, in about 100 lines:

- `BasicQosAsync(prefetch 10)` and `BasicConsumeAsync(autoAck: false)`.
- Unknown `schemaVersion`, missing `eventId` or invalid JSON → `BasicNackAsync(requeue: false)` → dead-letter queue.
- Transient exception → `BasicNackAsync(requeue: true)`, bounded by `MaxAttempts` using the redelivery-count header; malformed payload → dead-letter at once.
- Otherwise one PostgreSQL transaction: `insert into processed_events (consumer, event_id) ... on conflict do nothing`; **zero rows
  means a duplicate** (acknowledge, no effect); one row means apply the effect in the same transaction, commit, then `BasicAckAsync`.

The tests prove: a re-delivered event has no second effect, a failure that never goes away is retried a few times and then dead-lettered, a broken payload is parked without retries, an event of schema version 2 is parked and not applied, and a recovered
password event arrives with `origin=Reconciled` and `verified=false`.

## Replay and recovery

- **Unrouted events.** If no binding matches a routing key, the message goes to the alternate exchange and is kept in
  `bitai.ldapgateway.events.unrouted` (the gateway team alerts on it). Fixing your binding does not retroactively deliver it: ask the gateway
  team to re-publish the retained messages (shovel) with their original routing key. Your dedup makes a replay safe.
- **Your own dead-letter queue.** After you fix the cause, move the messages back to your queue. Same dedup rule applies.
- **After a database restore at the gateway** (RPO 1 h) some events are sent again and some recent ones can be lost. The gateway team will
  tell you the window; compare the directory with your state for that period.
