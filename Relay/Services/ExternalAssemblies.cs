using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Relay.Services;

/// <summary>
/// Loads assemblies that Relay's own package doesn't contain from the folders listed in RELAY_ASSEMBLY_PATH. WarpLib
/// (GPL-3.0) and ElkSharp (EPL-2.0) ship in packages of their own, and the relay command sets the variable to their
/// folders. Development builds have them next to Relay.dll and leave the variable unset.
/// </summary>
public static class ExternalAssemblies
{
    public const string Variable = "RELAY_ASSEMBLY_PATH";

    // Runs as soon as Relay's assembly loads. Registering in Main would be too late: compiling Main already needs
    // the assemblies of types it mentions.
    [ModuleInitializer]
    internal static void RegisterFromEnvironment() =>
        Register(AssemblyLoadContext.Default, Environment.GetEnvironmentVariable(Variable));

    public static void Register(AssemblyLoadContext context, string searchPath)
    {
        var directories = (searchPath ?? "").Split(Path.PathSeparator,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (directories.Length == 0)
            return;

        context.Resolving += (loadContext, name) =>
        {
            foreach (var directory in directories)
            {
                var candidate = Path.Combine(directory, name.Name + ".dll");
                if (File.Exists(candidate))
                    return loadContext.LoadFromAssemblyPath(candidate);
            }
            return null;
        };
    }
}
