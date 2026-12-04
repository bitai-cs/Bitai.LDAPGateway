using System.Text.RegularExpressions;
using Bitai.LDAPGateway.Domain.Enums;

namespace Bitai.LDAPGateway.Infrastructure.Messaging;

/// <summary>
/// Builds the topic routing key <c>account.{profile}.{catalog}.{action}</c>. The key is part of the public contract:
/// changing it is a breaking change.
/// </summary>
/// <remarks>
/// The dot separates topic words and keys are limited to 255 bytes, so every segment is lower-case and restricted to
/// <c>[a-z0-9-_]</c>. A profile that cannot form a valid segment is rejected at startup instead of being escaped,
/// because escaping could make two profiles collide.
/// </remarks>
public static partial class AccountRoutingKey
{
    public const string Prefix = "account";
    public const int MaxSegmentLength = 64;

    public const string Created = "created";
    public const string Disabled = "disabled";
    public const string PasswordChanged = "password-changed";
    public const string Deleted = "deleted";

    [GeneratedRegex("^[a-z0-9_-]+$")]
    private static partial Regex SegmentPattern();

    /// <summary>True when the lower-cased value can be used as a routing key segment.</summary>
    public static bool CanFormSegment(string? value) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= MaxSegmentLength
        && SegmentPattern().IsMatch(value.ToLowerInvariant());

    public static string Build(string profile, CatalogType catalogType, string action)
    {
        if (!CanFormSegment(profile))
        {
            throw new ArgumentException("The server profile cannot form a valid routing key segment.", nameof(profile));
        }

        return $"{Prefix}.{profile.ToLowerInvariant()}.{catalogType.ToString().ToLowerInvariant()}.{action}";
    }
}
