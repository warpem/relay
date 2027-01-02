using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Refund.Configuration;
using Refund.DataModel;
using Refund.Jobs;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Relay.Controllers;
using Relay.Services;
using Xunit;

namespace Relay.Tests;

/// <summary>
/// Single sign-on through the real controller and OpenID Connect handler, against an in-process provider that checks
/// PKCE and signs its ID tokens. Relay runs on plain HTTP, the setup that needs Lax, non-Secure correlation cookies.
/// </summary>
[Collection("JobTypes")]
public class SsoTests
{
    [Fact]
    public async Task FirstSignInCreatesTheAdminAndLaterOnesUsers()
    {
        await using var h = await Harness.StartAsync();

        h.Provider.NextUser = User("1", ("preferred_username", "alice"), ("name", "Alice Adams"), ("email", "alice@example.org"));
        var alice = h.NewBrowser();
        var (url, body) = await alice.FollowAsync("http://relay.test/start-sso");
        Assert.Equal("http://relay.test/", url.ToString());
        Assert.Equal("alice", body);

        var authorize = QueryHelpers.ParseQuery(h.Provider.LastAuthorizeQuery);
        Assert.Equal("S256", authorize["code_challenge_method"]);
        Assert.False(authorize.ContainsKey("response_mode")); // omitted: query is the code flow's default
        Assert.Equal("openid profile", authorize["scope"]);
        Assert.Equal("http://relay.test/sso-callback", authorize["redirect_uri"]);
        Assert.False(string.IsNullOrEmpty(authorize["nonce"]));
        Assert.False(string.IsNullOrEmpty(authorize["state"]));

        var admin = h.Manager.FindUser("alice");
        Assert.Equal(UserRole.Admin, admin.Role);
        Assert.Equal("Alice Adams", admin.Name);
        Assert.Equal("alice@example.org", admin.Email);

        h.Provider.NextUser = User("2", ("preferred_username", "bob"));
        Assert.Equal("bob", (await h.NewBrowser().FollowAsync("http://relay.test/start-sso")).Body);
        Assert.Equal(UserRole.User, h.Manager.FindUser("bob").Role);

        h.Provider.NextUser = User("1", ("preferred_username", "alice"));
        Assert.Equal("alice", (await h.NewBrowser().FollowAsync("http://relay.test/start-sso")).Body);
        Assert.Equal(2, h.Manager.Users.Count);
    }

    [Fact]
    public async Task ConcurrentSignInsDoNotInterfere()
    {
        await using var h = await Harness.StartAsync();

        h.Provider.NextUser = User("1", ("preferred_username", "alice"));
        var alice = h.NewBrowser();
        var aliceCallback = await alice.CallbackUrlAsync();

        h.Provider.NextUser = User("2", ("preferred_username", "bob"));
        var bob = h.NewBrowser();
        var bobCallback = await bob.CallbackUrlAsync();

        Assert.Equal("bob", (await bob.FollowAsync(bobCallback)).Body);
        Assert.Equal("alice", (await alice.FollowAsync(aliceCallback)).Body);
    }

    [Fact]
    public async Task ACallbackStartedInAnotherBrowserIsRejected()
    {
        await using var h = await Harness.StartAsync();

        h.Provider.NextUser = User("9", ("preferred_username", "mallory"));
        var callback = await h.NewBrowser().CallbackUrlAsync();

        var victim = h.NewBrowser();
        var (url, _) = await victim.FollowAsync(callback);
        Assert.Equal("http://relay.test/login?error=sso", url.ToString());
        Assert.Equal(0, h.Provider.TokenRequests);
        Assert.Null(h.Manager.FindUser("mallory"));
        Assert.Equal("", (await victim.FollowAsync("http://relay.test/")).Body);
    }

    [Fact]
    public async Task AnIdTokenForAnotherSignInIsRejected()
    {
        await using var h = await Harness.StartAsync();

        h.Provider.NextUser = User("1", ("preferred_username", "alice"));
        h.Provider.ReplaceNonce = true;
        var (url, _) = await h.NewBrowser().FollowAsync("http://relay.test/start-sso");

        Assert.Equal("http://relay.test/login?error=sso", url.ToString());
        Assert.Equal(1, h.Provider.TokenRequests);
        Assert.Empty(h.Manager.Users);
    }

