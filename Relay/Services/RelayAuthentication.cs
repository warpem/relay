using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Refund.DataModel;
using Refund.Services.Core.DataManager;

namespace Relay.Services;

/// <summary>
/// Signs users into Relay's authentication cookie, with their Relay password or through an OpenID Connect provider.
/// </summary>
public static class RelayAuthentication
{
    public const string SsoScheme = "sso";

    /// <summary>Relay's redirect URI at the provider is this path under Relay's address.</summary>
    public const string SsoCallbackPath = "/sso-callback";

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <summary>The cookie principal for a Relay user. The rest of Relay identifies users by its name claim.</summary>
    public static ClaimsPrincipal CreatePrincipal(string username) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, username)], CookieAuthenticationDefaults.AuthenticationScheme));

    /// <summary>
    /// Adds sign-in through the provider when SSO is configured: authorization code flow with PKCE, state and nonce,
    /// endpoints and signing keys from the provider's discovery document.
    /// </summary>
    public static AuthenticationBuilder AddRelaySso(this AuthenticationBuilder builder, SsoConfiguration sso)
    {
        if (!sso.Enabled)
            return builder;

        return builder.AddOpenIdConnect(SsoScheme, options =>
        {
            options.Authority = sso.Authority;
            options.ClientId = sso.ClientId;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.UsePkce = true;
            options.CallbackPath = SsoCallbackPath;
            options.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.Scope.Clear();
            foreach (var scope in sso.Scopes)
                options.Scope.Add(scope);

            // Claims keep the provider's names (preferred_username, cognito:username, ...); only the ID token is read.
            options.MapInboundClaims = false;
            options.GetClaimsFromUserInfoEndpoint = false;
            options.SaveTokens = false;

            // The provider returns to the callback with a top-level GET, which carries SameSite=Lax cookies. The default
            // form_post response needs SameSite=None cookies, which browsers accept only as Secure, so a plain-HTTP
            // installation could never finish a sign-in.
            options.ResponseMode = OpenIdConnectResponseMode.Query;
            options.CorrelationCookie.SameSite = SameSiteMode.Lax;
            options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.NonceCookie.SameSite = SameSiteMode.Lax;
            options.NonceCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

            options.Events.OnTokenValidated = context =>
            {
                if (Username(context.Principal) == null)
                    context.Fail("The ID token has no username claim.");
                return Task.CompletedTask;
            };
            // TokenValidated runs before the handler checks the nonce, so accounts are created only here, once the
            // sign-in has passed every check.
            options.Events.OnTicketReceived = SignInRelayUser;
            options.Events.OnRemoteFailure = context =>
            {
                Logger(context.HttpContext).LogError(context.Failure, "SSO sign-in failed");
                context.Response.Redirect("/login?error=sso");
                context.HandleResponse();
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToIdentityProviderForSignOut = context =>
            {
                // Relay keeps no ID token to send as id_token_hint, so the provider identifies Relay by its client ID.
                // Cognito's end-session endpoint ignores post_logout_redirect_uri and returns to logout_uri instead.
                var baseUri = BaseUri(context.Request);
                context.ProtocolMessage.ClientId = sso.ClientId;
                context.ProtocolMessage.PostLogoutRedirectUri = baseUri;
                context.ProtocolMessage.SetParameter("logout_uri", baseUri);
                return Task.CompletedTask;
            };
        });
    }

    /// <summary>
    /// The provider's discovery document, or null, logged, when it can't be read. The handler caches it, so reading it
    /// before a challenge costs nothing and lets Relay report an unreachable provider on the login page.
    /// </summary>
    public static async Task<OpenIdConnectConfiguration> ProviderConfiguration(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(SsoScheme);
        try
        {
            return await options.ConfigurationManager!.GetConfigurationAsync(context.RequestAborted);
        }
        catch (Exception e)
        {
            Logger(context).LogError(e, "Couldn't read the SSO provider's discovery document from {Authority}", options.Authority);
            return null;
        }
    }

    private static string Username(ClaimsPrincipal principal) =>
        new[] { "preferred_username", "cognito:username", "username", "sub" }
            .Select(type => principal?.FindFirst(type)?.Value)
            .FirstOrDefault(value => !string.IsNullOrEmpty(value));

    private static async Task SignInRelayUser(TicketReceivedContext context)
    {
        string Claim(string type) => context.Principal?.FindFirst(type)?.Value;
        var username = Username(context.Principal);

        // A Relay account with the same username belongs to the same person, so SSO signs into it.
        var dataManager = context.HttpContext.RequestServices.GetRequiredService<DataManager>();
        var user = dataManager.FindUser(username) ?? await dataManager.CreateUser(new User
        {
            Username = username,
            Name = Claim("name") ?? Claim("given_name") ?? "",
            Email = Claim("email") ?? "",
            Role = dataManager.Users.Any() ? UserRole.User : UserRole.Admin
        });

        context.Principal = CreatePrincipal(user.Username);
        context.Properties!.IsPersistent = false;
        context.Properties.ExpiresUtc = DateTimeOffset.UtcNow.Add(SessionLifetime);
    }

    private static string BaseUri(HttpRequest request) => $"{request.Scheme}://{request.Host}{request.PathBase}/";

    private static ILogger Logger(HttpContext context) =>
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RelayAuthentication));
}
