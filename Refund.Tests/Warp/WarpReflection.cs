using System.Reflection;
using System.Runtime.InteropServices;

namespace Refund.Tests.Warp;

/// <summary>A session's private state, for tests its public surface cannot reach; and FIFOs, for reads that block.</summary>
internal static class WarpReflection
{
    private const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    public static T Field<T>(object obj,string name)=>(T)obj.GetType().GetField(name,Private)!.GetValue(obj)!;
    public static void SetField(object obj,string name,object? value)=>obj.GetType().GetField(name,Private)!.SetValue(obj,value);
    public static object? Invoke(object obj,string name,params object[] args)=>obj.GetType().GetMethod(name,Private)!.Invoke(obj,args);
    [DllImport("libc",SetLastError=true)] public static extern int mkfifo(string path,uint mode);
}
