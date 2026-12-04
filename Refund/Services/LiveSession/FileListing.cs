using System.Diagnostics;

namespace Refund.Services.LiveSession;
/// <summary>The size and write time of the file an entry leads to (see <see cref="Of"/>).</summary>
internal readonly record struct FileStats(long Length,long WriteTicks)
{
    /// <summary>
    /// The size and time of the file holding the data: a link's final target (the link's own size and time stay put when
    /// the file changes), else <paramref name="entry"/>'s. Null when the file, or a link's target, is missing, a folder,
    /// or cannot be read.
    /// </summary>
    public static FileStats? Of(FileInfo entry)
    {
        try
        {
            if(entry.LinkTarget==null)return entry.Exists?new FileStats(entry.Length,entry.LastWriteTimeUtc.Ticks):null;
            // Targets are joined to their link's path as text, which drops "..", without asking the filesystem: through a
            // linked folder (ln -sr links reached via a linked input folder) that path is missing, or another file.
            FileSystemInfo hop=entry;bool joinedAsText=true;
            for(int hops=0;hop.LinkTarget is string target;hops++)
            {
                if(hops==40)throw new IOException($"Too many levels of links at {entry.FullName}.");
                joinedAsText&=!target.Split('/','\\').Contains("..");hop=hop.ResolveLinkTarget(false)!;
            }
            if(joinedAsText&&hop is FileInfo {Exists:true} file)return new FileStats(file.Length,file.LastWriteTimeUtc.Ticks);
            // The kernel follows the links; opening costs a lock round trip on NFS, so only when the text can't be trusted.
            // A broken link, a loop or a folder throws.
            using var handle=File.OpenHandle(entry.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            return new FileStats(RandomAccess.GetLength(handle),File.GetLastWriteTimeUtc(handle).Ticks);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return null;}
    }
}
/// <summary>
/// Where a listing looks: the files in <see cref="Path"/> (and its subfolders, if <see cref="Recursive"/>) that match
/// <see cref="Pattern"/> and are at least <see cref="MinimumBytes"/> long, and not empty. <see cref="Output"/> is the session's
/// own folder, whose files are never listed.
/// </summary>
internal sealed record ListedFolder(string Path,string Pattern,bool Recursive,long MinimumBytes,string Output);
/// <summary>A file the session has a row for: where the row's file was found, its size and time then, and whether it had settled.</summary>
internal readonly record struct KnownFile(string Path,string Name,FileStats Source,bool Settled);
/// <summary>How a pass ended: <see cref="Failure"/> when the folder could not be read; <see cref="OnlySessionFiles"/> when every match was another session's file.</summary>
internal readonly record struct ListingPass(bool OnlySessionFiles,Exception Failure);
/// <summary>
/// Finds a live session's input files in one folder. A pass lists the whole tree a tick at a time, and a new file is confirmed
/// once a second look finds it unchanged for 2 s; files of rows the session already has are measured again for changes. The
/// session takes the confirmed files (<see cref="TakeFound"/>) and makes their rows.
/// Not thread-safe: the session calls it outside its lock, on its processing loop, except where a member says otherwise; the
/// listing takes the lock itself where it reads or changes the session's rows, and calls the session's callbacks under it.
/// </summary>
/// <param name="rows">The session's rows, read as a pass starts to find the files that moved.</param>
/// <param name="byPath">The session's rows by where their file was found.</param>
/// <param name="acquired">When a file was recorded, in ticks: files found together are taken in that order.</param>
/// <param name="changed">A row's file was found with another size or time: the row starts over, and the file waits to settle again.</param>
/// <param name="settled">A row waiting for its file to settle can be processed.</param>
/// <param name="starting">Runs as a pass starts, once the folder could be read, after <paramref name="rows"/> was read.</param>
internal sealed class FileListing<TRow>(object sync,IEnumerable<TRow> rows,IReadOnlyDictionary<string,TRow> byPath,Func<TRow,KnownFile> describe,
    Func<string,FileStats,long> acquired,Action<TRow,FileStats> changed,Action<TRow> settled,Action starting) where TRow:class
{
    /// <summary>Files seen with these size and time at that moment, waiting to settle; not saved.</summary>
    private readonly Dictionary<string,(long Length,long WriteTicks,DateTime Observed)> _candidates=new(StringComparer.Ordinal);
    /// <summary>The pass under way; null between passes.</summary>
    private IEnumerator<string> _pass;
    /// <summary>The folder the last pass started with.</summary>
    private ListedFolder _listedFolder;
    /// <summary>New files the pass under way saw still changing, and how many the last one left waiting.</summary>
    private readonly List<(string Path,long Acquired)> _passWaiting=[];
    private int _waiting;
    /// <summary>
    /// New files the last pass saw still changing, earliest recorded first. Each is looked at again on its own from 2 s
    /// after that pass (<see cref="Recheck"/>), rather than at the next one, which over a large tree comes up to a minute
    /// later.
    /// </summary>
    private readonly Queue<string> _recheck=new();
    private DateTime _recheckAfter;
    /// <summary>
    /// Files a pass confirmed, by path, with when they were recorded and the row of one that moved here. They are taken when
    /// the pass ends, in that order (<see cref="TakeFound"/>): a pass takes many ticks over a large folder.
    /// </summary>
    private readonly Dictionary<string,(string Name,FileStats Source,long Acquired,TRow Moved)> _found=new(StringComparer.Ordinal);
    /// <summary>Time spent in the pass so far, not counting the waits between ticks.</summary>
    private TimeSpan _passTime;
    /// <summary>The wait after the last pass.</summary>
    private TimeSpan _rescan;
    private bool _verifyKnown;
    private DateTime _nextVerification;
    private Dictionary<string,TRow> _moved=[];
    private readonly HashSet<string> _duplicates=new(StringComparer.Ordinal);
    private bool _passFound;
    private int _passSessionFiles;
    /// <summary>A pass looks at this many files a tick at most, and for 250 ms at most.</summary>
    internal const int EntriesPerTick=16384;
    /// <summary>
    /// The wait before the next pass. Each pass lists the whole tree (and measures its new files) on a shared filesystem,
    /// so a large tree waits ten times as long as its last pass took; a small one is listed again after 3 s, which finds new
    /// files promptly.
    /// </summary>
    internal static TimeSpan RescanInterval(TimeSpan pass)=>TimeSpan.FromTicks(Math.Clamp(pass.Ticks*10,3*TimeSpan.TicksPerSecond,60*TimeSpan.TicksPerSecond));
    /// <summary>Where to look; the session sets it with its settings, while no pass is under way.</summary>
    public ListedFolder Folder{get;set;}
    /// <summary><see cref="Folder"/> was set since the last pass started.</summary>
    public bool FolderChanged=>!ReferenceEquals(_listedFolder,Folder);
    /// <summary>When the next pass starts; a run starts one at once.</summary>
    public DateTime NextPass{get;set;}
    /// <summary>A pass is under way.</summary>
    public bool Listing=>_pass!=null;
    /// <summary>A pass is under way, or the next is due.</summary>
    public bool PassDue=>_pass!=null||DateTime.UtcNow>=NextPass;
    /// <summary>No pass is under way, and the files the last one left waiting are due a look of their own.</summary>
    public bool RecheckDue=>_pass==null&&_recheck.Count>0&&DateTime.UtcNow>=_recheckAfter;
    /// <summary>Leaves the files the last pass saw changing to the next pass.</summary>
    public void ClearRecheck()=>_recheck.Clear();
    /// <summary>At the end of a run: the pass under way is dropped, and the next starts over.</summary>
    public void EndPass(){_pass?.Dispose();_pass=null;}
    /// <summary>
    /// New files seen but not yet confirmed, and when the next look is; <c>Checking</c> while a pass or a look at the waiting
    /// files is under way or due, with no next look then.
    /// </summary>
    public (int Waiting,bool Listing,bool Checking,DateTime? NextCheck) Progress
    {
        get
        {
            bool listing=_pass!=null,checking=listing||_recheck.Count>0&&DateTime.UtcNow>=_recheckAfter;
            // A pass confirms what the last one left waiting: until it has seen as many, that count stands.
            int waiting=listing?Math.Max(_passWaiting.Count+_found.Count,_waiting):_recheck.Count;
            return (waiting,listing,checking,checking?null:_recheck.Count>0?_recheckAfter:NextPass);
        }
    }
    /// <summary>Under the session's lock: a file the session found changed waits from now to settle again.</summary>
    public void Unsettled(string path,FileStats source)=>_candidates[path]=(source.Length,source.WriteTicks,DateTime.UtcNow);
    /// <summary>Under the session's lock: a file the session made a row for, or moved a row to, waits no longer.</summary>
    public void Forget(string path)=>_candidates.Remove(path);
    /// <summary>
    /// A confirmed file the session does not take (the same file as one found without links, a name it skips): later passes
    /// pass over it, until the folder changes.
    /// </summary>
    public void Ignore(string path){_duplicates.Add(path);lock(sync)_candidates.Remove(path);}
    /// <summary>
    /// Lists for one tick, from where the last tick left off; returns how the pass ended, or null while it goes on. A pass
    /// that ended leaves its confirmed files to <see cref="TakeFound"/>.
    /// </summary>
    public ListingPass? List(CancellationToken token)
    {
        var time=Stopwatch.StartNew();
        try
        {
            if(_pass==null)
            {
                // Files a pass cut off by a stop had confirmed are found again (they stay settled), in order with this pass's.
                _found.Clear();
                // Subfolders that cannot be read (lost+found, a share's system folders) are passed over rather than stopping
                // every pass there; the folder itself still has to be readable, rather than looking empty.
                using(var root=Directory.EnumerateFileSystemEntries(Folder.Path).GetEnumerator())root.MoveNext();
                _pass=Directory.EnumerateFiles(Folder.Path,Folder.Pattern,new EnumerationOptions{RecurseSubdirectories=Folder.Recursive,IgnoreInaccessible=true,MaxRecursionDepth=32}).GetEnumerator();
                if(FolderChanged){_listedFolder=Folder;_duplicates.Clear();_nextVerification=DateTime.MinValue;}
                // Files found before are looked at again once a minute, not every pass, to notice one made anew; on a tree that
                // takes long to list, every other pass at most.
                _verifyKnown=DateTime.UtcNow>=_nextVerification;
                if(_verifyKnown)_nextVerification=DateTime.UtcNow+TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMinute,2*_rescan.Ticks));
                lock(sync){_moved=MovedRows();starting();}
                _passFound=false;_passSessionFiles=0;_passTime=TimeSpan.Zero;
                // The pass looks at the files still waiting itself.
                _passWaiting.Clear();_waiting=_recheck.Count;_recheck.Clear();
            }
            int count=0;
            while(count<EntriesPerTick&&time.ElapsedMilliseconds<250)
            {
                token.ThrowIfCancellationRequested();
                if(!_pass.MoveNext())
                {
                    _pass.Dispose();_pass=null;
                    foreach(var (waiting,_) in _passWaiting.OrderBy(w=>w.Acquired).ThenBy(w=>w.Path,StringComparer.Ordinal))_recheck.Enqueue(waiting);
                    _passWaiting.Clear();_recheckAfter=DateTime.UtcNow.AddSeconds(2);
                    NextPass=DateTime.UtcNow+(_rescan=RescanInterval(_passTime+time.Elapsed));
                    // Every match another session's: the folder is, or holds only, another session's processing folder.
                    return new(!_passFound&&_passSessionFiles>0,null);
                }
                string path=Path.GetFullPath(_pass.Current);
                if(path.StartsWith(Path.GetFullPath(Folder.Output)+Path.DirectorySeparatorChar,StringComparison.Ordinal))continue;
                // Another session's files (its links to its inputs, its results) when the folder holds its job, and files
                // found already without links.
                if(IsSessionFile(Path.GetFileName(path))){_passSessionFiles++;continue;}
                _passFound=true;if(_duplicates.Contains(path)||_found.ContainsKey(path))continue;
                lock(sync)if(!_verifyKnown&&byPath.TryGetValue(path,out var known)&&describe(known).Settled)continue;
                count++;
                // A link is measured by the file it leads to; one whose file is missing waits like a file not there yet.
                var info=new FileInfo(path);
                if(FileStats.Of(info) is not {} source)continue;
                bool largeEnough=source.Length>0&&source.Length>=Folder.MinimumBytes;
                TRow moved;
                lock(sync)
                {
                    if(byPath.TryGetValue(path,out var existing))
                    {
                        var file=describe(existing);
                        if(file.Source!=source){changed(existing,source);Unsettled(path,source);}
                        // Waits to settle are not saved: a row restored while waiting starts its wait again.
                        else if(largeEnough&&!file.Settled)
                        {
                            if(!_candidates.TryGetValue(path,out var stable))Unsettled(path,source);
                            else if(DateTime.UtcNow-stable.Observed>=TimeSpan.FromSeconds(2)){settled(existing);_candidates.Remove(path);}
                        }
                        continue;
                    }
                    if(!largeEnough)continue;
                    if(!_candidates.TryGetValue(path,out var observed)||observed.Length!=source.Length||observed.WriteTicks!=source.WriteTicks)
                    {Unsettled(path,source);_passWaiting.Add((path,acquired(info.Name,source)));continue;}
                    if(DateTime.UtcNow-observed.Observed<TimeSpan.FromSeconds(2)){_passWaiting.Add((path,acquired(info.Name,source)));continue;}
                    moved=MovedHere(info.Name,source);
                }
                if(moved!=null)_moved.Remove(info.Name);
                _found[path]=(info.Name,source,acquired(info.Name,source),moved);
            }
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){_pass?.Dispose();_pass=null;NextPass=DateTime.UtcNow.AddSeconds(10);return new(false,ex);}
        finally{_passTime+=time.Elapsed;}
        return null;
    }
    /// <summary>
    /// Looks again at the new files the last pass saw still changing, for 250 ms a tick, and confirms those unchanged for 2 s,
    /// as a pass would; the session takes them with <see cref="TakeFound"/>. One still changing waits its turn again; one
    /// gone or made a row meanwhile is dropped (the next pass finds it if it comes back).
    /// </summary>
    public void Recheck(CancellationToken token)
    {
        var time=Stopwatch.StartNew();
        try
        {
            for(int i=_recheck.Count;i>0&&time.ElapsedMilliseconds<250;i--)
            {
                token.ThrowIfCancellationRequested();
                string path=_recheck.Dequeue();
                (long Length,long WriteTicks,DateTime Observed) observed;
                lock(sync)if(byPath.ContainsKey(path)||!_candidates.TryGetValue(path,out observed))continue;
                if(DateTime.UtcNow-observed.Observed<TimeSpan.FromSeconds(2)){_recheck.Enqueue(path);continue;}
                var info=new FileInfo(path);
                if(FileStats.Of(info) is not {} source||source.Length==0||source.Length<Folder.MinimumBytes){lock(sync)_candidates.Remove(path);continue;}
                TRow moved;
                lock(sync)
                {
                    if(source.Length!=observed.Length||source.WriteTicks!=observed.WriteTicks){Unsettled(path,source);_recheck.Enqueue(path);continue;}
                    moved=MovedHere(info.Name,source);
                }
                if(moved!=null)_moved.Remove(info.Name);
                _found[path]=(info.Name,source,acquired(info.Name,source),moved);
            }
        }
        // The next pass looks at what is left.
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){_recheck.Clear();}
    }
    /// <summary>
    /// Takes the files confirmed since the last call, with the row of each that moved here. Folder listings are in no
    /// particular order (hashed directories, subfolders in turn), so a batch found together (a collection already there, a
    /// backlog) comes in the order it was recorded: by <c>acquired</c>, then by write time, then by path.
    /// </summary>
    public List<(string Path,string Name,FileStats Source,TRow Moved)> TakeFound()
    {
        var found=_found.OrderBy(f=>f.Value.Acquired).ThenBy(f=>f.Value.Source.WriteTicks).ThenBy(f=>f.Key,StringComparer.Ordinal).Select(f=>(f.Key,f.Value.Name,f.Value.Source,f.Value.Moved)).ToList();
        _found.Clear();return found;
    }
    /// <summary>A file a live session made for one of its rows: its name starts with the row's 64-digit id.</summary>
    private static bool IsSessionFile(string name)=>name.Length>65&&name[64]=='_'&&name.AsSpan(0,64).IndexOfAnyExcept("0123456789abcdef")<0;
    /// <summary>Rows by name whose file is outside the folder, as after it moved; null for a name used twice.</summary>
    private Dictionary<string,TRow> MovedRows()
    {
        string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder.Path))+Path.DirectorySeparatorChar;
        var moved=new Dictionary<string,TRow>(StringComparer.Ordinal);
        foreach(var row in rows){var file=describe(row);if(!file.Path.StartsWith(root,StringComparison.Ordinal))moved[file.Name]=moved.ContainsKey(file.Name)?null:row;}
        return moved;
    }
    /// <summary>
    /// Under the session's lock: the row of a file in the folder its data moved to (the session's folder pointed there), which
    /// keeps its row and results: one of that name outside the folder, of the same size, written within the same second.
    /// </summary>
    private TRow MovedHere(string name,FileStats source)=>_moved.TryGetValue(name,out var row)&&row!=null&&describe(row).Source is var known&&known.Length==source.Length&&Math.Abs(known.WriteTicks-source.WriteTicks)<TimeSpan.TicksPerSecond?row:null;
    /// <summary>
    /// The path <paramref name="path"/> leads to through the links on its way from the folder (the file, or folders below
    /// the folder); null when there are none, or one cannot be followed.
    /// </summary>
    private static string Unlinked(string path,string root)
    {
        try
        {
            string resolved=root;bool linked=false;
            foreach(string part in Path.GetRelativePath(root,path).Split(Path.DirectorySeparatorChar))
            {
                resolved=Path.Combine(resolved,part);
                if(new FileInfo(resolved).LinkTarget==null)continue;
                linked=true;resolved=new FileInfo(resolved).ResolveLinkTarget(true)?.FullName;if(resolved==null)return null;
            }
            return linked?Path.GetFullPath(resolved):null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return null;}
    }
    /// <summary>
    /// From any thread: whether a file found through links is also found without any, as the same file (a folder of links
    /// beside the files, a linked subfolder).
    /// </summary>
    public bool FoundWithoutLinks(string path,FileStats source)
    {
        string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder.Path));
        if(Unlinked(path,root) is not {} target||!target.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal)||Unlinked(target,root)!=null)return false;
        if(!Folder.Recursive&&Path.GetDirectoryName(target)!=root||target.StartsWith(Path.GetFullPath(Folder.Output)+Path.DirectorySeparatorChar,StringComparison.Ordinal))return false;
        if(!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(Folder.Pattern,Path.GetFileName(target),OperatingSystem.IsWindows()))return false;
        return FileStats.Of(new FileInfo(target))==source;
    }
}
