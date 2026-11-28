using System.Reflection;
using Refund.Services.Warp;
using Warp;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Tests.Warp;

/// <summary>Stage keys, the references they hold, settings the worker cannot run, results that must be made anew, and discovery.</summary>
public sealed partial class SessionServiceTests
{
    // References: a gain reference that moved, was touched or was briefly unreadable is still the one results were made with.
    [Fact]
    public void ResultsStayCurrentWhenTheGainReferenceMovesAwayOrIsTouched()
    {
        using var f=new Fixture();string gain=f.Gain();
        f.Session.Apply(f.Session.Settings with{CorrectGain=true,GainPath=gain});
        // Saved with metrics every filter passes, so that it counts for an export.
        var movie=f.AddMovie();movie.Ctf=3;movie.Motion=1;movie.CtfSignal=12;f.Session.SetDisposition([movie.Index],WarpDisposition.Auto);
        Assert.Equal(1,f.Session.CountExportable(false));
        f.Manager.Remove(f.Identity);File.Move(gain,gain+".archived");
        var reloaded=f.Manager.GetOrCreate(f.Identity);
        Assert.Equal(WarpStage.None,reloaded.Movies[0].Stale);Assert.Equal(0,reloaded.Outdated);Assert.Equal(1,reloaded.CountExportable(false));
        // Back, but copied: same contents at another time.
        f.Manager.Remove(f.Identity);File.Copy(gain+".archived",gain);File.SetLastWriteTimeUtc(gain,DateTime.UtcNow.AddHours(1));
        reloaded=f.Manager.GetOrCreate(f.Identity);reloaded.Apply(reloaded.Settings);
        Assert.Equal(WarpStage.None,reloaded.Movies[0].Stale);
        // Other contents do redo.
        File.AppendAllText(gain,"changed");reloaded.Apply(reloaded.Settings);
        Assert.True(reloaded.Movies[0].Stale.HasFlag(WarpStage.Motion));
    }
    [Fact]
    public void PointingAtACopyOfTheGainReferenceRedoesNothing()
    {
        using var f=new Fixture();string gain=f.Gain(),copy=Path.Combine(f.Root,"elsewhere","gain.mrc");
        f.Session.Apply(f.Session.Settings with{CorrectGain=true,GainPath=gain});f.AddMovie();
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);File.Copy(gain,copy);File.Delete(gain);
        var next=f.Session.Settings with{GainPath=copy};
        Assert.DoesNotContain("Redo",f.Session.GetSettingsImpact(next));
        f.Session.Apply(next);Assert.Equal(WarpStage.None,f.Session.Movies[0].Stale);
    }
    [Fact]
    public void ReferencesHoldForAWholeRunAndWorkersLoadANewRevisionAnew()
    {
        using var f=new Fixture();string gain=f.Gain();
        f.Session.Apply(f.Session.Settings with{CorrectGain=true,GainPath=gain});var movie=f.AddMovie();
        string before=f.Task().InitFingerprint;
        // A training finishing mid-run takes the keys again: a reference changed or unreadable then changes nothing.
        f.SetRunning(true);
        File.AppendAllText(gain,"changed");Invoke(f.Session,"RecomputeStageKeys");Invoke(f.Session,"RefreshStates");
        Assert.Equal(WarpStage.None,movie.Stale);
        File.Move(gain,gain+".away");Invoke(f.Session,"RecomputeStageKeys");Invoke(f.Session,"RefreshStates");
        Assert.Equal(WarpStage.None,movie.Stale);Assert.Equal(before,f.Task().InitFingerprint);
        File.Move(gain+".away",gain);f.SetRunning(false);
        // The next Start takes it, redoes what it changes, and its workers load it anew.
        Invoke(f.Session,"RecomputeStageKeys");Invoke(f.Session,"RefreshStates");
        Assert.True(movie.Stale.HasFlag(WarpStage.Motion));Assert.NotEqual(before,f.Task().InitFingerprint);
    }
    [Fact]
    public void PointingTheGainAtAPathThatCannotBeReadKeepsTheOneResultsWereMadeWith()
    {
        using var f=new Fixture();string gain=f.Gain();
        f.Session.Apply(f.Session.Settings with{CorrectGain=true,GainPath=gain});var movie=f.AddMovie();
        var away=f.Session.Settings with{GainPath=Path.Combine(f.Root,"mount","gain.mrc")};
        Assert.DoesNotContain("Redo",f.Session.GetSettingsImpact(away));f.Session.Apply(away);Assert.Equal(WarpStage.None,movie.Stale);
        // Back to the file, touched meanwhile: the same contents.
        File.SetLastWriteTimeUtc(gain,DateTime.UtcNow.AddHours(1));f.Session.Apply(f.Session.Settings with{GainPath=gain});
        Assert.Equal(WarpStage.None,movie.Stale);
        // Contents of its own at the other path, once it can be read, do redo.
        Directory.CreateDirectory(Path.GetDirectoryName(away.GainPath)!);File.WriteAllText(away.GainPath,"another reference");
        f.Session.Apply(away);Assert.True(movie.Stale.HasFlag(WarpStage.Motion));
    }
    [Fact]
    public async Task StartWithAnUnreadableGainReferenceFailsBeforeAnyTask()
    {
        using var f=new Fixture();string gain=f.Gain();
        f.Session.Apply(f.Session.Settings with{CorrectGain=true,GainPath=gain});var movie=f.AddMovie();File.Delete(gain);
        using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error=await Assert.ThrowsAsync<ArgumentException>(()=>f.Manager.RunAsync(f.Identity,f.Session.Settings,stop.Token));
        Assert.Contains("gain reference",error.Message);
        Assert.Equal(WarpStage.None,movie.Stale);Assert.False(movie.Failed);
    }

    // Decimals by value, and settings without effect.
    private static Dictionary<string,ulong> Keys(WarpSettings s)=>
        (Dictionary<string,ulong>)typeof(WarpSession).GetMethod("StageKeys",BindingFlags.Static|BindingFlags.NonPublic)!.Invoke(null,[s,null,null])!;
    [Fact]
    public void DecimalsWrittenWithMoreZerosAreTheSameSetting()
    {
        using var f=new Fixture();var movie=f.AddMovie();var applied=f.Session.Settings;
        var next=applied with{Cs=2.70m,MinSeparation=0.80m,Diameter=applied.Diameter+10};
        Assert.Equal("Redo picking, extraction.",f.Session.GetSettingsImpact(next));
        f.Session.Apply(next);Assert.Equal(WarpStage.Pick|WarpStage.Extract,movie.Stale);
        Assert.Equal(Keys(applied with{Cs=2.7m,Pixel=1m,TotalDose=40m}),Keys(applied with{Cs=2.70m,Pixel=1.000m,TotalDose=40.0m}));
    }
    [Fact]
    public void ChromaticAberrationAndEerGroupsForOtherMoviesRedoNothing()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{InputPattern="*.tif"});var movie=f.AddMovie();
        foreach(var next in new[]{f.Session.Settings with{Cc=3.4m},f.Session.Settings with{EerGrouping=20}})
        {
            Assert.DoesNotContain("Redo",f.Session.GetSettingsImpact(next));
            f.Session.Apply(next);Assert.Equal(WarpStage.None,movie.Stale);
        }
        // Patterns that may match EER movies keep the groups.
        foreach(string pattern in new[]{"*.eer","*"})
        {
            using var g=new Fixture();g.Session.Apply(g.Session.Settings with{InputPattern=pattern});g.AddMovie();
            Assert.StartsWith("Redo motion",g.Session.GetSettingsImpact(g.Session.Settings with{EerGrouping=20}));
        }
    }
    [Fact]
    public void APatternNamingTheSameMoviesRedoesNothing()
    {
        // A pattern naming one kind of movie keys them without what does not apply to that kind (EER frame groups for TIFF
        // movies, the defect map for EER movies), and a generic one with it.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{InputPattern="*.tif",EerGrouping=20});var tiff=f.AddMovie(extension:".tif");
        foreach(string pattern in new[]{"*","*.tiff","*.tif"})
        {
            var next=f.Session.Settings with{InputPattern=pattern};
            Assert.DoesNotContain("Redo",f.Session.GetSettingsImpact(next));f.Session.Apply(next);Assert.Equal(WarpStage.None,tiff.Stale);
        }
        using var g=new Fixture();string defects=g.Gain("defects.mrc");g.Session.Apply(g.Session.Settings with{CorrectDefects=true,DefectsPath=defects});var eer=g.AddMovie();
        foreach(string pattern in new[]{"*","*.eer"})
        {
            var next=g.Session.Settings with{InputPattern=pattern};
            Assert.DoesNotContain("Redo",g.Session.GetSettingsImpact(next));g.Session.Apply(next);Assert.Equal(WarpStage.None,eer.Stale);
        }
        // What does apply still redoes, pattern changed or not.
        var grouped=g.Session.Settings with{InputPattern="*",EerGrouping=20};
        Assert.StartsWith("Redo motion",g.Session.GetSettingsImpact(grouped));g.Session.Apply(grouped);Assert.True(eer.Stale.HasFlag(WarpStage.Motion));
    }
    [Fact]
    public async Task DefectMapsAreNeitherKeyedNorLoadedForEerMovies()
    {
        using var f=new Fixture();var movie=f.AddMovie();string defects=f.Gain("defects.mrc");
        var next=f.Session.Settings with{CorrectDefects=true,DefectsPath=defects};
        Assert.DoesNotContain("Redo",f.Session.GetSettingsImpact(next));
        var check=Assert.Single(await f.Session.CheckInputAsync(next),c=>c.Item=="Defects");Assert.Null(check.Passed);Assert.Contains("EER",check.Detail);
        f.Session.Apply(next);Assert.Equal(WarpStage.None,movie.Stale);
        Assert.Equal("",f.Task().Init[0].Content[4]);
        // TIFF movies are corrected.
        using var g=new Fixture();g.Session.Apply(g.Session.Settings with{InputPattern="*.tiff"});var tiff=g.AddMovie();
        g.Session.Apply(g.Session.Settings with{CorrectDefects=true,DefectsPath=defects});
        Assert.True(tiff.Stale.HasFlag(WarpStage.Motion));Assert.Equal(defects,g.Task().Init[0].Content[4]);
    }

    // Settings the worker would fail every movie with, or make blank or NaN results from.
    [Fact]
    public void SettingsEveryMovieWouldFailOrComeOutBlankWithAreRejected()
    {
        var valid=new WarpSettings{InputPath="/data"};
        Assert.Null(WarpSession.ValidateSettings(valid));
        // CTF beyond Nyquist at the target pixel size; the limit itself is fine.
        Assert.NotNull(WarpSession.ValidateSettings(valid with{TargetPixelSize=2.5m}));
        Assert.Null(WarpSession.ValidateSettings(valid with{TargetPixelSize=2.5m,CtfMax=5}));
        Assert.Null(WarpSession.ValidateSettings(valid with{TargetPixelSize=2}));
        Assert.NotNull(WarpSession.ValidateSettings(valid with{DefocusMin=-.5m}));Assert.Null(WarpSession.ValidateSettings(valid with{DefocusMin=0}));
        // Skips that leave no EER frame group (or one, with denoising).
        Assert.NotNull(WarpSession.ValidateSettings(valid with{EerGrouping=10,SkipFirst=5,SkipLast=5,Denoise=false}));
        Assert.Null(WarpSession.ValidateSettings(valid with{EerGrouping=10,SkipFirst=4,SkipLast=5,Denoise=false}));
        Assert.NotNull(WarpSession.ValidateSettings(valid with{EerGrouping=10,SkipFirst=4,SkipLast=5}));
        Assert.Null(WarpSession.ValidateSettings(valid with{InputPattern="*.tif",EerGrouping=10,SkipFirst=5,SkipLast=5}));
        // More EER groups than motion correction can fit.
        Assert.NotNull(WarpSession.ValidateSettings(valid with{EerGrouping=300}));Assert.Null(WarpSession.ValidateSettings(valid with{EerGrouping=128}));
        Assert.Null(WarpSession.ValidateSettings(valid with{InputPattern="*.mrc",EerGrouping=300}));
        // A particle wider than its box.
        Assert.NotNull(WarpSession.ValidateSettings(valid with{Box=256,Diameter=400}));Assert.NotNull(WarpSession.ValidateSettings(valid with{Box=96,Diameter=140}));
        Assert.Null(WarpSession.ValidateSettings(valid with{Box=256,Diameter=200}));
        Assert.Null(WarpSession.ValidateSettings(valid with{Box=256,Diameter=400,PickingEnabled=false}));
    }

    // Results that are gone or unreadable are made anew by Retry.
    [Fact]
    public void RetryRedoesEverythingWhenTheMetadataCannotBeRead()
    {
        using var f=new Fixture();var movie=f.ProcessedMovie();
        File.WriteAllText(movie.MetadataPath,"<Movie><broken");movie.Failed=true;movie.Error="Movie metadata cannot be read";
        f.Session.Retry([0]);
        Assert.False(movie.Failed);Assert.Empty(movie.Completed);Assert.Equal("motion",f.PendingStages(movie)[0]);
    }
    [Fact]
    public void RetryRedoesTheStagesAfterAMissingAverage()
    {
        using var f=new Fixture();var movie=f.ProcessedMovie();
        File.Delete(movie.AveragePath);movie.Failed=true;
        f.Session.Retry([0]);
        Assert.True(movie.Completed.ContainsKey("motion"));Assert.False(movie.Completed.ContainsKey("average"));
        // CTF reads the raw movie and its motion, not the average.
        Assert.True(movie.Completed.ContainsKey("ctf"));Assert.Equal(["average","junk"],f.PendingStages(movie)[..2]);Assert.DoesNotContain("ctf",f.PendingStages(movie));
        // A movie with everything there keeps it.
        var whole=f.ProcessedMovie();int completed=whole.Completed.Count;f.Session.Retry([whole.Index]);Assert.Equal(completed,whole.Completed.Count);
    }
    [Fact]
    public void RetryRedoesOnlyTheStagesThatFollowFromAMissingResult()
    {
        // Without denoising, picks come from the average alone: a lost CTF fit redoes CTF and extraction.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false});var movie=f.ProcessedMovie();
        var metadata=new Movie(movie.ProcessingPath){OptionsCTF=null};metadata.SaveMeta();movie.Failed=true;
        f.Session.Retry([movie.Index]);
        Assert.Equal(["motion","average","junk","denoise","pick"],movie.Completed.Keys.OrderBy(k=>Array.IndexOf(Stages,k)));
        // Lost picks redo picking and extraction.
        var other=f.ProcessedMovie();File.Delete(other.ParticleStarPath);other.Failed=true;f.Session.Retry([other.Index]);
        Assert.Equal(["motion","average","junk","ctf","denoise"],other.Completed.Keys.OrderBy(k=>Array.IndexOf(Stages,k)));
    }
    private static readonly string[] Stages=["motion","average","junk","ctf","denoise","pick","extract"];
    [Fact]
    public void RetryLeavesTheResultsOfMoviesThatDidNotFail()
    {
        // The table retries a whole selection: only failed movies are looked at.
        using var f=new Fixture();var movie=f.ProcessedMovie();File.Delete(movie.AveragePath);int completed=movie.Completed.Count;
        f.Session.Retry([movie.Index]);Assert.Equal(completed,movie.Completed.Count);
    }
    [Fact]
    public void RetryKeepsADenoiserModelWhoseFolderCannotBeReachedJustNow()
    {
        using var f=new Fixture();var movie=f.ProcessedMovie();
        string model=Path.Combine(f.Root,"mount","model.pt");SetField(f.Session,"_modelPath",model);SetField(f.Session,"<Model>k__BackingField",1);
        movie.Failed=true;f.Session.Retry([movie.Index]);Assert.True(f.Session.HasModel);
        // A model gone from a folder that is there is gone: denoising waits for the next one.
        Directory.CreateDirectory(Path.GetDirectoryName(model)!);movie.Failed=true;File.Delete(movie.EnhancedPath);f.Session.Retry([movie.Index]);Assert.False(f.Session.HasModel);
    }
    [Fact]
    public void AnAverageMadeAnewWithoutMotionReloadsItsViews()
    {
        using var f=new Fixture();var movie=f.ProcessedMovie();long before=movie.MotionRevision;
        f.Session.Apply(f.Session.Settings with{SkipFirst=2});
        var layout=f.Layout;f.Dispatch();
        var task=TaskItem.FromJson(File.ReadAllText(Assert.Single(Directory.GetFiles(layout.Pending,"*.json"))));
        Assert.DoesNotContain(task.Main,c=>c.Name==WorkerCommandNames.MovieProcessMovement);
        f.Finished(task.TaskId);
        f.Collect();
        Assert.Equal(Field<Dictionary<string,ulong>>(f.Session,"_stageKeys")["average"],movie.Completed["average"]);
        Assert.True(movie.MotionRevision>before);
    }

    // Discovery.
    [Fact]
    public void AnUnreadableSubfolderOrAMovieThatCannotBeAddedStopsNoOtherMovie()
    {
        if(OperatingSystem.IsWindows()||Environment.UserName=="root")return;
        using var f=new Fixture();string input=Path.Combine(f.Root,"in"),locked=Path.Combine(input,"a_locked");
        Directory.CreateDirectory(locked);File.WriteAllText(Path.Combine(locked,"hidden.mrc"),"movie");
        foreach(string folder in new[]{"b","c"}){Directory.CreateDirectory(Path.Combine(input,folder));File.WriteAllText(Path.Combine(input,folder,folder+".mrc"),"movie");}
        // Too long a name for its link in the session (the movie's id comes first).
        string longName=new string('x',200)+".mrc";File.WriteAllText(Path.Combine(input,longName),"movie");
        File.SetUnixFileMode(locked,UnixFileMode.None);
        try
        {
            f.Session.Apply(f.Session.Settings with{InputPath=input,Recursive=true,InputPattern="*.mrc"});f.OutputFolders();
            Discover(f.Session);Discover(f.Session);
            Assert.Equal(["b.mrc","c.mrc"],f.Session.Movies.Select(m=>m.Name).Order());
            Assert.Contains(longName,f.Session.Problem);Assert.DoesNotContain("Can't read the movie folder",f.Session.Problem);
            // The input folder itself must still be readable.
            File.SetUnixFileMode(input,UnixFileMode.None);Discover(f.Session);
            Assert.Contains("Can't read the movie folder",f.Session.Problem);
        }
        finally{foreach(string folder in new[]{input,locked})File.SetUnixFileMode(folder,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);}
    }
    [Fact]
    public void AMovieFoundAgainThroughLinksOrAnotherSessionsFilesAreNotMoviesOfTheirOwn()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();string input=Path.Combine(f.Root,"in");
        Directory.CreateDirectory(Path.Combine(input,"sub"));Directory.CreateDirectory(Path.Combine(input,"links"));
        File.WriteAllText(Path.Combine(input,"a.mrc"),"movie a");File.WriteAllText(Path.Combine(input,"sub","b.mrc"),"movie b");
        File.CreateSymbolicLink(Path.Combine(input,"links","a.mrc"),Path.Combine(input,"a.mrc"));
        Directory.CreateSymbolicLink(Path.Combine(input,"alias"),Path.Combine(input,"sub"));
        // Another session's job inside the input folder: its link to a movie elsewhere, and an average.
        string other=Path.Combine(input,"job","processing");Directory.CreateDirectory(Path.Combine(other,"input"));Directory.CreateDirectory(Path.Combine(other,"average"));
        string outside=Path.Combine(f.Root,"outside.mrc");File.WriteAllText(outside,"elsewhere");string id=new('0',64);
        File.CreateSymbolicLink(Path.Combine(other,"input",id+"_outside.mrc"),outside);File.WriteAllText(Path.Combine(other,"average",id+"_outside.mrc"),"average");
        // A folder of links to movies outside the input folder is how some inputs are laid out: those are movies.
        File.CreateSymbolicLink(Path.Combine(input,"links","outside.mrc"),outside);
        f.Session.Apply(f.Session.Settings with{InputPath=input,Recursive=true,InputPattern="*.mrc"});f.OutputFolders();
        Discover(f.Session);Discover(f.Session);Discover(f.Session);
        Assert.Equal([Path.Combine(input,"a.mrc"),Path.Combine(input,"links","outside.mrc"),Path.Combine(input,"sub","b.mrc")],f.Session.Movies.Select(m=>m.InputPath).Order());
    }
    [Fact]
    public void MoviesInTheFolderTheirDataMovedToKeepTheirResults()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();string before=Path.Combine(f.Root,"buffer"),after=Path.Combine(f.Root,"project","buffer");
        Directory.CreateDirectory(before);File.WriteAllText(Path.Combine(before,"a.mrc"),"movie a");File.WriteAllText(Path.Combine(before,"b.mrc"),"movie b");
        f.Session.Apply(f.Session.Settings with{InputPath=before,InputPattern="*.mrc"});f.OutputFolders();Discover(f.Session);Discover(f.Session);
        Assert.Equal(2,f.Session.Movies.Count);var rows=Field<List<WarpMovie>>(f.Session,"_movies");
        foreach(var m in rows){m.Completed=new(Field<Dictionary<string,ulong>>(f.Session,"_stageKeys"));m.Done=WarpStage.All;}
        // Moved, with b rewritten on the way: a keeps its results, b starts over as a movie of its own.
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);Directory.Move(before,after);File.AppendAllText(Path.Combine(after,"b.mrc")," again");
        f.Session.Apply(f.Session.Settings with{InputPath=after});Discover(f.Session);Discover(f.Session);
        Assert.Equal(3,f.Session.Movies.Count);
        var a=rows.Single(m=>m.Name=="a.mrc");Assert.Equal(Path.Combine(after,"a.mrc"),a.InputPath);Assert.Equal(WarpStage.None,f.Session.Movies[a.Index].Stale);
        Assert.Equal(Path.Combine(after,"a.mrc"),new FileInfo(Path.Combine(f.Session.Settings.OutputPath,"input",Path.GetFileName(a.ProcessingPath))).LinkTarget);
    }
    [Fact]
    public void AMovieFoundWhereARemappedRowCameFromGetsAFolderOfItsOwn()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();string before=Path.Combine(f.Root,"buffer"),after=Path.Combine(f.Root,"project","buffer");
        Directory.CreateDirectory(before);File.WriteAllText(Path.Combine(before,"a.mrc"),"movie a");
        f.Session.Apply(f.Session.Settings with{InputPath=before,InputPattern="*.mrc"});f.OutputFolders();Discover(f.Session);Discover(f.Session);
        Directory.CreateDirectory(Path.GetDirectoryName(after)!);Directory.Move(before,after);
        f.Session.Apply(f.Session.Settings with{InputPath=after});Discover(f.Session);Discover(f.Session);
        // Another a.mrc where the first one was: a movie of its own, which must not process into the first one's files.
        Directory.CreateDirectory(before);File.WriteAllText(Path.Combine(before,"a.mrc"),"another movie");
        f.Session.Apply(f.Session.Settings with{InputPath=before});Discover(f.Session);Discover(f.Session);
        var rows=Field<List<WarpMovie>>(f.Session,"_movies");Assert.Equal(2,rows.Count);
        Assert.NotEqual(rows[0].Id,rows[1].Id);Assert.NotEqual(rows[0].ProcessingPath,rows[1].ProcessingPath);
        string Link(WarpMovie m)=>new FileInfo(Path.Combine(f.Session.Settings.OutputPath,"input",Path.GetFileName(m.ProcessingPath))).LinkTarget!;
        Assert.Equal(Path.Combine(after,"a.mrc"),Link(rows[0]));Assert.Equal(Path.Combine(before,"a.mrc"),Link(rows[1]));
    }
    [Fact]
    public void AMovieFolderHoldingOnlyAnotherSessionsFilesSaysSo()
    {
        using var f=new Fixture();string input=Path.Combine(f.Root,"in");Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input,new string('0',64)+"_a.mrc"),"movie");
        f.Session.Apply(f.Session.Settings with{InputPath=input,InputPattern="*.mrc"});f.OutputFolders();Discover(f.Session);Discover(f.Session);
        Assert.Empty(f.Session.Movies);Assert.Contains("another Warp session",f.Session.Problem);
        // With a movie of its own beside them, there is nothing to say.
        File.WriteAllText(Path.Combine(input,"b.mrc"),"movie");Discover(f.Session);Discover(f.Session);
        Assert.Single(f.Session.Movies);Assert.DoesNotContain("another Warp session",f.Session.Problem);
    }
    [Fact]
    public void APassOverMoviesFoundBeforeLooksAtThemOnlyOnceAMinute()
    {
        using var f=new Fixture();string input=Path.Combine(f.Root,"in");Directory.CreateDirectory(input);
        f.Session.Apply(f.Session.Settings with{InputPath=input,InputPattern="*.mrc"});f.OutputFolders();
        var movies=Field<List<WarpMovie>>(f.Session,"_movies");var byInput=Field<Dictionary<string,WarpMovie>>(f.Session,"_byInput");
        for(int i=0;i<5000;i++)
        {
            string path=Path.Combine(input,$"{i:D5}.mrc");File.WriteAllText(path,"m");var info=new FileInfo(path);
            var m=new WarpMovie{Index=i,Name=info.Name,InputPath=path,SourceLength=info.Length,SourceWriteTicks=info.LastWriteTimeUtc.Ticks};movies.Add(m);byInput[path]=m;
        }
        Discover(f.Session);// The first pass looks at every movie.
        while(Field<IEnumerator<string>>(f.Session,"_discovery")!=null)Invoke(f.Session,"DiscoverBatch",CancellationToken.None);
        // Later ones go by: a whole pass in one go.
        SetField(f.Session,"_nextDiscovery",DateTime.MinValue);Invoke(f.Session,"DiscoverBatch",CancellationToken.None);
        Assert.Null(Field<IEnumerator<string>>(f.Session,"_discovery"));
        // A movie made anew is noticed by the next pass that looks.
        File.AppendAllText(movies[7].InputPath,"more");movies[7].Completed["motion"]=1;
        SetField(f.Session,"_nextDiscovery",DateTime.MinValue);Invoke(f.Session,"DiscoverBatch",CancellationToken.None);Assert.NotEmpty(movies[7].Completed);
        Discover(f.Session);Assert.Empty(movies[7].Completed);
    }
}
