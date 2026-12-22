using System.Text.Json;
using Refund.Services.LiveSession;
namespace Refund.Services.Warp;
public sealed partial class WarpSession
{
    // Presets are shared by sessions in this space; serialize read-modify-write across managers.
    private static readonly object CalibrationPresetGate = new();
    // The camera and microscope; folders, with their gain references, belong to the collection.
    private static readonly string[] CalibrationFields = ["Pixel", "EerGrouping", "CorrectGain", "DefectsPath", "CorrectDefects", "GainFlipX", "GainFlipY", "GainTranspose", "Voltage", "Cs", "Amplitude"];
    public string CalibrationPresetError { get; private set; }
    private string PresetsPath => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Identity.SessionDirectory)) ?? Identity.SessionDirectory, "warp-calibration-presets.json");

    private List<WarpCalibrationPreset> ReadCalibrationPresets() => File.Exists(PresetsPath)
        ? JsonSerializer.Deserialize<List<WarpCalibrationPreset>>(File.ReadAllText(PresetsPath)) ?? [] : [];

    public IReadOnlyList<WarpCalibrationPreset> CalibrationPresets
    {
        get
        {
            lock (CalibrationPresetGate)
            {
                try { var presets = ReadCalibrationPresets(); CalibrationPresetError = null; return presets; }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    _logger.Warning(ex, "Could not read calibration presets");
                    CalibrationPresetError = "Saved presets could not be read. Current collection settings are retained.";
                    return [];
                }
            }
        }
    }

    // Derived by the session, not edited: they never count as a pending change. Get-only properties are computed.
    private static readonly System.Reflection.PropertyInfo[] EditableSettings = typeof(WarpSettings).GetProperties()
        .Where(p => p.CanWrite && p.Name is not (nameof(WarpSettings.OutputPath) or nameof(WarpSettings.TrainAfter) or nameof(WarpSettings.BinTimes))).ToArray();

    /// <summary>Settings whose draft value differs from the applied one.</summary>
    public static IReadOnlySet<string> ChangedSettings(WarpSettings draft, WarpSettings applied) =>
        EditableSettings.Where(p => !Equals(p.GetValue(draft), p.GetValue(applied))).Select(p => p.Name).ToHashSet();

    public static WarpSettings NormalizeSettings(WarpSettings settings) => settings with
    {
        TrainAfter = settings.TrainCount,
        BinTimes = settings.Pixel > 0 && settings.TargetPixelSize > 0 ? (decimal)Math.Log2((double)(settings.TargetPixelSize/settings.Pixel)) : 0
    };

    private static WarpCalibrationPreset CapturePreset(string name, WarpSettings settings)
    {
        settings = NormalizeSettings(settings);
        return new(name, CalibrationFields.ToDictionary(n => n, n => JsonSerializer.SerializeToElement(typeof(WarpSettings).GetProperty(n)!.GetValue(settings))));
    }

    public WarpSettings LoadCalibrationPreset(string name, WarpSettings current)
    {
        var preset = CalibrationPresets.FirstOrDefault(p => p.Name == name) ?? throw new InvalidOperationException("Preset no longer exists.");
        current = NormalizeSettings(current);
        var result = current with { Preset = name };
        foreach (string field in CalibrationFields)
            if (preset.Values.TryGetValue(field, out var value))
            {
                var property = typeof(WarpSettings).GetProperty(field)!;
                property.SetValue(result, value.Deserialize(property.PropertyType));
            }
        // A preset changes camera calibration. Preserve the chosen physical target unless it
        // would upsample the new camera's raw pixels; direct user edits are validated instead.
        return NormalizeSettings(result with { TargetPixelSize = Math.Max(current.TargetPixelSize, result.Pixel) });
    }

    public void SaveCalibrationPreset(string name, WarpSettings settings, bool overwrite = false)
    {
        name = name?.Trim() ?? "";
        if (name.Length == 0) throw new ArgumentException("Enter a preset name.");
        lock (CalibrationPresetGate)
        {
            // Reread under the shared gate so another session's save is never overwritten.
            // A corrupt/unreadable store is an error, never permission to replace it with an empty one.
            var next = ReadCalibrationPresets();
            int existing = next.FindIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0 && !overwrite) throw new InvalidOperationException("That preset already exists. Use Update or choose another name.");
            if (existing < 0 && overwrite) throw new InvalidOperationException("Preset no longer exists. Use Save as to create it.");
            if (existing >= 0) next[existing] = CapturePreset(name, settings); else next.Add(CapturePreset(name, settings));
            Directory.CreateDirectory(Path.GetDirectoryName(PresetsPath)!);
            File.WriteAllText(PresetsPath, JsonSerializer.Serialize(next));
            CalibrationPresetError = null;
        }
        Publish();
    }

    public void DeleteCalibrationPreset(string name)
    {
        lock (CalibrationPresetGate)
        {
            var next = ReadCalibrationPresets();
            next.RemoveAll(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            Directory.CreateDirectory(Path.GetDirectoryName(PresetsPath)!);
            File.WriteAllText(PresetsPath, JsonSerializer.Serialize(next));
            CalibrationPresetError = null;
        }
        Publish();
    }

    /// <summary>The first problem that keeps these settings from being applied or started; null when there is none.</summary>
    public static string ValidateSettings(WarpSettings s)=>SettingIssues(s).FirstOrDefault(i=>i.Blocks)?.Message;
    /// <summary>
    /// What the settings lack or get wrong, each by its setting's path: an issue of one folder by <see cref="FolderSetting"/>,
    /// of the folders together by "Folders".
    /// </summary>
    public static IEnumerable<SettingIssue> SettingIssues(WarpSettings s)
    {
        SettingIssue Missing(string setting,string message)=>new(setting,SettingIssueKind.NeedsInput,message);
        SettingIssue Wrong(string setting,string message)=>new(setting,SettingIssueKind.Error,message);
        var folders=s.Folders??[];
        string Name(WarpInputFolder f)=>folders.Count==1?"the movie folder":$"folder {f.Number}";
        if(folders.Count==0)yield return Missing("Folders","Add a movie folder.");
        if(folders.Select(f=>f.Number).Distinct().Count()<folders.Count||folders.Any(f=>f.Number<1))yield return Wrong("Folders","Folder numbers must be positive and distinct.");
        foreach(var f in folders)
        {
            string setting=FolderSetting(f.Number);
            if(string.IsNullOrWhiteSpace(f.Path))yield return Missing(setting,$"Choose {Name(f)}.");
            if(string.IsNullOrWhiteSpace(f.Pattern)||f.Pattern.IndexOfAny([Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar])>=0)yield return Wrong(setting,$"Enter a file pattern such as *.eer for {Name(f)}.");
            if(s.CorrectGain&&string.IsNullOrWhiteSpace(f.GainPath))yield return Missing(setting,$"Select the gain reference of {Name(f)}.");
            if(s.EpuOpticsGroups&&!string.IsNullOrWhiteSpace(f.EpuMetadataPath)&&!Directory.Exists(f.EpuMetadataPath))yield return Wrong(setting,$"The EPU metadata folder of {Name(f)} does not exist.");
        }
        // A file found through two folders would be one movie found twice.
        var watched=folders.Where(f=>!f.Removed&&!string.IsNullOrWhiteSpace(f.Path)).Select(f=>(f.Number,f.Subfolders,Root:Path.TrimEndingDirectorySeparator(Path.GetFullPath(f.Path)))).ToArray();
        static bool Inside(string root,string parent)=>root.StartsWith(parent+Path.DirectorySeparatorChar,StringComparison.Ordinal);
        foreach(var a in watched)foreach(var b in watched.Where(b=>b.Number>a.Number))
        {
            if(a.Root==b.Root)yield return Wrong(FolderSetting(b.Number),$"Folders {a.Number} and {b.Number} are the same folder.");
            else if(a.Subfolders&&Inside(b.Root,a.Root))yield return Wrong(FolderSetting(b.Number),$"Folder {b.Number} is inside folder {a.Number}, which includes subfolders.");
            else if(b.Subfolders&&Inside(a.Root,b.Root))yield return Wrong(FolderSetting(a.Number),$"Folder {a.Number} is inside folder {b.Number}, which includes subfolders.");
        }
        if(s.Pixel<=0)yield return Wrong(nameof(s.Pixel),"The pixel size must be positive.");
        if(s.TargetPixelSize<s.Pixel)yield return Wrong(nameof(s.TargetPixelSize),"The binned pixel size must be at least the detector pixel size.");
        if(s.TotalDose<=0)yield return Wrong(nameof(s.TotalDose),"The total dose must be positive.");
        if(s.MinimumFileSizeMb<0)yield return Wrong(nameof(s.MinimumFileSizeMb),"The minimum file size cannot be negative.");
        if(s.EerGrouping<1)yield return Wrong(nameof(s.EerGrouping),"The EER group count must be positive.");
        // Motion correction fits at most 256 frames, and as groups hold whole frames, a movie can split into up to twice
        // the groups asked for.
        if(s.EerGrouping>MaxEerGroups&&MayHoldEer(s))yield return Wrong(nameof(s.EerGrouping),$"Use at most {MaxEerGroups} EER frame groups: motion correction handles at most 256 frames.");
        if(s.MotionMin<=s.MotionMax||s.MotionMax<=0)yield return Wrong(nameof(s.MotionMax),"The motion low-resolution limit must exceed the positive high-resolution limit.");
        if(s.CtfMin<=s.CtfMax||s.CtfMax<=0)yield return Wrong(nameof(s.CtfMax),"The CTF low-resolution limit must exceed the positive high-resolution limit.");
        // The worker's CTF fit rejects a range beyond Nyquist at the pixel size it fits at, which fails every movie.
        else if(s.CtfMax<2*s.TargetPixelSize)yield return Wrong(nameof(s.CtfMax),$"The CTF high-resolution limit must be at least Nyquist: {2*s.TargetPixelSize:0.###} Å at the binned pixel size.");
        if(s.DefocusMin<0)yield return Wrong(nameof(s.DefocusMin),"Defocus is underfocus in µm; the minimum cannot be negative.");
        else if(s.DefocusMin>=s.DefocusMax)yield return Wrong(nameof(s.DefocusMax),"The minimum defocus must be below the maximum.");
        if(s.CorrectDefects&&string.IsNullOrWhiteSpace(s.DefectsPath))yield return Missing(nameof(s.DefectsPath),"Select the defect map.");
        if(s.EpuOpticsGroups&&!(s.EpuGroupRadius>0))yield return Wrong(nameof(s.EpuGroupRadius),"The beam shift grouping radius must be positive.");
        if(!s.MotionGridAuto&&(s.MotionGrid<1||s.MotionGridY<1||s.MotionGridZ<1))yield return Wrong(nameof(s.MotionGrid),"Motion grid dimensions must be positive.");
        if(!s.CtfGridAuto&&(s.CtfGridX<1||s.CtfGridY<1))yield return Wrong(nameof(s.CtfGridX),"CTF grid dimensions must be positive.");
        if(s.TrainCount<1)yield return Wrong(nameof(s.TrainCount),"The training sample must hold at least one movie.");
        if(s.TrainingEpochs<1)yield return Wrong(nameof(s.TrainingEpochs),"Training needs at least one epoch.");
        if(s.FineTuneEvery<1)yield return Wrong(nameof(s.FineTuneEvery),"The fine-tuning interval must be positive.");
        if(s.Denoise&&!s.PretrainedDenoiser&&!string.IsNullOrWhiteSpace(s.DenoiserStart)&&!File.Exists(s.DenoiserStart))yield return Wrong(nameof(s.DenoiserStart),"The starting model for denoiser training does not exist.");
        if(s.DetectJunk&&s.JunkDistance<0)yield return Wrong(nameof(s.JunkDistance),"The distance from junk cannot be negative.");
        if(s.Diameter<=0)yield return Wrong(nameof(s.Diameter),"The outer diameter must be positive.");
        else if(s.InnerDiameter<0||s.InnerDiameter>=s.Diameter)
            yield return Wrong(nameof(s.InnerDiameter),"Use 0 for solid blobs or a positive inner diameter smaller than the outer diameter.");
        if(s.MinSeparation<=0)yield return Wrong(nameof(s.MinSeparation),"The minimum separation must be positive.");
        if(s.Box<2||s.Box%2!=0)yield return Wrong(nameof(s.Box),"The extraction box must be positive and even.");
        // Extraction normalizes each particle by the background outside its diameter; a box no wider leaves little or none.
        else if(s.PickingEnabled&&s.Diameter>=s.Box*s.TargetPixelSize)yield return Wrong(nameof(s.Box),$"The extraction box ({s.Box*s.TargetPixelSize:0.#} Å) must be wider than the particle diameter.");
        if(s.RescaleParticles&&(s.RescaledBox<2||s.RescaledBox%2!=0||s.RescaledBox>=s.Box))yield return Wrong(nameof(s.RescaledBox),"The rescaled box must be even and smaller than the extraction box.");
        if(s.ParticleBounds is not {Valid:true})yield return Wrong(nameof(s.ParticleBounds),"Particle score bounds need correlation within 0–1, nonnegative power, and each minimum at most its maximum.");
        // EER skips count frame groups, of which there are at least EerGrouping; with none left the averages are blank, and
        // with one there are no halves to train the denoiser on. Other movies' frames are counted when they are read.
        int kept=s.Denoise?2:1;
        if(s.SkipFirst<0||s.SkipLast<0)yield return Wrong(nameof(s.SkipFirst),"Frame skips must be nonnegative.");
        else if(folders.Any(f=>MovieCommands.IsEerPattern(f.Pattern))&&s.SkipFirst+s.SkipLast>s.EerGrouping-kept)
            yield return Wrong(nameof(s.SkipFirst),$"Frame skips count EER frame groups: skipping {s.SkipFirst+s.SkipLast} of {s.EerGrouping} must leave at least {kept}{(s.Denoise?" for denoising":"")}.");
    }
    /// <summary>The setting path an issue of folder <paramref name="number"/> is reported under.</summary>
    public static string FolderSetting(int number)=>$"Folders[{number}]";
    /// <summary>The most EER frame groups that keep every movie within motion correction's 256 frames.</summary>
    public const int MaxEerGroups=128;
    /// <summary>Whether a folder's pattern may name EER movies, which have frame groups.</summary>
    public static bool MayHoldEer(WarpSettings s)=>(s.Folders??[]).Any(f=>!MovieCommands.IsNotEerPattern(f.Pattern));
    /// <summary>Whether a folder's pattern may name TIFF or MRC movies, which are corrected with the defect map (EER movies are rendered without it).</summary>
    public static bool MayHoldNonEer(WarpSettings s)=>(s.Folders??[]).Any(f=>!MovieCommands.IsEerPattern(f.Pattern));
    /// <summary>An EER movie, by its file name: rendered in frame groups, without the defect map.</summary>
    internal static bool IsEerFile(string path)=>Path.GetExtension(path).Equals(".eer",StringComparison.OrdinalIgnoreCase);
    /// <summary>Checks that one folder's movies, its gain reference and the defect map can be read on Relay.</summary>
    public Task<IReadOnlyList<WarpInputCheck>> CheckInputAsync(WarpSettings draft, int folderNumber) => Task.Run<IReadOnlyList<WarpInputCheck>>(() =>
    {
        var folder = draft.Folders.FirstOrDefault(f => f.Number == folderNumber) ?? throw new ArgumentException($"No folder {folderNumber}.");
        var checks = new List<WarpInputCheck>();
        try
        {
            if (draft.MinimumFileSizeMb < 0) throw new ArgumentException("Minimum movie size must be nonnegative.");
            using var entries = Directory.EnumerateFiles(folder.Path, folder.Pattern,
                folder.Subfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).GetEnumerator();
            if (entries.MoveNext())
            {
                using var file = new FileStream(entries.Current, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long minimumBytes = checked((long)Math.Ceiling(draft.MinimumFileSizeMb * 1_000_000m));
                string detail = Path.GetFileName(entries.Current) + $" · {file.Length:N0} bytes";
                if (file.Length < minimumBytes)
                    checks.Add(new("Movies", null, detail + $"; below the {minimumBytes:N0}-byte minimum. Processing waits for a stable file meeting that size."));
                else if (file.ReadByte() < 0)
                    checks.Add(new("Movies", null, detail + "; empty. Processing waits for a stable nonempty file."));
                else checks.Add(new("Movies", true, detail + " readable on Relay; meets the minimum size."));
            }
            else checks.Add(new("Movies", null, "Folder is readable; no matching movies yet."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        { checks.Add(new("Movies", false, ex.Message)); }
        bool eerOnly = MovieCommands.IsEerPattern(folder.Pattern);
        if (draft.CorrectDefects && eerOnly) checks.Add(new("Defects", null, "Not applied: EER movies are rendered without the defect map."));
        foreach (var (name, enabled, path) in new[] { ("Gain", draft.CorrectGain, folder.GainPath), ("Defects", draft.CorrectDefects && !eerOnly, draft.DefectsPath) })
            if (enabled)
                try
                {
                    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    bool nonempty = file.ReadByte() >= 0;
                    checks.Add(new(name, nonempty, nonempty ? "Readable on Relay; format and dimensions checked during processing." : "File is empty."));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { checks.Add(new(name, false, ex.Message)); }
        checks.Add(new("Workers", null, "Cluster path access and GPU processing are verified by submitted workers."));
        return checks;
    });
}
