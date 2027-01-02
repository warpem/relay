namespace Relay.Services;

/// <summary>Where Relay's settings come from.</summary>
public static class RelaySettings
{
    public const string FileName = "relay.json";

    /// <summary>
    /// Later sources win: appsettings.json next to Relay.dll (defaults), relay.json in the working directory, then
    /// environment variables and the command line.
    /// </summary>
    public static void AddSources(IConfigurationBuilder configuration, string appDirectory, string workingDirectory,
                                  bool development, string[] args)
    {
        configuration.SetBasePath(appDirectory)
                     .AddJsonFile(development ? "appsettings.Development.json" : "appsettings.json")
                     .AddJsonFile(Path.Combine(workingDirectory, FileName), optional: true, reloadOnChange: true)
                     .AddEnvironmentVariables()
                     .AddCommandLine(args);
    }
}
