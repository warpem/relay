using System.Globalization;
using System.Reflection;
using Refund.Services.LiveSession;
using Refund.Services.Warp;
using Warp;
using Warp.Tools;
using Warp.Workers;

namespace Refund.Tests.Warp;

/// <summary>Checkpoint saves and their probe, and the exact pixel size of denoised micrographs.</summary>
public sealed partial class SessionServiceTests
{
    [Fact]
    public void FittingThePhaseShiftTrainsAnotherDenoiser()
    {
        // Phase-plate inputs are deconvolved with the fitted phase shift, so a model trained without it does not fit them.
        var retrains=typeof(WarpSession).GetMethod("RetrainsModel",BindingFlags.NonPublic|BindingFlags.Static)!;
        var s=new WarpSettings();
        Assert.True((bool)retrains.Invoke(null,[s,s with{FitPhase=!s.FitPhase}])!);Assert.False((bool)retrains.Invoke(null,[s,s with{}])!);
    }
    private sealed class Levels:Serilog.Core.ILogEventSink
    {
        public readonly List<(Serilog.Events.LogEventLevel Level,string Template)> Events=[];
        public void Emit(Serilog.Events.LogEvent e){lock(Events)Events.Add((e.Level,e.MessageTemplate.Text));}
        public int Count(Serilog.Events.LogEventLevel level,string start){lock(Events)return Events.Count(e=>e.Level==level&&e.Template.StartsWith(start));}
    }
    [Fact]
    public void ACheckpointThatKeepsFailingIsAnErrorOnceAndSayWhenItSavesAgain()
    {
        var levels=new Levels();string root=Path.Combine(Path.GetTempPath(),"warp-save-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            using var manager=new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>(new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(levels).CreateLogger(),TimeSpan.FromMinutes(10));
            var identity=new LiveSessionIdentity(1,2,3,root,Path.Combine(root,"tasks"));var session=manager.GetOrCreate(identity);session.Apply(new WarpSettings().In(path: root));
            // The checkpoint's temporary file is a folder: every save fails, as on a read-only remount.
            string blocker=Path.Combine(root,"warp-mini.json.writing");Directory.CreateDirectory(blocker);
            for(int i=0;i<3;i++)session.Apply(session.Settings with{CtfMax=session.Settings.CtfMax+1});
            Assert.True(session.SavesFailing);
            Assert.Equal(1,levels.Count(Serilog.Events.LogEventLevel.Error,"Warp session {Session} checkpoint failed"));
            Assert.True(levels.Count(Serilog.Events.LogEventLevel.Debug,"Warp session {Session} checkpoint still failing")>=2);
            Directory.Delete(blocker);session.Apply(session.Settings with{CtfMax=session.Settings.CtfMax+1});session.Apply(session.Settings with{CtfMax=session.Settings.CtfMax+1});
            Assert.False(session.SavesFailing);
            Assert.Equal(1,levels.Count(Serilog.Events.LogEventLevel.Information,"Warp session {Session} checkpoint saved again"));
            // A new run of failures is an error again.
            Directory.CreateDirectory(blocker);session.Apply(session.Settings with{CtfMax=session.Settings.CtfMax+1});
            Assert.Equal(2,levels.Count(Serilog.Events.LogEventLevel.Error,"Warp session {Session} checkpoint failed"));
            Directory.Delete(blocker);
        }
        finally{Directory.Delete(root,true);}
    }
    [Fact]
    public void AWorkerResultThatCannotBePrunedLeavesTheCheckpointSaved()
    {
        if(OperatingSystem.IsWindows())return;
        using var f=new Fixture();string held=Path.Combine(f.Root,"held"),result=Path.Combine(held,"task.json");
        Directory.CreateDirectory(held);File.WriteAllText(result,"{}");
        var mode=File.GetUnixFileMode(held);File.SetUnixFileMode(held,UnixFileMode.UserRead|UnixFileMode.UserExecute);
        try
        {
            if(new DirectoryInfo(held).UnixFileMode.HasFlag(UnixFileMode.UserWrite))return;
            Field<SessionStateFile>(f.Session,"_stateFile").DeleteAfterSave(result);
            // Unlinking a file from a folder that is not writable is refused (UnauthorizedAccessException), not an I/O error.
            f.Session.Apply(f.Session.Settings with{CtfMax=f.Session.Settings.CtfMax+1});
            if(!File.Exists(result))return; // permissions are not enforced (running as root)
            Assert.False(f.Session.SavesFailing,f.Session.Problem);
            Assert.Empty(Field<Queue<string>>(Field<SessionStateFile>(f.Session,"_stateFile"),"_deleteAfterSave"));
        }
        finally{File.SetUnixFileMode(held,mode);}
    }
    [Fact]
    public void ACheckpointThatCannotBeCheckedIsNotTakenForANewSession()
    {
        // File.Exists reads a stat error as "missing": the session started empty, and its first save replaced the catalog.
        if(OperatingSystem.IsWindows())return;
        string root=Path.Combine(Path.GetTempPath(),"warp-probe-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        var identity=new LiveSessionIdentity(1,2,3,root,Path.Combine(root,"tasks"));
        try
        {
            using(var earlier=new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>())earlier.GetOrCreate(identity).Apply(new WarpSettings().In(path: root));
            string checkpoint=Path.Combine(root,"warp-mini.json");Assert.True(File.Exists(checkpoint));
            var mode=File.GetUnixFileMode(root);File.SetUnixFileMode(root,UnixFileMode.UserRead|UnixFileMode.UserWrite);
            try
            {
                if(File.Exists(checkpoint))return; // permissions are not enforced (running as root)
                WarpSession? session=null;
                try{Assert.ThrowsAny<UnauthorizedAccessException>(()=>session=new WarpSession(identity,Serilog.Log.Logger));}
                finally{session?.Dispose();}
            }
            finally{File.SetUnixFileMode(root,mode);}
            // Readable again, it restores; and a folder without a checkpoint still starts a new session.
            using(var restored=new WarpSession(identity,Serilog.Log.Logger))Assert.Equal(root,restored.Settings.Folders[0].Path);
            string fresh=Path.Combine(root,"fresh");
            using(var created=new WarpSession(new(1,2,4,fresh,Path.Combine(fresh,"tasks")),Serilog.Log.Logger))Assert.Empty(created.Movies);
        }
        finally{Directory.Delete(root,true);}
    }

    /// <summary>A movie of a denoising session at 1 Å whose aligned average has <paramref name="x"/>×<paramref name="y"/> pixels.</summary>
    private static WarpMovie Averaged(Fixture f,int x,int y)
    {
        f.Session.Apply(f.Session.Settings with{Denoise=true,TargetPixelSize=1});
        var movie=f.AddMovie();movie.ProcessingPath=Path.Combine(f.Root,"processing","x.eer");Directory.CreateDirectory(Path.GetDirectoryName(movie.ProcessingPath)!);
        var metadata=new Movie(movie.ProcessingPath,f.Root,[]){OptionsMovement=new ProcessingOptionsMovieMovement(),OptionsCTF=new ProcessingOptionsMovieCTF{Dimensions=new float3(x,y,1)}};
        metadata.SaveMeta();movie.MetadataPath=metadata.XMLPath;movie.AveragePath=metadata.AveragePath;Directory.CreateDirectory(metadata.AverageDir);
        IOHelper.WriteMapFloat(metadata.AveragePath,new global::Warp.Headers.HeaderMRC{Dimensions=new int3(x,y,1),PixelSize=new float3(1)},new float[x*y]);
        Directory.CreateDirectory(Path.GetDirectoryName(metadata.AverageDenoisedPath)!);File.WriteAllBytes(metadata.AverageDenoisedPath,[]);
        return movie;
    }
    [Fact]
    public void DenoisingRecordsTheMicrographsOwnPixelSizeAlongEachAxis()
    {
        // A denoised micrograph's sides are rounded to even pixels: 302×205 pixels of 1 Å become 50×34 of about 6 Å.
        using var f=new Fixture();var movie=Averaged(f,302,205);
        Invoke(f.Session,"ReadResult",movie,"denoise");
        var exact=MovieDenoising.DenoisedPixelSize(new int2(302,205),1);
        Assert.NotEqual(exact.X,exact.Y);Assert.NotEqual(MovieDenoising.Sampling(1),exact.X);
        Assert.Equal(exact.X,movie.EnhancedPixelSize,6);Assert.Equal(exact.Y,movie.EnhancedPixelSizeY,6);
        // Without denoising the average is picked, at its own pixel size.
        f.Session.Apply(f.Session.Settings with{Denoise=false});Invoke(f.Session,"ReadResult",movie,"denoise");
        Assert.Equal((1d,1d),(movie.EnhancedPixelSize,movie.EnhancedPixelSizeY));
    }
    [Fact]
    public void AnAverageWithoutSidesGivesNoPixelSize()
    {
        // A header of no pixels would record 0 Å and put every exported and drawn pick at the origin.
        using var f=new Fixture();var movie=Averaged(f,0,0);double before=movie.EnhancedPixelSize;
        var thrown=Assert.Throws<TargetInvocationException>(()=>Invoke(f.Session,"ReadResult",movie,"denoise"));
        Assert.IsType<InvalidDataException>(thrown.InnerException);Assert.Equal(before,movie.EnhancedPixelSize);
    }
    [Fact]
    public void ExtractionNamesTheMicrographThePicksWereMadeOn()
    {
        using var f=new Fixture();InstallModel(f.Session,f.Root,1);f.Session.Apply(f.Session.Settings with{Denoise=true});
        // Picks still current are extracted from the micrograph they were made on.
        var exact=f.AddMovie();exact.Picks=2;exact.DenoiseModel=1;exact.EnhancedPixelSize=6.01;exact.EnhancedPixelSizeY=5.99;exact.EnhancedPath=Path.Combine(f.Root,"exact.mrc");exact.ProcessingPath=Path.Combine(f.Root,"processing","exact.eer");
        f.Session.Apply(f.Session.Settings with{ParticleBounds=new(.1,1,0,null)});Assert.All(f.Session.Movies,m=>Assert.Equal(WarpStage.Extract,m.Stale));
        // New picks are extracted from the micrograph this task makes.
        var fresh=f.AddMovie();fresh.Completed.Clear();fresh.Done=0;fresh.EnhancedPixelSize=6;fresh.ProcessingPath=Path.Combine(f.Root,"processing","fresh.eer");
        f.Dispatch();
        var extracts=f.PendingTasks().Select(t=>t.Main.Single(c=>c.Name==WorkerCommandNames.MovieExportParticlesFromStar)).ToDictionary(c=>(string)c.Content[0]);
        Assert.Equal(2,extracts.Count);
        Assert.Equal(exact.EnhancedPath,extracts[exact.ProcessingPath].Content[9]);
        Assert.Equal(new Movie(fresh.ProcessingPath).AverageDenoisedPath,extracts[fresh.ProcessingPath].Content[9]);
    }
    [Fact]
    public void WithoutDenoisingExtractionConvertsPicksByTheNominalSize()
    {
        // Picks on the average need no header read: its pixel size is the target one.
        using var f=new Fixture();f.Session.Apply(f.Session.Settings with{Denoise=false});
        var picked=f.AddMovie();picked.Picks=2;picked.EnhancedPixelSize=picked.EnhancedPixelSizeY=(double)f.Session.Settings.TargetPixelSize;picked.EnhancedPath=Path.Combine(f.Root,"picked.mrc");picked.ProcessingPath=Path.Combine(f.Root,"processing","picked.eer");
        f.Session.Apply(f.Session.Settings with{ParticleBounds=new(.1,1,0,null)});Assert.Equal(WarpStage.Extract,picked.Stale);
        var fresh=f.AddMovie();fresh.Completed.Clear();fresh.Done=0;fresh.ProcessingPath=Path.Combine(f.Root,"processing","fresh.eer");
        f.Dispatch();
        var extracts=f.PendingTasks().Select(t=>t.Main.Single(c=>c.Name==WorkerCommandNames.MovieExportParticlesFromStar)).ToList();
        Assert.Equal(2,extracts.Count);Assert.All(extracts,c=>Assert.Equal(9,c.Content.Length));
    }
    [Fact]
    public async Task ExportedPicksAreConvertedAlongEachAxisByItsOwnPixelSize()
    {
        string root=Path.Combine(Path.GetTempPath(),"warp-export-axes-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            using var manager=new LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary>();var session=manager.GetOrCreate(new LiveSessionIdentity(1,1,1,root,Path.Combine(root,"tasks")));
            session.Apply(new WarpSettings { OutputPath=root, Pixel=1, TargetPixelSize=2 }.In(path: root));
            string processing=Path.Combine(root,"movie.eer");
            var metadata=new Movie(processing,root,[]){CTF=new CTF{Defocus=1.5m},CTFResolutionEstimate=3,OptionsMovement=new ProcessingOptionsMovieMovement(),OptionsCTF=new ProcessingOptionsMovieCTF{Dimensions=new float3(1000,1000,1)}};
            metadata.SaveMeta();Directory.CreateDirectory(metadata.AverageDir);
            IOHelper.WriteMapFloat(metadata.AveragePath,new global::Warp.Headers.HeaderMRC{Dimensions=new int3(8,8,1),PixelSize=new float3(2)},new float[64]);
            File.WriteAllBytes(processing,[]);string stack=Path.Combine(root,"stack.mrcs");File.WriteAllBytes(stack,[]);
            const string picks="data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n24 32 0.9 9\n";
            string picked=Path.Combine(root,"picked.star");File.WriteAllText(picked,picks);File.WriteAllText(Path.ChangeExtension(stack,".star"),picks);
            Field<List<WarpMovie>>(session,"_movies").Add(new WarpMovie
            {
                Id="m",Name="movie.eer",InputPath=processing,ProcessingPath=processing,MetadataPath=metadata.XMLPath,AveragePath=metadata.AveragePath,
                ParticleStarPath=picked,ParticleStackPath=stack,EnhancedPixelSize=5,EnhancedPixelSizeY=4,PixelSize=2,Ctf=3,Motion=1,Picks=1,Particles=1,
                Done=WarpStage.All,Completed=new(WarpTestSettings.StageKeysOf(session))
            });
            session.SetDisposition([0],WarpDisposition.Auto);
            var table=new Star((await session.ExportAsync(true,Path.Combine(root,"export"),root)).StarPath,"particles");
            // In the average's 2 Å pixels: 24 × 5 / 2 and 32 × 4 / 2.
            Assert.Equal(60,double.Parse(Assert.Single(table.GetColumn("rlnCoordinateX")),CultureInfo.InvariantCulture));
            Assert.Equal(64,double.Parse(Assert.Single(table.GetColumn("rlnCoordinateY")),CultureInfo.InvariantCulture));
        }
        finally{Directory.Delete(root,true);}
    }
}
