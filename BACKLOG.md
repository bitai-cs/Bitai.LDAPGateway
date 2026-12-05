# Backlog

Pending work of Bitai.LDAPGateway, ordered by priority. Use it to split the work: each item has an id, an owner role, a rough
size and what "done" means. Update the status here when you take or finish an item, and move finished items to **Done**.

Sizes: **S** under a day · **M** a few days · **L** a week or more. Owners are roles: **Dev** (development team), **Ops** (platform/ops),
**Dev + Ops** when both are needed.

Context: the RabbitMQ account-event messaging (plan: [`sdd/spec-20261202-rabbitmq/plan.md`](sdd/spec-20261202-rabbitmq/plan.md);
operations: [`docs/messaging/README.md`](docs/messaging/README.md); consumers: [`docs/messaging/consumer-guide.md`](docs/messaging/consumer-guide.md))
is implemented and merged (phases 0 to 3). What follows is what remains around it. Older notes:
[`sdd/spec-20261202-rabbitmq/pending_tasks.md`](sdd/spec-20261202-rabbitmq/pending_tasks.md).

---

## P1 – Before the messaging goes to production

### B-01 · Repeat the directory checks on a Microsoft AD
- **Owner:** Dev (needs access to a Microsoft AD) · **Size:** M · **Status:** open · **Origin:** PT-3
- **Why:** every directory observation (attribute formats, the reconciler's decisions) comes from a Samba AD test server.
- **Do:**
  1. `userAccountControl`: confirm the numeric-string format and the `ACCOUNTDISABLE` (0x2) flag, with and without other flags (`DONT_EXPIRE_PASSWORD`).
  2. `whenCreated`: confirm the local-offset format and that `DirectoryAccountStateProbe.ToUtc` yields the right instant (check against the domain controller's clock).
  3. `pwdLastSet` after a password change (see B-05).
  4. Run the reconciler decisions (Create, Disable, Delete) against the real directory, with an orphaned intent of each kind.
- **Done when:** the results are written in the plan (section 17 or a new one) and any difference is fixed or documented.

### B-02 · Production broker and its operations
- **Owner:** Dev + Ops · **Size:** M · **Status:** open
- **Why:** in production the gateway does not declare topology; infrastructure must.
- **Do:**
  1. Create the exchange `bitai.ldapgateway.events` (topic, durable), the alternate exchange `bitai.ldapgateway.events.unrouted` and its catch-all queue, from `docs/messaging/rabbitmq-definitions.json` (or the equivalent IaC).
  2. Dedicated vhost, TLS, quorum queues, cluster. The gateway user may only **publish** (`write`) to the exchange.
  3. Alerts: unrouted queue not empty, plus the gateway metrics listed in the README ("Health, metrics and alerts").
  4. Walk through the README runbook with the on-call team (replay of unrouted messages, outbox backlog, abandoned intents). Agreed: RPO 1 h, RTO 30 min.
  5. Set the configuration per environment, from the secret store and never in the repository: broker host, credentials and TLS under the `RabbitMq` section;
     the PostgreSQL connection string and the reconciler settings under `MessageStore` (defaults in `src/Api/appsettings.json`). There is no `Messaging` section:
     anything placed there is ignored and startup validation rejects the missing values.
- **Done when** all of this is checked and recorded (ticket or runbook note):
  - the topology exists in production as defined in code (exchange, alternate exchange, catch-all queue), declared by infrastructure and not by the gateway;
  - the gateway connects over TLS to the dedicated vhost, and its user can only publish: a consume or configure attempt is refused (the integration test `publish-only broker user` shows what to check);
  - broker host, credentials and the PostgreSQL connection string come from the secret store, and none is in the repository or in `appsettings*.json`;
  - a test event travels from a staging gateway to a test consumer, and an unrouted event raises the alert;
  - the on-call team has walked through the runbook (replay of unrouted messages, outbox backlog, abandoned intents) and the alerts reach them.

### B-03 · Post-restore recovery of the message store (re-enqueue and directory sweep)
- **Owner:** Dev (code and runbook) + Ops (restore exercise) · **Size:** L · **Status:** open · **Origin:** plan section 3.1 (approved: RPO 1 h, RTO 30 min)
- **Why:** restoring PostgreSQL from a backup can (a) bring back `Confirmed` intents whose event was already sent (harmless duplicates, same `eventId`) and
  (b) **lose up to 1 hour of intents and outbox rows while the directory changes remain**, so consumers never learn of those changes. The plan approves a
  post-restore procedure, but nothing implements or exercises it yet; the README still says the directory sweep "is planned in Phase 2", and it was not built.
  A synchronous PostgreSQL replica covers a node failure (RPO ~0); this item covers the site or backup restore.
- **Do:**
  1. **Re-enqueue:** a tool or admin command that finds `Confirmed` intents without a matching sent message and re-enqueues their event by `EventId`
     (duplicates are harmless; consumers deduplicate).
  2. **Directory sweep:** scan the directory for changes since the restore point (`whenChanged` / `uSNChanged`, limited to the observable effects of the
     four operations: created, disabled, deleted) and emit `Origin=Reconciled` events for them, reusing the reconciler's decision rules and `Verified` flag.
     Password changes cannot be proven from the directory: they stay possibly missed in this case and must be documented as such.
  3. Define how the restore point is known (backup timestamp or last intent in the restored database) and how the sweep is started, bounded and made idempotent.
  4. **Exercise it:** an integration test (restore a snapshot, run both steps, check the consumers' view) and a real restore drill with Ops measuring the 30 minute RTO.
  5. Write the runbook (README "Restore PostgreSQL from backup") and align the consumer guide's "After a database restore" section with the real procedure.
- **Done when:** a drill restores a backup, the procedure recovers the events of the lost window except password changes, and the runbook says so.

### B-04 · Check dead-lettering behaviour on the production broker
- **Owner:** Dev + Ops · **Size:** S · **Status:** open
- **Why:** the consumer guide recommends `x-dead-letter-strategy: at-least-once` with `x-overflow: reject-publish` so a parked event is not lost if the dead-letter queue cannot take it. It is configured in the tests, but **not proven**: attempts to show the behaviour with a missing DLQ, a full DLQ or a missing dead-letter exchange did not demonstrate it in the test broker.
- **Do:** reproduce the three failure cases on the production-like broker (same version) and record what happens to the message; adjust the guide (rule 7 and the "Queue setup" block) to what is verified.
- **Done when:** the guide states only verified behaviour.

---

## P2 – Open defects and decisions outside the messaging

### B-05 · `MustChangeAtNextLogon` does not seem to take effect
- **Owner:** Dev · **Size:** M · **Status:** open · **Origin:** PT-1 (details in `sdd/spec-20261202-rabbitmq/pending_tasks.md`)
- **Why:** with `Bitai.LDAPHelper`, `mustChangeAtNextLogon=true` writes twice and leaves `pwdLastSet` at a timestamp instead of 0, although the API answers success. A raw LDAP write of `pwdLastSet=0` works on the same account. It may be a helper bug or a Samba difference.
- **Do:**
  1. Read `AccountManager.SetMsADUserAccountPassword` in `Bitai.LDAPHelper`: which attributes it writes, in which order, how it encodes `pwdLastSet` (0 vs -1). Find the second write.
  2. Reproduce on a Microsoft AD (with B-01).
  3. Check for a partial state if the process stops between the two writes.
  4. Decide the fix (helper or gateway workaround) and add a functional test that asserts `pwdLastSet = 0`.
  5. Document the behaviour in the `SetMsAdUserPassword` API docs.
- **Note:** if it proves reliable, the password decision of the reconciler could be revisited (today an orphaned password change is published **unverified**, `verified=false`).
- **Done when:** either (a) the flag works on Microsoft AD and a functional test asserts `pwdLastSet = 0` after `mustChangeAtNextLogon=true`, or (b) the limitation
  is confirmed and documented. In both cases the `SetMsAdUserPassword` API docs describe the real behaviour (step 5), and the reconciler decision about password
  events is reviewed against the result.

### B-06 · Document the bind account format of the Novell adapter
- **Owner:** Dev · **Size:** S · **Status:** open · **Origin:** PT-2
- **Why:** through the Novell adapter `BindAccountName` works as `DOMAIN\user` but `user@domain` returns *Invalid Credentials*.
- **Do:** document the format in the profile configuration docs and improve the validator message.
- **Done when:** a new profile with the wrong format gets a clear message.

---

## P3 – Improvements recommended

### B-07 · Continuous integration that runs the tests
- **Owner:** Dev · **Size:** M · **Status:** open
- **Why:** the only workflow is `codeql.yml`; nothing builds or tests on a pull request. The suites need PostgreSQL and RabbitMQ.
- **Do:**
  1. Workflow on pull requests: restore, build (`Bitai.LDAPGateway.slnx`), and the five test projects (Domain, Application, Infrastructure unit, API functional, Infrastructure integration).
  2. The integration tests use Testcontainers and a RabbitMQ on host port 5675 (see `ContainersFixture`); make sure the runner supports Docker and that credentials are not the developers' local ones.
  3. Run `scripts/check-generated-code.sh` (Wolverine generated code must be current).
  4. Make the check required for merging.
- **Done when:** a pull request with a failing test cannot be merged.

### B-08 · First real consumer
- **Owner:** Dev (of the consuming service) · **Size:** M · **Status:** open
- **Why:** the guide and the reference consumer are verified only against the gateway's own tests. A real integration usually reveals contract adjustments.
- **Do:** implement one consumer following `consumer-guide.md` (dedup in the same transaction, bounded retries, dead-letter queue, alerts); feed back any change to the contract or the guide. If a contract change is needed, follow the versioning policy (additive keeps `schemaVersion`; incompatible increments it).
- **Done when:** the consumer runs in staging and the guide has been corrected with what it taught.

### B-09 · Prove or adjust the guide against more failure modes
- **Owner:** Dev · **Size:** S · **Status:** open
- **Why:** the reference consumer covers duplicates, unknown versions, broken payloads, bounded retries and visibility. Not covered: a consumer that crashes between the effect and the acknowledgement (the message comes back and dedup must absorb it), and prefetch behaviour under load.
- **Do:** add those two tests to `ConsumerSampleTests`.
- **Done when:** both pass against the real broker.

### B-10 · Restart Claude Code after the context-mode update
- **Owner:** whoever uses Claude Code · **Size:** S · **Status:** open
- **Why:** the plugin was updated from 2.2.4 to 2.2.6 (fixes a `context.db` schema mismatch); it takes effect after a restart.
- **Do:** close and reopen Claude Code on every machine that uses the plugin.
- **Done when:** the plugin reports version 2.2.6 (its `ctx_doctor` / `ctx_stats` check) and a file read through it works without the schema error.

---

## Advice for whoever takes an item

- Read the plan section that covers it before changing anything; the decisions (and the ones that were rejected) are written there.
- Do not put secrets in the repository: `src/Api/appsettings.Development.json` holds local values and must not be committed; `rr.json` and `temp/` are scratch.
- The integration suites need Docker (PostgreSQL and RabbitMQ). Run all five test projects before opening a pull request.
- After changing handlers, regenerate and check the Wolverine code (`codegen write`, `scripts/check-generated-code.sh`).
- Files use CRLF in this repository; keep line endings when editing with scripts.
- Treat identifiers, DNs, sAMAccountName and `reason` as sensitive: do not log them or the payloads.
- Pull-request review comments (Sourcery) have been right most of the time; check each one against the code before declining it.

---

## Done

- Phase 0 · spikes and plan results.
- Phase 1 · intent store, outbox, publishing, circuit breaker, health and metrics (PR #16).
- Phase 2 · reconciler, lease heartbeat, previous-state snapshots, retention (PR #17).
- Phase 3 · consumer guide, JSON Schemas, reference consumer, `ldap_cache_invalidation_failures` (PR #18).
