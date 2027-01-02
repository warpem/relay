using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace Relay.Services;

/// <summary>
/// The address, port and certificate Relay listens on, from relay.json's "Server" section or the --port option.
/// Without either, ASP.NET's own settings apply (ASPNETCORE_URLS, a Kestrel section), and so does an explicit
/// Kestrel:Endpoints section when both are present.
/// </summary>
public static class ServerEndpoint
{
    public const string Section = "Server";
    public const int DefaultPort = 5001;

    public static void Configure(WebApplicationBuilder builder, int? portOverride)
    {
        var section = builder.Configuration.GetSection(Section);
        if (!section.Exists() && portOverride == null)
            return;
        if (builder.Configuration.GetSection("Kestrel:Endpoints").Exists())
            return;

        var address = ParseAddress(section["Address"]);
        var port = portOverride ?? section.GetValue<int?>("Port") ?? DefaultPort;
        var certificate = LoadCertificate(section["Certificate"], section["CertificateKey"], section["CertificatePassword"]);

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(address, port, listen =>
        {
            if (certificate != null)
                listen.UseHttps(certificate);
        }));
    }

    private static IPAddress ParseAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return IPAddress.Any;
        if (string.Equals(address, "localhost", StringComparison.OrdinalIgnoreCase))
            return IPAddress.Loopback;
        return IPAddress.TryParse(address, out var parsed)
            ? parsed
            : throw new InvalidOperationException(
                $"relay.json's Server:Address must be an IP address such as 0.0.0.0 or 127.0.0.1, not \"{address}\".");
    }

    /// <summary>A .pfx/.p12 bundle, or a PEM certificate with its key in CertificateKey (or in the same file).</summary>
    private static X509Certificate2 LoadCertificate(string path, string keyPath, string password)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        if (!File.Exists(path))
            throw new InvalidOperationException($"relay.json's Server:Certificate names a file that doesn't exist: {path}");
        if (!string.IsNullOrWhiteSpace(keyPath) && !File.Exists(keyPath))
            throw new InvalidOperationException($"relay.json's Server:CertificateKey names a file that doesn't exist: {keyPath}");

        var extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".pfx" or ".p12")
            return X509CertificateLoader.LoadPkcs12FromFile(path, password);

        keyPath = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath;
        return string.IsNullOrEmpty(password)
            ? X509Certificate2.CreateFromPemFile(path, keyPath)
            : X509Certificate2.CreateFromEncryptedPemFile(path, password, keyPath);
    }
}
