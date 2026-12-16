namespace Refund.Configuration;

/// <summary>
/// Main configuration class for the Relay application.
/// This class defines core application settings, particularly file paths for persistence storage
/// of various application entities. These paths determine where application data is stored on disk.
/// </summary>
/// <remarks>
/// This configuration class is created during application startup in Program.cs and registered
/// as a singleton service:
/// 
/// <code>
/// var relayOptions = new RelayConfiguration();
/// builder.Configuration.GetSection(RelayConfiguration.Relay).Bind(relayOptions);
/// builder.Services.AddSingleton(relayOptions);
/// </code>
/// 
/// The configuration values are loaded from the "Relay" section of appsettings.json and bound
/// to this class. The configured file paths are then used by various repositories and services
/// for persisting application data.
/// </remarks>
public class RelayConfiguration
{
    /// <summary>
    /// The configuration section name for Relay-specific settings.
    /// </summary>
    /// <remarks>
    /// Used in Program.cs to locate the configuration section:
    /// <code>
    /// builder.Configuration.GetSection(RelayConfiguration.Relay).Bind(relayOptions);
    /// </code>
    /// </remarks>
    public const string Relay = "Relay";

    /// <summary>
    /// Gets or sets the file path where project data is stored.
    /// This file contains serialized Project objects and their relationships.
    /// </summary>
    /// <remarks>
    /// Used by the DataRepository in DataManager to determine where to save project data:
    /// 
    /// <code>
    /// _dataRepository = new DataRepository(config.ProjectsPath);
    /// _dataRepository.LoadAll(_userRepository.Users);
    /// </code>
    /// 
    /// This file stores all project definitions, including their spaces, views, and jobs,
    /// representing the core data model of the application.
    /// </remarks>
    public string ProjectsPath { get; set; } = "projects.relay";
    
    /// <summary>
    /// Gets or sets the file path where user data is stored.
    /// This file contains serialized User objects including their permissions and preferences.
    /// </summary>
    /// <remarks>
    /// Used by the UserRepository in DataManager to load and persist user information:
    /// 
    /// <code>
    /// _userRepository = new UserRepository(config.UsersPath);
    /// _userRepository.LoadUsers();
    /// </code>
    /// 
    /// The users file is loaded first during application startup, as other entities
    /// reference users through their ownership and permissions models.
    /// </remarks>
    public string UsersPath { get; set; } = "users.relay";
    
    /// <summary>
    /// Gets or sets the file path where queue definitions are stored. Execution attempts are
    /// persisted separately beside this file.
    /// </summary>
    public string QueuesPath { get; set; } = "queues.relay";
    
    /// <summary>
    /// Gets or sets the file path where authentication tokens are stored.
    /// This file contains security tokens for authenticated users.
    /// </summary>
    /// <remarks>
    /// Used by the SecurityTokenService to persist authentication tokens:
    /// 
    /// <code>
    /// public SecurityTokenService(RelayConfiguration config)
    /// {
    ///     _tokensPath = config.TokensPath;
    ///     // Load tokens and start cleanup timer...
    /// }
    /// </code>
    /// 
    /// These tokens are used for validating authenticated user sessions and API requests.
    /// The SecurityTokenService automatically cleans up expired tokens from this file.
    /// </remarks>
    public string TokensPath { get; set; } = "tokens.relay";

    /// <summary>Path to the file storing personal access tokens (MCP/agent auth).</summary>
    public string PatsPath { get; set; } = "pats.relay";

    /// <summary>
    /// Directory where ASP.NET Core Data Protection keys are persisted.
    /// Keys must survive restarts so that auth cookies issued before a redeploy
    /// remain valid. Defaults to a "keys" subdirectory next to the other relay
    /// data files; override in relay.json when those files live elsewhere.
    /// </summary>
    public string DataProtectionKeysPath { get; set; } = "keys";

    /// <summary>The background storage measurements behind the Storage overlay ("Storage" in relay.json).</summary>
    public StorageOptions Storage { get; set; } = new();

    /// <summary>How often external schedulers are asked about job states ("Scheduler" in relay.json).</summary>
    public SchedulerOptions Scheduler { get; set; } = new();
}

/// <summary>Limits on the read-only commands sent to external cluster schedulers.</summary>
public class SchedulerOptions
{
    /// <summary>
    /// Shortest time in seconds between two runs of the same status command (the queue's
    /// status, terminal-status and list-jobs templates). Results, including failures, are reused
    /// in between, and one list-jobs call answers all jobs of a queue. 0 polls on every
    /// one-second tick. Submission and cancellation are never delayed.
    /// </summary>
    public int StatusPollIntervalSeconds { get; set; } = 0;
}

/// <summary>How the storage service measures job folders.</summary>
public class StorageOptions
{
    /// <summary>Whether job folders are measured at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Background threads walking folders (1–8). They run at the lowest CPU priority.</summary>
    public int Workers { get; set; } = 2;

    /// <summary>Most files, folders and links visited per second across all workers; halves while the file system is slow.</summary>
    public double MaxEntriesPerSecond { get; set; } = 20_000;

    /// <summary>Settled jobs are measured again after this many days. Status changes always trigger a new measurement.</summary>
    public int RescanDays { get; set; } = 365;
}
