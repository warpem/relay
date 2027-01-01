namespace Relay.Services;

/// <summary>
/// Single sign-on through an OpenID Connect provider, read from the "Sso" section of relay.json. Setting
/// <see cref="Authority"/> replaces Relay's own accounts with sign-in through the provider.
/// </summary>
public class SsoConfiguration
{
    public const string Section = "Sso";

    private static readonly string[] DefaultScopes = ["openid", "profile"];

    /// <summary>The provider's issuer URL, which serves /.well-known/openid-configuration.</summary>
    public string Authority { get; init; } = "";

    /// <summary>The client ID registered for Relay at the provider. Relay is a public client without a secret.</summary>
    public string ClientId { get; init; } = "";

    /// <summary>Requested scopes, always including openid.</summary>
    public IReadOnlyList<string> Scopes { get; init; } = DefaultScopes;

    public bool Enabled => !string.IsNullOrWhiteSpace(Authority);

    public static SsoConfiguration Load(IConfiguration configuration)
    {
        RejectRetiredSettings(configuration);

        var section = configuration.GetSection(Section);
        var authority = section["Authority"]?.Trim() ?? "";
        var clientId = section["ClientId"]?.Trim() ?? "";
        if (authority.Length > 0 && clientId.Length == 0)
            throw new InvalidOperationException(
                "relay.json sets Sso:Authority but not Sso:ClientId, the client ID registered for Relay at the identity provider.");

        var configured = (section.GetSection("Scopes").Get<string[]>() ?? [])
            .Select(scope => scope.Trim())
            .Where(scope => scope.Length > 0)
            .ToArray();
        var scopes = configured.Length > 0 ? configured : DefaultScopes;

        return new SsoConfiguration
        {
            Authority = authority,
            ClientId = clientId,
            Scopes = scopes.Prepend("openid").Distinct().ToArray()
        };
    }

    // The retired settings built endpoint addresses from a base URL and hand-written paths. For Cognito that base URL
    // is not the issuer that discovery needs, so the settings are rejected with instructions instead of translated.
    private static void RejectRetiredSettings(IConfiguration configuration)
    {
        var retiredAuthority = configuration["AuthService:Authority"]?.Trim() ?? "";
        var retiredSso = string.Equals(configuration["Authentication:AuthenticationType"], "sso", StringComparison.OrdinalIgnoreCase);
        if (!retiredSso && retiredAuthority.Length == 0)
            return;

        var clientId = configuration["AuthService:ClientId"]?.Trim();
        throw new InvalidOperationException(
            "relay.json configures single sign-on with the retired \"Authentication\" and \"AuthService\" sections. " +
            "Replace both with:\n" +
            $"  \"Sso\": {{ \"Authority\": \"<issuer URL>\", \"ClientId\": \"{(string.IsNullOrEmpty(clientId) ? "<client ID>" : clientId)}\" }}\n" +
            "Authority is the identity provider's issuer URL, the address that serves /.well-known/openid-configuration: " +
            "the realm URL for Keycloak, https://cognito-idp.<region>.amazonaws.com/<user pool ID> for Cognito" +
            (retiredAuthority.Length > 0 ? $" (the retired Authority was {retiredAuthority})" : "") + ". " +
            "Copy Scopes if you changed them; Relay finds the endpoints itself.");
    }
}
