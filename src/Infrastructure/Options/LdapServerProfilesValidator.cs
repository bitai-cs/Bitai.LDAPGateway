using Bitai.LDAPGateway.Infrastructure.Messaging;
using Microsoft.Extensions.Options;

namespace Bitai.LDAPGateway.Infrastructure.Options;

/// <summary>
/// Validates that every LDAP server profile has a bind password when a real directory adapter is in use and,
/// when account-event messaging is on, that its id can form a routing key segment.
/// Failure messages name the profile only and never include credential values.
/// </summary>
public sealed class LdapServerProfilesValidator : IValidateOptions<LdapServerProfilesOptions>
{
    private readonly IOptions<ServiceConnectionAdapterOptions> _adapterOptions;
    private readonly MessagingFeature _messaging;

    public LdapServerProfilesValidator(IOptions<ServiceConnectionAdapterOptions> adapterOptions, MessagingFeature? messaging = null)
    {
        _adapterOptions = adapterOptions;
        _messaging = messaging ?? new MessagingFeature(false);
    }

    public ValidateOptionsResult Validate(string? name, LdapServerProfilesOptions options)
    {
        var failures = new List<string>();

        if (_adapterOptions.Value.AdapterType == LdapAdapterType.NovellLdapAdapter)
        {
            failures.AddRange(options
                .Where(profile => string.IsNullOrWhiteSpace(profile.BindAccountPassword))
                .Select(profile => $"LDAP server profile '{profile.ProfileId}' has no BindAccountPassword. "
                    + "Supply it through an environment variable or user-secrets (see README.md)."));
        }

        if (_messaging.Enabled)
        {
            // The profile id is a routing key segment (account.{profile}.{catalog}.{action}): it must fit without escaping,
            // and two ids that differ only by case would share the same key.
            failures.AddRange(options
                .Where(profile => !AccountRoutingKey.CanFormSegment(profile.ProfileId))
                .Select(profile => $"LDAP server profile '{profile.ProfileId}' cannot be used as a routing key segment: "
                    + $"use only letters, digits, '-' or '_' (max {AccountRoutingKey.MaxSegmentLength} characters)."));

            failures.AddRange(options
                .Where(profile => !string.IsNullOrEmpty(profile.ProfileId))
                .GroupBy(profile => profile.ProfileId.ToLowerInvariant())
                .Where(group => group.Count() > 1)
                .Select(group => $"LDAP server profile ids must be unique ignoring case: '{group.Key}' is repeated."));
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
