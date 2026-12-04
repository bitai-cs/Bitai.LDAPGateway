namespace Bitai.LDAPGateway.Infrastructure.Messaging.Intents;

/// <summary>DDL of the intent table. The same script is published in docs/messaging for environments that apply the schema outside the app.</summary>
public static class IntentSchema
{
    public const string TableName = "ldap_operation_intent";

    public static class Status
    {
        public const string Pending = "Pending";
        public const string Processing = "Processing";
        public const string Confirmed = "Confirmed";
        public const string Failed = "Failed";
        public const string Abandoned = "Abandoned";
    }

    /// <summary>Idempotent script. <paramref name="schema"/> must be a validated lower-case identifier.</summary>
    public static string CreateScript(string schema) => $"""
        create schema if not exists {schema};

        create table if not exists {schema}.{TableName} (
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
            constraint ck_{TableName}_status check (status in ('Pending','Processing','Confirmed','Failed','Abandoned'))
        );

        create index if not exists ix_{TableName}_open_lease
            on {schema}.{TableName} (lease_until_utc) where status in ('Pending','Processing');
        create index if not exists ix_{TableName}_status_created
            on {schema}.{TableName} (status, created_utc);
        """;
}
