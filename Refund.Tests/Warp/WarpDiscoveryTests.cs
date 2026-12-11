using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;

namespace Refund.Tests.Warp;

/// <summary>Discovery: the order new movies join the catalog in, how often the input tree is listed, and the lock.</summary>
public sealed partial class SessionServiceTests
{
    [Fact]
    public void MoviesFoundTogetherJoinInTheOrderTheyWereRecorded()
    {
        using var f=new Fixture();Discoverable(f);
        // Names run against the times EPU gives them, and write times against both (a copy made in name order).
        var epu=Enumerable.Range(0,12).Select(i=>$"FoilHole_{900-i}_Data_1_2_20250101_12{i:00}00_Fractions.tiff").ToArray();
        var copied=new DateTime(2025,6,1,0,0,0,DateTimeKind.Utc);
        foreach(var (name,i) in epu.Order(StringComparer.Ordinal).Select((n,i)=>(n,i)))Write(f,name,copied.AddMinutes(i));
        Discover(f.Session);Discover(f.Session);
        Assert.Equal(epu,f.Session.Movies.OrderBy(m=>m.Index).Select(m=>m.Name));
        // A small tree is listed again soon, so new movies are found promptly.
        Assert.InRange(Listing(f.Session).NextPass-DateTime.UtcNow,TimeSpan.FromSeconds(2),TimeSpan.FromSeconds(3));
        // A movie recorded earlier but found later comes last: rows already in the catalog keep their indices.
        var before=f.Session.Movies.Select(m=>(m.Index,m.Id)).ToArray();
        Write(f,"FoilHole_1_Data_1_2_20240101_120000_Fractions.tiff",copied);Discover(f.Session);Discover(f.Session);
        Assert.Equal(before,f.Session.Movies.Take(12).Select(m=>(m.Index,m.Id)));
        Assert.Equal("FoilHole_1_Data_1_2_20240101_120000_Fractions.tiff",f.Session.Movies[12].Name);
    }
    [Fact]
    public void MoviesWithoutRecordingTimesJoinByWriteTimeThenPath()
    {
        using var f=new Fixture();Discoverable(f);var t=new DateTime(2025,6,1,0,0,0,DateTimeKind.Utc);
        Write(f,"a.tiff",t.AddMinutes(2));Write(f,"b.tiff",t.AddMinutes(3));Write(f,"c.tiff",t.AddMinutes(1));Write(f,"y.tiff",t);Write(f,"x.tiff",t);
        Discover(f.Session);Discover(f.Session);
        Assert.Equal(["x.tiff","y.tiff","c.tiff","a.tiff","b.tiff"],f.Session.Movies.OrderBy(m=>m.Index).Select(m=>m.Name));
    }
    [Fact]
    public void EpuNamesGiveTheirRecordingTime()
    {
        Assert.Equal(new DateTime(2025,1,2,13,4,5),WarpEpu.Acquired("/data/copy_FoilHole_7_Data_1_2_20250102_130405_EER.eer"));
        Assert.Null(WarpEpu.Acquired("FoilHole_7_Data_1_2_20251302_130405_EER.eer"));Assert.Null(WarpEpu.Acquired("movie_001.tiff"));
    }
    [Fact]
    public void ALongerListingWaitsLongerBeforeTheNext()
    {
        Assert.Equal(TimeSpan.FromSeconds(3),FileListing<WarpMovie>.RescanInterval(TimeSpan.FromMilliseconds(100)));
        Assert.Equal(TimeSpan.FromSeconds(12),FileListing<WarpMovie>.RescanInterval(TimeSpan.FromSeconds(1.2)));
        Assert.Equal(TimeSpan.FromSeconds(60),FileListing<WarpMovie>.RescanInterval(TimeSpan.FromMinutes(5)));
        // More files than one tick looks at: the pass takes several ticks, and only their own time counts.
        using var f=new Fixture();Discoverable(f);
        for(int i=0;i<FileListing<WarpMovie>.EntriesPerTick+100;i++)File.WriteAllBytes(Path.Combine(f.Root,$"{i}.tiff"),[]);
        Discover(f.Session);Assert.True(Listing(f.Session).Listing);
        // Known movies are looked at again once a minute after a quick listing...
        Assert.InRange(Field<DateTime>(Listing(f.Session),"_nextVerification")-DateTime.UtcNow,TimeSpan.FromSeconds(55),TimeSpan.FromSeconds(60));
        SetField(Listing(f.Session),"_passTime",TimeSpan.FromSeconds(5));
        for(int i=0;i<100&&Listing(f.Session).Listing;i++)Discover(f.Session);
        Assert.False(Listing(f.Session).Listing);
        Assert.InRange(Listing(f.Session).NextPass-DateTime.UtcNow,TimeSpan.FromSeconds(49),TimeSpan.FromSeconds(60));
        // ...and every other listing at most after a slow one, rather than at every listing.
        Discover(f.Session);
        Assert.InRange(Field<DateTime>(Listing(f.Session),"_nextVerification")-DateTime.UtcNow,TimeSpan.FromSeconds(95),TimeSpan.FromSeconds(100));
    }
    [Fact]
    public async Task ABacklogsFirstMoviesJoinWhileTheRestAreStillBeingAdded()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();Discoverable(f);var t=new DateTime(2025,6,1,0,0,0,DateTimeKind.Utc);
        // A first batch, then one movie whose metadata is held, then one that changes while it waits.
        int first=4*WarpSession.AddConcurrency;
        for(int i=0;i<first;i++)Write(f,$"a{i:000}.tiff",t.AddMinutes(i));
        Write(f,"b.tiff",t.AddMinutes(first));Write(f,"c.tiff",t.AddMinutes(first+1));
        Discover(f.Session);
        await WhileMetadataIsRead(f,"b.tiff",()=>
        {
            // The first batch has joined, to be processed, while the next one's metadata is still being written.
            Invoke(f.Session,"Publish");Assert.Equal(first,f.Session.Movies.Count);
            // One that changes before its turn waits to settle again, rather than joining as it was.
            File.WriteAllBytes(Path.Combine(f.Root,"c.tiff"),[1,2]);
            return Task.CompletedTask;
        });
        Assert.Equal(first+1,f.Session.Movies.Count);Assert.Equal("b.tiff",f.Session.Movies[first].Name);
        Discover(f.Session);Assert.Equal(first+1,f.Session.Movies.Count);Discover(f.Session);
        Assert.Equal("c.tiff",f.Session.Movies[first+1].Name);Assert.Equal(2,f.Session.Movies[first+1].SourceLength);
    }
    // A new file joins once a second look finds it unchanged for 2 s. That look is at the files themselves, 2 s after the
    // listing that saw them: the next listing, over a large tree, comes up to a minute later. Until then they are counted.
    [Fact]
    public void NewFilesAreLookedAtAgainWithoutWaitingForTheNextListing()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();Discoverable(f);var t=new DateTime(2025,6,1,0,0,0,DateTimeKind.Utc);
        Write(f,"c.tiff",t.AddMinutes(2));Write(f,"a.tiff",t);Write(f,"b.tiff",t.AddMinutes(1));
        Assert.Equal(WarpDiscoveryProgress.None,f.Session.DiscoveryProgress);
        Discover(f.Session,settled:false);
        Assert.Empty(f.Session.Movies);
        var progress=f.Session.DiscoveryProgress;
        Assert.Equal((3,0,false),(progress.Waiting,progress.Adding,progress.Checking));Assert.True(progress.NextCheck<DateTime.UtcNow.AddSeconds(3));
        // One still being copied waits for another look; the others join in the order they were recorded.
        File.WriteAllBytes(Path.Combine(f.Root,"b.tiff"),[1,2]);
        Recheck(f.Session);
        Assert.Equal(["a.tiff","c.tiff"],f.Session.Movies.Select(m=>m.Name));Assert.Equal(1,f.Session.DiscoveryProgress.Waiting);
        Recheck(f.Session);
        Assert.Equal("b.tiff",f.Session.Movies[2].Name);Assert.Equal(2,f.Session.Movies[2].SourceLength);
        Assert.Equal(WarpDiscoveryProgress.None,f.Session.DiscoveryProgress);
    }
    /// <summary>The look at the files the last listing left waiting, once their 2 s are up, with no listing due.</summary>
    private static void Recheck(WarpSession session)
    {
        var listing=Listing(session);var candidates=Field<Dictionary<string,(long Length,long WriteTicks,DateTime Observed)>>(listing,"_candidates");
        foreach(string key in candidates.Keys.ToArray()){var c=candidates[key];candidates[key]=(c.Length,c.WriteTicks,DateTime.UtcNow.AddSeconds(-5));}
        SetField(listing,"_recheckAfter",DateTime.MinValue);listing.NextPass=DateTime.MaxValue;
        Invoke(session,"DiscoverBatch",CancellationToken.None);Invoke(session,"Publish");
    }
    [Fact]
    public void AMovieThatCannotBeAddedIsShownUntilItIs()
    {
        using var f=new Fixture();Discoverable(f);
        string links=Path.Combine(f.Session.Settings.OutputPath,"input");Directory.Delete(links);File.WriteAllText(links,"");
        Write(f,"a.tiff",DateTime.UtcNow.AddMinutes(-1));Discover(f.Session);Discover(f.Session);
        Assert.Empty(f.Session.Movies);Assert.StartsWith("Couldn't add a.tiff",f.Session.Problem);
        // Still so after the next listing, which tries it again.
        Discover(f.Session);Assert.StartsWith("Couldn't add a.tiff",f.Session.Problem);
        File.Delete(links);Directory.CreateDirectory(links);
        Discover(f.Session);Assert.Single(f.Session.Movies);Assert.Equal("",f.Session.Problem);
    }
    [Fact]
    public async Task ANewMoviesMetadataIsWrittenOutsideTheSessionLock()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();Discoverable(f);
        string path=Path.GetFullPath(Path.Combine(f.Root,"m.tiff"));Write(f,"m.tiff",DateTime.UtcNow.AddMinutes(-1));
        Discover(f.Session);
        string xml=await WhileMetadataIsRead(f,"m.tiff",async()=>
        {
            var summary=OnThread(()=>_=f.Session.Summary);
            Assert.True(await Task.WhenAny(summary,Task.Delay(2000))==summary,"The session lock was held while writing a new movie's metadata.");
        });
        var movie=Assert.Single(f.Session.Movies);Assert.Equal(path,movie.InputPath);
        Assert.True(new FileInfo(xml).Length>0);Assert.True(File.Exists(Path.Combine(f.Session.Settings.OutputPath,"input",Path.GetFileName(movie.ProcessingPath))));
    }
    private static Task OnThread(Action action)=>Task.Factory.StartNew(action,CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
    /// <summary>
    /// Runs a discovery pass that confirms <paramref name="name"/>, and <paramref name="whileReading"/> while the pass reads the
    /// movie's metadata; returns that metadata's path.
    /// </summary>
    private static async Task<string> WhileMetadataIsRead(Fixture f,string name,Func<Task> whileReading)
    {
        string id=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(Path.Combine(f.Root,name))))).ToLowerInvariant();
        string xml=new Movie(Path.Combine(f.Session.Settings.OutputPath,id+"_"+name)).XMLPath;
        // Discovery reads metadata it finds there before writing its own: a FIFO holds that read until the test lets it go.
        Assert.Equal(0,mkfifo(xml,0x1B6));
        var reading=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);var resume=new ManualResetEventSlim();
        // An open for writing waits for the reader, which proves discovery is reading it; closing it ends the read.
        var writer=OnThread(()=>{using var w=new FileStream(xml,FileMode.Open,FileAccess.Write);reading.SetResult();resume.Wait(TimeSpan.FromSeconds(20));});
        var pass=OnThread(()=>Discover(f.Session));
        try{await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));await whileReading();}
        finally
        {
            resume.Set();
            // A writer still waiting for a reader (the pass never got there) is let go.
            for(int i=0;i<500&&!writer.IsCompleted;i++){int fd=open(xml,OperatingSystem.IsMacOS()?4:0x800);if(fd>=0)close(fd);await Task.Delay(10);}
            await writer.WaitAsync(TimeSpan.FromSeconds(10));await pass.WaitAsync(TimeSpan.FromSeconds(10));
        }
        return xml;
    }
    [DllImport("libc",SetLastError=true)] private static extern int mkfifo(string path,uint mode);
    [DllImport("libc",SetLastError=true)] private static extern int open(string path,int flags);
    [DllImport("libc",SetLastError=true)] private static extern int close(int fd);
    [Fact]
    public void AMovieFoundWithoutDenoisingHasItsPixelSizeAlongBothAxes()
    {
        using var f=new Fixture();Discoverable(f);f.Session.Apply(f.Session.Settings with{Denoise=false});
        Write(f,"a.tiff",DateTime.UtcNow.AddMinutes(-1));Discover(f.Session);Discover(f.Session);
        var m=Assert.Single(f.Session.Movies);Assert.True(m.EnhancedPixelSizeY>0);Assert.Equal(m.EnhancedPixelSize,m.EnhancedPixelSizeY);
    }
    private static void Discoverable(Fixture f)
    {
        f.Session.Apply(f.Session.Settings.In(pattern: "*.tiff") with { MinimumFileSizeMb=0 });
        f.OutputFolders();
    }
    private static void Write(Fixture f,string name,DateTime written)
    {
        string path=Path.Combine(f.Root,name);File.WriteAllBytes(path,[1]);File.SetLastWriteTimeUtc(path,written);
    }
}
