using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Refund.Configuration;
using Refund.DataModel;
using Refund.Jobs;
using Refund.Services;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;
using Relay.Controllers;
using Relay.Pages;
using Relay.Services;
using Xunit;

namespace Relay.Tests;

/// <summary>The first account needs the token from the setup link, which Relay issues while it has no accounts.</summary>
[Collection("JobTypes")]
public class SetupLinkTests
{
    [Fact]
    public async Task TheFirstAccountNeedsTheSetupToken()
    {
        await using var h = await Harness.StartAsync();

        var refused = await h.RegisterAsync("admin", "guessed");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Empty(h.Manager.Users);

        await h.Link.IssueAsync(h.Services, NullLogger.Instance);
        var url = File.ReadAllText(h.Link.FilePath).Trim();
        var token = url[(url.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length)..];
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(h.Link.FilePath));

        var created = await h.RegisterAsync("admin", Uri.UnescapeDataString(token));
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        Assert.Equal(UserRole.Admin, h.Manager.FindUser("admin").Role);
        Assert.False(File.Exists(h.Link.FilePath));

        var reused = await h.RegisterAsync("second", Uri.UnescapeDataString(token));
        Assert.Equal(HttpStatusCode.BadRequest, reused.StatusCode);
    }

    [Fact]
    public async Task UsernamesAreCheckedOnTheServerWithoutSpendingTheToken()
    {
        await using var h = await Harness.StartAsync();
        await h.Link.IssueAsync(h.Services, NullLogger.Instance);
        var url = File.ReadAllText(h.Link.FilePath).Trim();
        var token = Uri.UnescapeDataString(url[(url.IndexOf("?token=", StringComparison.Ordinal) + "?token=".Length)..]);

        var refused = await h.RegisterAsync("x;touch y", token);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Empty(h.Manager.Users);

        var created = await h.RegisterAsync("admin", token);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
    }

    [Fact]
    public async Task EachStartInvalidatesTheEarlierLinks()
    {
        await using var h = await Harness.StartAsync();

        await h.Link.IssueAsync(h.Services, NullLogger.Instance);
        var first = File.ReadAllText(h.Link.FilePath).Trim();
        await h.Link.IssueAsync(h.Services, NullLogger.Instance);
        var second = File.ReadAllText(h.Link.FilePath).Trim();

        Assert.NotEqual(first, second);
        var earlier = Uri.UnescapeDataString(first[(first.IndexOf("?token=", StringComparison.Ordinal) + 7)..]);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.RegisterAsync("admin", earlier)).StatusCode);
    }

    [Fact]
    public async Task NoLinkOnceAccountsExist()
    {
        await using var h = await Harness.StartAsync();
        await h.Manager.CreateUser(new User { Username = "admin", Role = UserRole.Admin });
        File.WriteAllText(h.Link.FilePath, "stale");

        await h.Link.IssueAsync(h.Services, NullLogger.Instance);

        Assert.False(File.Exists(h.Link.FilePath));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-setup-" + Guid.NewGuid().ToString("N"));
        private WebApplication _app = null!;
        private HttpClient _client = null!;

        public DataManager Manager { get; private set; } = null!;
        public SetupLink Link { get; private set; } = null!;
        public IServiceProvider Services => _app.Services;

        public static async Task<Harness> StartAsync()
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
            h.Link = new SetupLink(h._directory);

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(h.Manager);
            builder.Services.AddSingleton(new SsoConfiguration());
            builder.Services.AddSingleton(relayConfig);
            builder.Services.AddSingleton<SecurityTokenService>();
            builder.Services.AddSingleton(h.Link);
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();

            h._app = builder.Build();
            h._app.MapControllers();
            await h._app.StartAsync();
            h._client = h._app.GetTestClient();
            return h;
        }

        public Task<HttpResponseMessage> RegisterAsync(string username, string token) =>
            _client.PostAsJsonAsync("/register", new RegistrationRequest
            {
                Username = username,
                Name = "Test User",
                Email = $"{username}@example.org",
                Password = "correct horse",
                SecurityToken = token
            });

        public async ValueTask DisposeAsync()
        {
            try
            {
                _client?.Dispose();
                if (_app != null) await _app.DisposeAsync();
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
}
