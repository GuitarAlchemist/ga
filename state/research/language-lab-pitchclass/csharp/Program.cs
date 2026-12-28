using System.Reflection;
using System.Runtime.Loader;
using System.Diagnostics;
static int Oracle(int m, int shift, bool invert)
{
    var result = 0;
    for (int i=0;i<12;i++) if ((m & (1<<i))!=0)
    {
        var n = ((long)(invert ? -i : i)+shift)%12;
        result |= 1 << (int)((n+12)%12);
    }
    return result;
}
static void Check(bool b,string why){if(!b)throw new Exception(why);}
var folder=Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (ctx,name) =>
{
    var path=Path.Combine(folder,name.Name+".dll");
    return File.Exists(path)?ctx.LoadFromAssemblyPath(path):null;
};
var asm=AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(folder,"GA.Domain.Core.dll"));
var t=asm.GetType("GA.Domain.Core.Theory.Atonal.PitchClassSetId",throwOnError:true)!;
var ctor=t.GetConstructor([typeof(int)])!;
var value=t.GetProperty("Value")!;
var rotate=t.GetMethod("Transpose")!;
var inverse=t.GetProperty("Inverse")!;
var tp=t.GetProperty("TranspositionPrimeForm")!;
var ti=t.GetProperty("PrimeForm")!;
int V(object o)=>(int)value.GetValue(o)!;
var sw=Stopwatch.StartNew();
int nt=0,ni=0,rotations=0;
foreach(var m in Enumerable.Range(0,4096))
{
    var a=ctor.Invoke([m]); var at=m; var ai=m;
    for(int n=-12;n<12;n++){
        var expected=Oracle(m,n,false); var reflected=Oracle(m,n,true);
        Check(V(rotate.Invoke(a,[n])!)==expected,$"rotate {m}/{n}"); rotations++;
        at=Math.Min(at,expected); ai=Math.Min(ai,Math.Min(expected,reflected));
    }
    Check(V(inverse.GetValue(a)!)==Oracle(m,0,true),$"mirror {m}");
    Check(V(tp.GetValue(a)!)==at,$"T {m}");
    Check(V(ti.GetValue(a)!)==ai,$"TI {m}");
    foreach(var n in new[]{int.MinValue,int.MaxValue}) Check(V(rotate.Invoke(a,[n])!)==Oracle(m,n,false),$"extreme {m}/{n}");
    if(m==at)nt++; if(m==ai)ni++;
}
foreach(var m in new[]{-1,4096,int.MinValue,int.MaxValue}){
    bool refused=false;
    try{ctor.Invoke([m]);}catch(TargetInvocationException e) when(e.InnerException is ArgumentException){refused=true;}
    Check(refused,$"mask invalid accepted {m}");
}
Check(nt==352&&ni==224,"classes");
Console.WriteLine($"GA actual DLL reflection PASS {rotations} signed rotations + 8192 extreme + 4096 inversion + 8192 prime, 4 invalid masks, classes {nt}/{ni}; elapsed {sw.Elapsed.TotalMilliseconds:F1}ms (reflection; NOT native benchmark)");
