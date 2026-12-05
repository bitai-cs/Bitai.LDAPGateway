using System.Text.RegularExpressions;

namespace Bitai.LDAPGateway.Infrastructure.Messaging.Intents;

/// <summary>
/// Schema names cannot be sent as SQL parameters, so they are interpolated into the statements. This is the single place
/// that makes that safe: the name must be a plain lower-case identifier (the same rule the options validator applies at
/// startup) and is returned double-quoted. Everything else in the statements travels as parameters.
/// </summary>
public static partial class SqlIdentifier
{
    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex Pattern();

    public static bool IsValid(string? name) => name is not null && Pattern().IsMatch(name);

    /// <summary>Returns <c>"name"</c>; throws for anything that is not a plain identifier.</summary>
    public static string Quote(string name) =>
        IsValid(name) ? $"\"{name}\"" : throw new ArgumentException("Not a valid schema or table identifier.", nameof(name));

    /// <summary>Quoted <c>"schema"."table"</c>.</summary>
    public static string Qualify(string schema, string table) => $"{Quote(schema)}.{Quote(table)}";
}
