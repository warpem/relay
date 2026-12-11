using System.Reflection;
using Refund.Services.Warp;

namespace Refund.Tests;

/// <summary>Movie-session settings and keys as tests write them: one input folder, set by its values.</summary>
internal static class WarpTestSettings
{
    /// <summary>The settings with their first folder's values set where given.</summary>
    public static WarpSettings In(this WarpSettings s, string? path = null, string? pattern = null, bool? subfolders = null, string? gain = null, string? epuMetadata = null)
    {
        var f = s.Folders[0];
        return s with
        {
            Folders = [f with { Path = path ?? f.Path, Pattern = pattern ?? f.Pattern, Subfolders = subfolders ?? f.Subfolders, GainPath = gain ?? f.GainPath, EpuMetadataPath = epuMetadata ?? f.EpuMetadataPath }, .. s.Folders.Skip(1)]
        };
    }
    /// <summary>The stage keys the session gives a movie of <paramref name="folder"/> named <paramref name="movie"/> now (EER by its extension).</summary>
    public static Dictionary<string, ulong> StageKeysOf(WarpSession session, string movie = "movie.eer", int folder = 1) =>
        (Dictionary<string, ulong>)typeof(WarpSession).GetMethod("KeysOf", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(int), typeof(bool)])!
            .Invoke(session, [folder, Path.GetExtension(movie).Equals(".eer", StringComparison.OrdinalIgnoreCase)])!;
    /// <summary>What applying <paramref name="next"/> would make anew (the impact Setup shows for it as a draft).</summary>
    public static WarpImpact ImpactOf(WarpSession session, WarpSettings next) =>
        (WarpImpact)typeof(WarpSession).GetMethod("Project", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, [next])!;
    /// <summary>The stages an impact redoes, in order.</summary>
    public static string[] Redone(this WarpImpact impact) => [.. impact.Redo.Select(r => r.Stage)];
    /// <summary>Discovery's listing of folder <paramref name="folder"/>.</summary>
    public static Refund.Services.LiveSession.FileListing<WarpMovie> ListingOf(WarpSession session, int folder = 1)
    {
        var discovery = (System.Collections.IDictionary)typeof(WarpSession).GetField("_discovery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var d = discovery[folder]!;
        return (Refund.Services.LiveSession.FileListing<WarpMovie>)d.GetType().GetProperty("Listing")!.GetValue(d)!;
    }
}