    [Fact]
    public async Task AnUnreachableProviderSendsTheUserBackToTheLoginPage()
    {
        await using var h = await Harness.StartAsync();

        h.Provider.DiscoveryFails = true;
        var (url, _) = await h.NewBrowser().FollowAsync("http://relay.test/start-sso");

        Assert.Equal("http://relay.test/login?error=sso", url.ToString());
    }

    [Fact]
    public async Task SigningOutEndsTheProviderSessionWhenItHasAnEndSessionEndpoint()
    {
        await using var h = await Harness.StartAsync();

        h.Provider.NextUser = User("1", ("preferred_username", "alice"));
        var browser = h.NewBrowser();
        await browser.FollowAsync("http://relay.test/start-sso");

        var response = await browser.GetAsync("http://relay.test/process-logout");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal("https://idp.test/logout", location.GetLeftPart(UriPartial.Path));
        var query = QueryHelpers.ParseQuery(location.Query);
        Assert.Equal(FakeProvider.ClientId, query["client_id"]);
        Assert.Equal("http://relay.test/", query["post_logout_redirect_uri"]);
        Assert.Equal("http://relay.test/", query["logout_uri"]);

        Assert.Equal("", (await browser.FollowAsync("http://relay.test/")).Body);
    }

    [Fact]
    public async Task SigningOutWithoutAnEndSessionEndpointEndsOnlyTheRelaySession()
    {
        // Some providers publish no end-session endpoint. Cognito's ID tokens name the user in cognito:username.
        await using var h = await Harness.StartAsync(publishEndSession: false);

        h.Provider.NextUser = User("0f1e2d3c", ("cognito:username", "carol"));
        var browser = h.NewBrowser();
        Assert.Equal("carol", (await browser.FollowAsync("http://relay.test/start-sso")).Body);

        var response = await browser.GetAsync("http://relay.test/process-logout");
        Assert.Equal("/login", response.Headers.Location!.ToString());
        Assert.Equal("", (await browser.FollowAsync("http://relay.test/")).Body);
    }

    [Fact]
    public void RetiredSettingsAreRejectedWithTheReplacement()
    {
        var error = Assert.Throws<InvalidOperationException>(() => SsoConfiguration.Load(Config(
            ("Authentication:AuthenticationType", "sso"),
            ("AuthService:Authority", "https://example.auth.us-east-1.amazoncognito.com"),
            ("AuthService:ClientId", "abc123"),
            ("AuthService:TokenPath", "/oauth2/token"))));

        Assert.Contains("\"Sso\": { \"Authority\": \"<issuer URL>\", \"ClientId\": \"abc123\" }", error.Message);
        Assert.Contains("https://cognito-idp.<region>.amazonaws.com/<user pool ID>", error.Message);
        Assert.Contains("https://example.auth.us-east-1.amazoncognito.com", error.Message);
    }

    [Fact]
    public void NativeAccountsNeedNoSsoSettings()
    {
        Assert.False(SsoConfiguration.Load(Config(("Authentication:AuthenticationType", "native"))).Enabled);
        Assert.False(SsoConfiguration.Load(Config()).Enabled);
    }

