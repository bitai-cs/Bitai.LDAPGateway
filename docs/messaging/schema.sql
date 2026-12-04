-- Intent table of Bitai.LDAPGateway (PostgreSQL). Idempotent. Keep in sync with IntentSchema.CreateScript (a unit test checks it).
-- Replace 'ldapgateway' with MessageStore:Schema if you changed it. The Wolverine tables are created by Wolverine
-- (dotnet run --project src/Api -- db-apply, or MessageStore:ApplySchemaOnStartup / its own auto-build).
create schema if not exists ldapgateway;

create table if not exists ldapgateway.ldap_operation_intent (
    event_id            uuid        primary key,
    operation_id        uuid        null,
    operation           text        not null,
    profile             text        not null,
    catalog             text        not null,
    identifier_attribute text       not null,
    identifier          text        not null,
    previous_state      jsonb       null,
    expected_state      jsonb       null,
    event_payload       jsonb       not null,
    status              text        not null,
    ambiguous           boolean     not null default false,
    created_utc         timestamptz not null default now(),
    confirmed_utc       timestamptz null,
    ldap_completed_utc  timestamptz null,
    lease_token         uuid        not null,
    lease_owner         text        not null,
    lease_until_utc     timestamptz not null,
    attempt_count       integer     not null default 0,
    last_attempt_utc    timestamptz null,
    constraint ck_ldap_operation_intent_status check (status in ('Pending','Processing','Confirmed','Failed','Abandoned'))
);

create index if not exists ix_ldap_operation_intent_open_lease
    on ldapgateway.ldap_operation_intent (lease_until_utc) where status in ('Pending','Processing');
create index if not exists ix_ldap_operation_intent_status_created
    on ldapgateway.ldap_operation_intent (status, created_utc);
