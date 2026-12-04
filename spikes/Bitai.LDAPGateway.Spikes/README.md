# Bitai.LDAPGateway.Spikes

Throw-away console project with the **Phase 0 spikes** that validated the RabbitMQ/Wolverine design in
[`sdd/spec-20261202-rabbitmq/plan.md`](../../sdd/spec-20261202-rabbitmq/plan.md). The results live in section 15 of that plan;
this project is only the reproducible evidence. It is **not** part of the solution and must not ship.

## Spikes

| Mode | File | What it checks |
|---|---|---|
| *(no flag)* | `Program.cs` | **S1** – intent + Wolverine outbox in one PostgreSQL transaction: rollback, commit without flush, commit + flush. Uses the developer RabbitMQ. |
| `--s1b` | `S1b.cs` | **S1b** – broker outage, alternate exchange for unroutable events, quorum queues. Disposable broker (Testcontainers). |
| `--s2` | `S2.cs` | **S2/S2b** – real directory behaviour through `Bitai.LDAPHelper` (create, duplicate, password variants, disable, delete). |
| `--s2raw` | `S2.cs` | Raw LDAP `pwdLastSet=0` / must-change behaviour (see `pending_tasks.md` PT-1). |
| `--s3` | `S3.cs` | **S3** – lease + heartbeat + fencing + handler precedence with 4 handlers and 3 reconcilers (about 2 min). |
| `--s4 [N] [--tuned]` | `S4.cs` | **S4** – Outbox backlog of N events (default 100000) while the broker is down, restart recovery, drain rate, monitoring query cost. `--tuned` applies the Wolverine durability settings adopted in the plan. |
| `--recover` | `Program.cs` | Persisted unsent row is delivered after a host restart. |
| `--durability` | `Program.cs` | Prints Wolverine `DurabilitySettings` defaults. |
| `--reflect`, `--reflect2` | `Program.cs` | Reflection helpers used to discover Wolverine's shared-transaction API. `--reflect3` is broken; ignore it. |

## Prerequisites

- .NET SDK 10, Docker (Testcontainers starts the disposable brokers in S1b/S4).
- PostgreSQL where the user can `CREATE SCHEMA`. Spikes create and drop their own schemas (`spike_s1`, `spike_s1b`, `spike_s3`,
  `spike_s4` and `*_wolverine`) and touch nothing else.
- RabbitMQ (S1 and `--recover` only) and a directory server (S2 only), both **disposable test environments**.
- S1b and S4 bind fixed host ports: 5673/15673 and 5674/15674. Free them first.

## Configuration (user-secrets, never committed)

`UserSecretsId` is set in the csproj. Required keys:

```
dotnet user-secrets set "Postgres:ConnectionString" "<npgsql connection string>"
dotnet user-secrets set "RabbitMq:Uri"              "amqp://<user>:<password>@localhost:5672/<vhost>"
dotnet user-secrets set "Ad:Host"            "<host>"
dotnet user-secrets set "Ad:Port"            "636"
dotnet user-secrets set "Ad:BindAccountName" "DOMAIN\\user"   # DOMAIN\user, see below
dotnet user-secrets set "Ad:User"            "<user principal name>"
dotnet user-secrets set "Ad:Password"        "<password>"
dotnet user-secrets set "Ad:BaseDn"          "DC=...,DC=..."
dotnet user-secrets set "Ad:TestOu"          "OU=...,DC=...,DC=..."
```

## Run

```
dotnet run -- --s3
dotnet run -- --s4 5000 --tuned        # quick sanity run
dotnet run -- --s4 100000 --tuned      # full run, about 10 minutes
```

If the build fails, `dotnet run --no-build` silently runs the previous binary: build first and check for errors.

## Things worth knowing

- **LDAP bind**: the Novell adapter authenticates only with `DOMAIN\user`; a UPN gives "Invalid Credentials" (pending task PT-2).
- **S2 side effects**: creates and removes accounts named `spk_s2_*` in `Ad:TestOu`. A failed run can leave one behind; delete it manually.
- **S4 caveats**: the `body` column of `wolverine_outgoing_envelopes` is a binary envelope, not JSON. The oldest-message age comes from the
  envelope `id` prefix (creation ticks); this is an undocumented Wolverine behaviour, so Phase 1 needs a regression test.
- **Wolverine defaults drain slowly** (about 19 events/s after a restart with a backlog). The tuned values in S4 reach about 1,200 events/s.
- **Dynamic code generation** needs `WolverineFx.RuntimeCompilation`; production uses static pre-generated types instead.
- S3 simulates LDAP latency with a delay and the lease with a compressed clock (30 s); it validates the logic, not real directory timings.
