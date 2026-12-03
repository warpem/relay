using Refund.Services.LiveSession;
using Refund.Services.Warp;
using static Refund.Tests.Warp.WarpReflection;

namespace Refund.Tests.Warp;

/// <summary>A session in a folder of its own, with movies added straight to its catalog.</summary>
internal sealed class WarpSessionFixture:IDisposable
{
    public const string Header="data_particles\n\nloop_\n_rlnCoordinateX #1\n_rlnCoordinateY #2\n_rlnAutopickFigureOfMerit #3\n_wrpAutopickPower #4\n";
    public const string TwoPicks=Header+"10 20 0.5 1\n30 40 0.9 0.5\n";
    public string Root{get;}=Path.Combine(Path.GetTempPath(),"warp-session-"+Guid.NewGuid().ToString("N"));
    public LiveSessionManager<WarpSession, WarpSettings, WarpSessionSummary> Manager{get;}=new();
    public LiveSessionIdentity Identity{get;}
    public WarpSession Session{get;}
    public WarpSessionFixture(){Directory.CreateDirectory(Root);Identity=new(1,2,3,Root,Path.Combine(Root,"tasks"));Session=Manager.GetOrCreate(Identity);Session.Apply(new(){InputPath=Root});}
    /// <summary>A movie with every stage current and <paramref name="picks"/>; given <paramref name="extracted"/>, its extraction kept one particle.</summary>
    public WarpMovie AddMovie(string picks=TwoPicks,string? extracted=null){var row=Add(picks,extracted);Session.SetDisposition([row.Index],WarpDisposition.Auto);return row;}
    /// <summary>Movies as <see cref="AddMovie"/> makes them, added at once under the session's lock.</summary>
    public void AddMovies(int count){lock(Field<object>(Session,"_sync"))for(int k=0;k<count;k++)Add(TwoPicks,null);Session.SetDisposition([0],WarpDisposition.Auto);}
    private WarpMovie Add(string picks,string? extracted)
    {
        var movies=Field<List<WarpMovie>>(Session,"_movies");int index=movies.Count;string star=Path.Combine(Root,$"{index}.star");File.WriteAllText(star,picks);
        var row=new WarpMovie{Index=index,Id=index.ToString(),Name=index.ToString(),InputPath=Path.Combine(Root,$"{index}.eer"),ParticleStarPath=star,
            ParticleStackPath=Path.Combine(Root,$"{index}_warp.mrcs"),PixelSize=1,EnhancedPixelSize=1,EnhancedPixelSizeY=1,Done=WarpStage.All,
            PickingRevision=1,ExtractionRevision=1,Particles=extracted==null?0:1,Completed=new(Field<Dictionary<string,ulong>>(Session,"_stageKeys"))};
        if(extracted!=null)File.WriteAllText(row.ExtractedStarPath,extracted);
        movies.Add(row);return row;
    }
    public void Dispose(){Manager.Dispose();if(Directory.Exists(Root))Directory.Delete(Root,true);}
}