    [Fact]
    public void AnAuthorityNeedsAClientId()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            SsoConfiguration.Load(Config(("Sso:Authority", "https://sso.example.org/realms/cryoem"))));
        Assert.Contains("Sso:ClientId", error.Message);
    }

    [Fact]
    public void ScopesAlwaysIncludeOpenId()
    {
        var configured = SsoConfiguration.Load(Config(
            ("Sso:Authority", "https://sso.example.org/realms/cryoem"), ("Sso:ClientId", "relay"),
            ("Sso:Scopes:0", "profile"), ("Sso:Scopes:1", "email")));
        Assert.Equal(["openid", "profile", "email"], configured.Scopes);

        var defaults = SsoConfiguration.Load(Config(("Sso:Authority", "https://sso.example.org/realms/cryoem"), ("Sso:ClientId", "relay")));
        Assert.Equal(["openid", "profile"], defaults.Scopes);
    }

    private static Dictionary<string, object> User(string sub, params (string Type, string Value)[] claims)
    {
        var user = new Dictionary<string, object> { ["sub"] = sub };
        foreach (var (type, value) in claims)
            user[type] = value;
        return user;
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-sso-" + Guid.NewGuid().ToString("N"));
        private WebApplication _relay = null!;

        public FakeProvider Provider { get; private set; } = null!;
        public DataManager Manager { get; private set; } = null!;

        public static async Task<Harness> StartAsync(bool publishEndSession = true)
        {
            if (Job.Types.Count == 0)
                Job.PopulateStatic();

            var h = new Harness();
            Directory.CreateDirectory(h._directory);
            var relayConfig = new RelayConfiguration
            {
                UsersPath = Path.Combine(h._directory, "users.relay"),
                ProjectsPath = Path.Combine(h._directory, "projects.relay"),
                QueuesPath = Path.Combine(h._directory, "queues.relay"),
                TokensPath = Path.Combine(h._directory, "tokens.relay")
            };
            h.Manager = new DataManager(relayConfig);
            h.Provider = await FakeProvider.StartAsync(publishEndSession);

            var sso = new SsoConfiguration { Authority = FakeProvider.Issuer, ClientId = FakeProvider.ClientId };
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(h.Manager);
            builder.Services.AddSingleton(sso);
            builder.Services.AddSingleton(relayConfig);
            builder.Services.AddSingleton<SecurityTokenService>();
            builder.Services.AddSingleton(new SetupLink(h._directory));
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                   .AddCookie()
                   .AddRelaySso(sso);
            builder.Services.Configure<OpenIdConnectOptions>(RelayAuthentication.SsoScheme,
                options => options.BackchannelHttpHandler = h.Provider.Server.CreateHandler());

            h._relay = builder.Build();
            h._relay.UseAuthentication();
            h._relay.MapControllers();
            h._relay.MapGet("/", (HttpContext context) => context.User.Identity?.Name ?? "");
            await h._relay.StartAsync();
            h._relay.GetTestServer().BaseAddress = new Uri("http://relay.test/");
            return h;
        }

        public Browser NewBrowser() => new(new Dictionary<string, HttpMessageHandler>
        {
            ["relay.test"] = _relay.GetTestServer().CreateHandler(),
            ["idp.test"] = Provider.Server.CreateHandler()
        });

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_relay != null) await _relay.DisposeAsync();
                if (Provider != null) await Provider.DisposeAsync();
                if (Manager != null) await Manager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (Manager != null)
                {
                    Field<DataRepository>(Manager, "_dataRepository").Dispose();
                    Field<UserRepository>(Manager, "_userRepository").Dispose();
                }
                Directory.Delete(_directory, recursive: true);
            }
        }

        private static T Field<T>(object target, string name) =>
            (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    }

    /// <summary>A browser with its own cookies, reaching Relay and the provider through their test servers.</summary>
    private sealed class Browser(Dictionary<string, HttpMessageHandler> hosts)
    {
        private readonly CookieContainer _cookies = new();

        public async Task<HttpResponseMessage> GetAsync(string url)
        {
            var uri = new Uri(url);
            using var invoker = new HttpMessageInvoker(hosts[uri.Host], disposeHandler: false);
            var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var cookies = _cookies.GetCookieHeader(uri);
            if (cookies.Length > 0)
                request.Headers.Add("Cookie", cookies);

            var response = await invoker.SendAsync(request, CancellationToken.None);
            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
                foreach (var setCookie in setCookies)
                    _cookies.SetCookies(uri, setCookie);
            return response;
        }

        /// <summary>Follows redirects and returns the final address and body.</summary>
        public async Task<(Uri Url, string Body)> FollowAsync(string url)
        {
            var uri = new Uri(url);
            for (var hop = 0; hop < 10; hop++)
            {
                var response = await GetAsync(uri.ToString());
                if ((int)response.StatusCode is < 300 or >= 400)
                    return (uri, await response.Content.ReadAsStringAsync());
                uri = new Uri(uri, response.Headers.Location!);
            }
            throw new InvalidOperationException("Too many redirects");
        }

        /// <summary>Starts a sign-in and stops where the provider sends the browser back to Relay's callback.</summary>
        public async Task<string> CallbackUrlAsync()
        {
            var toProvider = await GetAsync("http://relay.test/start-sso");
            var toCallback = await GetAsync(toProvider.Headers.Location!.ToString());
            var callback = toCallback.Headers.Location!.ToString();
            Assert.StartsWith("http://relay.test/sso-callback?", callback);
            return callback;
        }
    }

    /// <summary>
    /// A minimal OpenID Connect provider: discovery, signing keys, authorization with PKCE, and a token endpoint that
    /// issues RS256-signed ID tokens. Its token responses carry no refresh token, which Relay must not need.
    /// </summary>
    private sealed class FakeProvider : IAsyncDisposable
    {
        public const string Issuer = "https://idp.test";
        public const string ClientId = "relay";

        private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test" };
        private readonly ConcurrentDictionary<string, Grant> _grants = new();
        private WebApplication _app = null!;

        public TestServer Server { get; private set; } = null!;
        public Dictionary<string, object> NextUser { get; set; } = new();
        public bool ReplaceNonce { get; set; }
        public bool DiscoveryFails { get; set; }
        public string LastAuthorizeQuery { get; private set; } = "";
        public int TokenRequests;

        private sealed record Grant(string Nonce, string Challenge, string RedirectUri, Dictionary<string, object> User);

        public static async Task<FakeProvider> StartAsync(bool publishEndSession)
        {
            var provider = new FakeProvider();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            var app = builder.Build();

            app.MapGet("/.well-known/openid-configuration", () =>
            {
                if (provider.DiscoveryFails)
                    return Results.StatusCode(503);
                var document = new Dictionary<string, object>
                {
                    ["issuer"] = Issuer,
                    ["authorization_endpoint"] = $"{Issuer}/authorize",
                    ["token_endpoint"] = $"{Issuer}/token",
                    ["jwks_uri"] = $"{Issuer}/jwks",
                    ["response_types_supported"] = new[] { "code" },
                    ["subject_types_supported"] = new[] { "public" },
                    ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
                    ["code_challenge_methods_supported"] = new[] { "S256" }
                };
                if (publishEndSession)
                    document["end_session_endpoint"] = $"{Issuer}/logout";
                return Results.Json(document);
            });

            app.MapGet("/jwks", () =>
            {
                var parameters = provider._key.Rsa.ExportParameters(false);
                return Results.Json(new
                {
                    keys = new[]
                    {
                        new
                        {
                            kty = "RSA", use = "sig", alg = "RS256", kid = provider._key.KeyId,
                            n = Base64UrlEncoder.Encode(parameters.Modulus), e = Base64UrlEncoder.Encode(parameters.Exponent)
                        }
                    }
                });
            });

            app.MapGet("/authorize", (HttpRequest request) =>
            {
                provider.LastAuthorizeQuery = request.QueryString.Value ?? "";
                var query = request.Query;
                if (query["client_id"] != ClientId || query["response_type"] != "code" || query["code_challenge_method"] != "S256")
                    return Results.BadRequest();

                var code = Guid.NewGuid().ToString("N");
                provider._grants[code] = new Grant(query["nonce"]!, query["code_challenge"]!, query["redirect_uri"]!, provider.NextUser);
                return Results.Redirect(QueryHelpers.AddQueryString(query["redirect_uri"]!,
                    new Dictionary<string, string?> { ["code"] = code, ["state"] = query["state"] }));
            });

            app.MapPost("/token", async (HttpRequest request) =>
            {
                Interlocked.Increment(ref provider.TokenRequests);
                var form = await request.ReadFormAsync();
                if (!provider._grants.TryRemove(form["code"].ToString(), out var grant)
                    || form["client_id"] != ClientId
                    || form["redirect_uri"] != grant.RedirectUri
                    || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != grant.Challenge)
                    return Results.Json(new { error = "invalid_grant" }, statusCode: 400);

                var claims = new Dictionary<string, object>(grant.User)
                {
                    ["nonce"] = provider.ReplaceNonce ? "nonce-of-another-sign-in" : grant.Nonce
                };
                var idToken = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = Issuer,
                    Audience = ClientId,
                    Claims = claims,
                    IssuedAt = DateTime.UtcNow,
                    NotBefore = DateTime.UtcNow,
                    Expires = DateTime.UtcNow.AddMinutes(5),
                    SigningCredentials = new SigningCredentials(provider._key, SecurityAlgorithms.RsaSha256)
                });
                return Results.Json(new { access_token = "opaque", token_type = "Bearer", expires_in = 300, id_token = idToken });
            });

            await app.StartAsync();
            provider._app = app;
            provider.Server = app.GetTestServer();
            provider.Server.BaseAddress = new Uri(Issuer + "/");
            return provider;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }
}
