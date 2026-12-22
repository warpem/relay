using Refund.Jobs.LiveSession;
using Refund.Services.Warp;

namespace Refund.Jobs.Fs.Warp;

/// <summary>
/// What the Warp views and the job card show of a movie session, worded the same way: the denoiser and incoming movies
/// from its summary and discovery, and the revisions that tell a movie's images were rewritten.
/// </summary>
public static class WarpSessionText
{
    /// <summary>The session as its header names it: the microscope preset, else its one folder, else how many folders it watches.</summary>
    public static string Identity(WarpSettings s) => SessionText.Identity(s.Preset, Watched(s) is [var one] ? one.Path : "") is { Length: > 0 } name ? name
        : Watched(s).Length is > 1 and var n ? $"{n} folders" : "";
    /// <summary>What <see cref="Identity"/> names, for its tooltip.</summary>
    public static string IdentityTitle(WarpSettings s) => !string.IsNullOrWhiteSpace(s.Preset) ? "Microscope preset"
        : Watched(s) is [var one] ? $"Movie folder: {one.Path}" : "Movie folders: " + string.Join(", ", Watched(s).Select(f => f.Path));
    private static WarpInputFolder[] Watched(WarpSettings s) => s.Folders.Where(f => !f.Removed).ToArray();
    /// <summary>
    /// Changes when the average, its thumbnail or its preview is rewritten (the average stage; junk detection draws its
    /// mask into the preview). New stage keys tell a redo with new inputs; MotionRevision one of a changed source movie,
    /// which keeps the keys. ResultRevision changes with every task, and HashCode would change every URL with each restart.
    /// </summary>
    public static long ImageRevision(WarpMovie m) => unchecked(MaskRevision(m) + (long)((m.Completed?.GetValueOrDefault("average") ?? 0) * 0xC2B2AE3D27D4EB4FUL));

    /// <summary>Changes when the denoised micrograph or the average's thumbnail beside it is rewritten.</summary>
    public static long EnhancedRevision(WarpMovie m) => unchecked(ImageRevision(m) + (long)((ulong)m.DenoiseRevision * 0xD6E8FEB86659FD93UL));

    /// <summary>Changes when junk detection rewrites the mask; its key follows the average and JunkNet's revision.</summary>
    public static long MaskRevision(WarpMovie m) => unchecked(m.MotionRevision + (long)((m.Completed?.GetValueOrDefault("junk") ?? 0) * 0x9E3779B97F4A7C15UL));

    public static string PickingTemplate(WarpSettings s) => s.InnerDiameter > 0
        ? $"ring {s.Diameter:0.####} Å outer, {s.InnerDiameter:0.####} Å inner"
        : $"Ø {s.Diameter:0.####} Å";

    public static string Denoiser(WarpSessionSummary session) =>
        !session.Denoise ? "Off"
        : session.Training ? $"Training {session.TrainingPercent}%"
        : session.HasModel ? $"Model v{session.Model}"
        : $"Collecting {Math.Min(session.TrainingMoviesReady, session.TrainAfter):N0}/{session.TrainAfter:N0}";

    /// <summary>New movies discovery has seen and not yet added, shown under the received count; null when there are none.</summary>
    public static string Incoming(WarpDiscoveryProgress p) => p.Adding > 0 ? $"adding {p.Adding:N0}" : p.Waiting > 0 ? $"{p.Waiting:N0} found" : null;
    public static string IncomingDetail(WarpDiscoveryProgress p)
    {
        string waiting = p.Waiting == 0 ? "" : $"{p.Waiting:N0} new {(p.Waiting == 1 ? "movie was" : "movies were")} found. A movie is added once a second look finds its file unchanged for 2 s, so one still being copied is not read early; "
            + (p.Checking ? "they are being looked at again now." : p.NextCheck is { } next && next > DateTime.UtcNow ? $"the next look starts in {Math.Ceiling((next - DateTime.UtcNow).TotalSeconds):N0} s." : "the next look starts shortly.");
        string adding = p.Adding == 0 ? "" : $"{p.Adding:N0} {(p.Adding == 1 ? "movie is" : "movies are")} being added to the session.";
        return string.Join(" ", new[] { adding, waiting }.Where(t => t.Length > 0));
    }
}
