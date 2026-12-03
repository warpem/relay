namespace Refund.Services.LiveSession;
/// <summary>
/// The stages each item of a live session goes through, in order, and the stages whose results each one's are made from.
/// An item records each finished stage under the key it was made with (see <see cref="StageKey"/>): a result is current
/// while that key is the one the item's settings give now. Which key applies to an item, and what holds a stage back, is
/// the session's.
/// </summary>
internal sealed class StageChain(string[] order,Func<string,string[]> inputs)
{
    public IReadOnlyList<string> Order=>order;
    /// <summary>Whether <paramref name="completed"/> holds the stage's result made under <paramref name="key"/>.</summary>
    public static bool Current(IReadOnlyDictionary<string,ulong> completed,string stage,ulong key)=>completed.TryGetValue(stage,out ulong value)&&value==key;
    /// <summary>The stages not <paramref name="current"/>, in order, up to the first one <paramref name="blocked"/> holds back.</summary>
    public string[] Pending(Func<string,bool> current,Func<string,bool> blocked)
    {
        var stages=new List<string>();
        foreach(string stage in order)
        {
            if(current(stage))continue;
            if(blocked(stage))break;
            stages.Add(stage);
        }
        return stages.ToArray();
    }
    /// <summary>
    /// The recorded stages to make anew when the results of <paramref name="missing"/> are gone: those, and every recorded
    /// stage made from one of them.
    /// </summary>
    public HashSet<string> Redo(IReadOnlyDictionary<string,ulong> completed,IReadOnlySet<string> missing)
    {
        var redo=new HashSet<string>();
        foreach(string stage in order)if(completed.ContainsKey(stage)&&(missing.Contains(stage)||inputs(stage).Any(redo.Contains)))redo.Add(stage);
        return redo;
    }
}
