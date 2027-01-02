using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Relay.Services;
using Xunit;

namespace Relay.Tests;

/// <summary>How a started Relay finds its split-out assemblies, its settings and its listening endpoint.</summary>
public sealed class StartupTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-startup-" + Guid.NewGuid().ToString("N"));

    public StartupTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public void AssembliesMissingFromTheAppAreLoadedFromTheSearchPath()
    {
        var name = "RelayResolverProbe" + Guid.NewGuid().ToString("N");
        var folder = Directory.CreateDirectory(Path.Combine(_directory, "lib")).FullName;
        Compile(name, "public static class Probe { public static string Answer() => \"from the search path\"; }",
                Path.Combine(folder, name + ".dll"));

        var context = new AssemblyLoadContext(name, isCollectible: true);
        Assert.Throws<FileNotFoundException>(() => context.LoadFromAssemblyName(new AssemblyName(name)));

        ExternalAssemblies.Register(context, string.Join(Path.PathSeparator, Path.Combine(_directory, "missing"), folder));
        var assembly = context.LoadFromAssemblyName(new AssemblyName(name));

        Assert.Equal(Path.Combine(folder, name + ".dll"), assembly.Location);
        Assert.Equal("from the search path", assembly.GetType("Probe")!.GetMethod("Answer")!.Invoke(null, null));
        context.Unload();
    }

    [Fact]
    public void LaterSettingsSourcesWin()
    {
        var app = Directory.CreateDirectory(Path.Combine(_directory, "app")).FullName;
        var home = Directory.CreateDirectory(Path.Combine(_directory, "home")).FullName;
        File.WriteAllText(Path.Combine(app, "appsettings.json"), """{ "Probe": { "A": "defaults", "B": "defaults", "C": "defaults", "D": "defaults" } }""");
        File.WriteAllText(Path.Combine(home, RelaySettings.FileName), """{ "Probe": { "B": "relay.json", "C": "relay.json", "D": "relay.json" } }""");

        var variable = "RelayStartupProbe" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable($"{variable}__C", "environment");
        Environment.SetEnvironmentVariable($"{variable}__D", "environment");
        try
        {
            var configuration = new ConfigurationManager();
            var args = new[] { $"--{variable}:D=command line" };
            RelaySettings.AddSources(configuration, app, home, development: false, args);
            File.WriteAllText(Path.Combine(app, "appsettings.json"), "{}"); // read once; the later write must not matter

            Assert.Equal("defaults", configuration["Probe:A"]);
            Assert.Equal("relay.json", configuration["Probe:B"]);
            Assert.Equal("environment", configuration[$"{variable}:C"]);
            Assert.Equal("command line", configuration[$"{variable}:D"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable($"{variable}__C", null);
            Environment.SetEnvironmentVariable($"{variable}__D", null);
        }
    }

    [Fact]
    public async Task TheServerSectionSetsAddressAndPort()
    {
        var port = FreePort();
        await using var app = await ServeAsync(new() { ["Server:Address"] = "127.0.0.1", ["Server:Port"] = port.ToString() }, null);

        using var client = new HttpClient();
        Assert.Equal("relay", await client.GetStringAsync($"http://127.0.0.1:{port}/"));
    }

    [Fact]
    public async Task ThePortOptionOverridesTheServerSection()
    {
        var configured = FreePort();
        var requested = FreePort();
        await using var app = await ServeAsync(new() { ["Server:Address"] = "127.0.0.1", ["Server:Port"] = configured.ToString() }, requested);

        using var client = new HttpClient();
        Assert.Equal("relay", await client.GetStringAsync($"http://127.0.0.1:{requested}/"));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync($"http://127.0.0.1:{configured}/"));
    }

    [Fact]
    public async Task APemCertificateAndKeyServeHttps()
    {
        using var certificate = SelfSigned();
        var certificatePath = Path.Combine(_directory, "relay.pem");
        var keyPath = Path.Combine(_directory, "relay.key");
        File.WriteAllText(certificatePath, certificate.ExportCertificatePem());
        File.WriteAllText(keyPath, certificate.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem());

        var port = FreePort();
        await using var app = await ServeAsync(new()
        {
            ["Server:Address"] = "127.0.0.1", ["Server:Port"] = port.ToString(),
            ["Server:Certificate"] = certificatePath, ["Server:CertificateKey"] = keyPath
        }, null);

        Assert.Equal("relay", await HttpsGetAsync(port, certificate.Thumbprint));
    }

    [Fact]
    public async Task APasswordProtectedPfxServesHttps()
    {
        using var certificate = SelfSigned();
        var pfxPath = Path.Combine(_directory, "relay.pfx");
        File.WriteAllBytes(pfxPath, certificate.Export(X509ContentType.Pfx, "secret"));

        var port = FreePort();
        await using var app = await ServeAsync(new()
        {
            ["Server:Address"] = "127.0.0.1", ["Server:Port"] = port.ToString(),
            ["Server:Certificate"] = pfxPath, ["Server:CertificatePassword"] = "secret"
        }, null);

        Assert.Equal("relay", await HttpsGetAsync(port, certificate.Thumbprint));
    }

    [Fact]
    public void AMissingCertificateStopsStartupWithItsPath()
    {
        var builder = WebApplication.CreateBuilder();
        var missing = Path.Combine(_directory, "nowhere.pem");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Server:Certificate"] = missing });

        var error = Assert.Throws<InvalidOperationException>(() => ServerEndpoint.Configure(builder, null));
        Assert.Contains(missing, error.Message);
    }

    private static async Task<WebApplication> ServeAsync(Dictionary<string, string?> settings, int? portOverride)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
        ServerEndpoint.Configure(builder, portOverride);
        var app = builder.Build();
        app.MapGet("/", () => "relay");
        await app.StartAsync();
        return app;
    }

    private static async Task<string> HttpsGetAsync(int port, string thumbprint)
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == thumbprint
        };
        using var client = new HttpClient(handler);
        return await client.GetStringAsync($"https://127.0.0.1:{port}/");
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=relay.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        // Round-trip through PFX so the private key is usable by the TLS stack on every platform.
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void Compile(string assemblyName, string source, string path)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is "System.Runtime.dll" or "System.Private.CoreLib.dll")
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create(assemblyName, [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }
}
