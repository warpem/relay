using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Refund.Services;
using Refund.Services.Core.DataManager;

namespace Relay.Services;

/// <summary>
/// The one-time link that creates the first account. While Relay has no accounts and uses its own, every start issues
/// a fresh registration token, logs the link and writes it to setup-url in the working directory, where the relay
/// command picks it up. Creating the first account deletes the file.
/// </summary>
public class SetupLink(string directory)
{
    public const string FileName = "setup-url";

    /// <summary>Logged once Relay accepts requests and any setup link exists; the relay command waits for it.</summary>
    public const string ReadyMessage = "Relay is ready";

    public string FilePath { get; } = Path.Combine(directory, FileName);

    public async Task IssueAsync(IServiceProvider services, ILogger logger)
    {
        var dataManager = services.GetRequiredService<DataManager>();
        if (dataManager.Users.Any() || services.GetRequiredService<SsoConfiguration>().Enabled)
        {
            Delete();
            return;
        }

        // Without accounts nobody can have issued the remaining tokens, so only the new link stays valid.
        var tokens = services.GetRequiredService<SecurityTokenService>();
        await tokens.InvalidateAllTokens();
        var token = await tokens.GenerateToken(null);

        var url = $"{BaseUrl(services)}/login?token={Uri.EscapeDataString(token.Token)}";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var writer = new StreamWriter(FilePath, options))
            await writer.WriteLineAsync(url);

        logger.LogWarning("No accounts yet. Open {SetupUrl} to create the administrator account", url);
    }

    public void Delete()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (IOException)
        {
        }
    }

    private static string BaseUrl(IServiceProvider services)
    {
        var addresses = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses
                        ?? Array.Empty<string>();
        var address = addresses.FirstOrDefault(a => a.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                      ?? addresses.FirstOrDefault()
                      ?? "http://localhost:5000";
        var uri = new Uri(address.Replace("://+", "://0.0.0.0").Replace("://*", "://0.0.0.0"));

        // A wildcard address is no use in a browser: name the machine instead.
        var host = uri.Host is "0.0.0.0" or "[::]" or "::" ? MachineName() : uri.Host;
        return $"{uri.Scheme}://{host}:{uri.Port}";
    }

    private static string MachineName()
    {
        try
        {
            return Dns.GetHostEntry(Dns.GetHostName()).HostName;
        }
        catch (Exception)
        {
            return Environment.MachineName;
        }
    }
}
