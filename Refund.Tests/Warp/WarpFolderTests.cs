using Refund.Services.LiveSession;
using Refund.Services.Warp;

namespace Refund.Tests.Warp;

/// <summary>Movies from several folders, the order movies are made anew in, and the stages each movie shows.</summary>
public sealed partial class SessionServiceTests
{
    [Fact]
    public void MoviesFromSeveralFoldersJoinAndANameAlreadyInTheSessionIsRefused()
    {
        using var f=new Fixture();string first=Path.Combine(f.Root,"first"),second=Path.Combine(f.Root,"second");
        Directory.CreateDirectory(first);Directory.CreateDirectory(second);
        foreach(string name in new[]{"a.mrc","b.mrc"})File.WriteAllText(Path.Combine(first,name),"movie "+name);
        foreach(string name in new[]{"c.mrc","a.mrc"})File.WriteAllText(Path.Combine(second,name),"other movie "+name);
        var s=f.Session.Settings.In(path: first, pattern: "*.mrc");
        f.Session.Apply(s with{Folders=[s.Folders[0],s.Folders[0] with{Number=2,Path=second}]});f.OutputFolders();
        DiscoverAll(f.Session);DiscoverAll(f.Session);
        Assert.Equal([("a.mrc",1),("b.mrc",1),("c.mrc",2)],f.Session.Movies.Select(m=>(m.Name,m.Folder)).Order());
        Assert.Equal(Path.Combine(first,"a.mrc"),f.Session.Movies.Single(m=>m.Name=="a.mrc").InputPath);
        var status=f.Session.FolderStatus.ToDictionary(x=>x.Number);
        Assert.Equal((2,0),(status[1].Movies,status[1].Duplicates));
        Assert.Equal((1,1),(status[2].Movies,status[2].Duplicates));Assert.Equal(["a.mrc"],status[2].DuplicateNames);
        Assert.Contains("1 movie in folder 2 not added: its name is already in the session (a.mrc)",f.Session.Problem);

        // A removed folder keeps its movies and adds no more.
        File.WriteAllText(Path.Combine(second,"d.mrc"),"movie d");
        f.Session.Apply(f.Session.Settings with{Folders=[f.Session.Settings.Folders[0],f.Session.Settings.Folders[1] with{Removed=true}]});
        DiscoverAll(f.Session);DiscoverAll(f.Session);
        Assert.Equal(["a.mrc","b.mrc","c.mrc"],f.Session.Movies.Select(m=>m.Name).Order());
        Assert.DoesNotContain("folder 2",f.Session.Problem);
    }
    [Fact]
    public void AnotherGainReferenceForOneFolderRedoesOnlyThatFoldersMovies()
    {
        using var f=new Fixture();string gain=f.Gain(),other=f.Gain("other gain.mrc");File.AppendAllText(other," of the second camera");
        var s=f.Session.Settings.In(gain: gain) with{CorrectGain=true};
        f.Session.Apply(s with{Folders=[s.Folders[0],s.Folders[0] with{Number=2,Path=Path.Combine(f.Root,"second")}]});
        var mine=f.AddMovie();var theirs=f.AddMovie();theirs.Folder=2;theirs.Completed=new(WarpTestSettings.StageKeysOf(f.Session,theirs.Name+".eer",2));
        Invoke(f.Session,"RefreshStates");Assert.Equal(0,f.Session.Outdated);

        var next=f.Session.Settings with{Folders=[f.Session.Settings.Folders[0],f.Session.Settings.Folders[1] with{GainPath=other}]};
        Assert.Equal(1,WarpTestSettings.ImpactOf(f.Session,next).Redo.Single(r=>r.Stage=="motion").Movies);
        f.Session.Apply(next);
        Assert.Equal(WarpStage.None,mine.Stale);Assert.True(theirs.Stale.HasFlag(WarpStage.Motion));
    }
    [Fact]
    public void MoviesToRedoGoBeforeNewOnes()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false});
        for(int i=0;i<20;i++){var m=f.AddMovie();m.ProcessingPath=Path.Combine(f.Root,$"processing-{m.Index}.eer");}
        for(int i=0;i<20;i++)f.Unprocessed();
        // A new dose redoes CTF estimation for the movies recorded before the new ones; a tick issues 16 tasks.
        f.Session.Apply(f.Session.Settings with{TotalDose=f.Session.Settings.TotalDose+10});
        f.Dispatch();
        var issued=InFlight(f.Session).Values.Cast<object>().Select(p=>(int)p.GetType().GetProperty("MovieIndex")!.GetValue(p)!).Order().ToArray();
        Assert.Equal(Enumerable.Range(0,16),issued);
        // Those being made anew still count while their tasks wait.
        Invoke(f.Session,"RefreshStates");Assert.Equal(20,f.Session.Redoing);
    }
    [Fact]
    public void EachMovieShowsWhereItsStagesStandAndMediansTakeOnlyCurrentResults()
    {
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false,DetectJunk=false});
        var done=f.AddMovie();done.Ctf=3;
        var outdated=f.AddMovie();outdated.Ctf=9;outdated.Completed["ctf"]^=1;
        var failed=f.Unprocessed();failed.Failed=true;failed.Completed["motion"]=WarpTestSettings.StageKeysOf(f.Session)["motion"];failed.Completed["average"]=WarpTestSettings.StageKeysOf(f.Session)["average"];
        var waiting=f.Unprocessed();
        Invoke(f.Session,"RefreshStates");
        StageStatus D=StageStatus.Done,O=StageStatus.Outdated,W=StageStatus.Waiting,F=StageStatus.Failed,B=StageStatus.Blocked,X=StageStatus.Off;
        // Motion · Junk · CTF · Denoising · Picking · Extraction.
        Assert.Equal([D,X,D,X,D,D],done.Stages);
        Assert.Equal([D,X,O,X,D,D],outdated.Stages);
        Assert.Equal([D,X,F,X,B,B],failed.Stages);
        Assert.Equal([W,X,W,X,W,W],waiting.Stages);
        var ctf=f.Session.StageSummaries.Single(x=>x.Stage=="ctf");
        Assert.Equal((1,1,1,1),(ctf.Done,ctf[StageStatus.Outdated],ctf[StageStatus.Failed],ctf[StageStatus.Waiting]));
        Assert.Equal(3,ctf.Median);
    }
    /// <summary>A discovery pass over every folder (see <see cref="Discover"/>).</summary>
    private static void DiscoverAll(WarpSession session)
    {
        foreach(int number in session.Settings.Folders.Where(x=>!x.Removed).Select(x=>x.Number))
        {
            var listing=WarpTestSettings.ListingOf(session,number);
            var candidates=Field<Dictionary<string,(long Length,long WriteTicks,DateTime Observed)>>(listing,"_candidates");
            foreach(string key in candidates.Keys.ToArray()){var c=candidates[key];candidates[key]=(c.Length,c.WriteTicks,DateTime.UtcNow.AddSeconds(-5));}
            listing.NextPass=DateTime.MinValue;SetField(listing,"_nextVerification",DateTime.MinValue);
        }
        Invoke(session,"DiscoverBatch",CancellationToken.None);Invoke(session,"Publish");
    }
}
