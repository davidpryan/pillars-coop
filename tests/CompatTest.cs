// Applies the exact lookups listed in Compatibility.cs to the reference game assembly,
// metadata only (reflection-only load: no game code runs).
using System; using System.Collections.Generic; using System.IO; using System.Reflection; using System.Text.RegularExpressions;
static class CompatTest {
  const BindingFlags Any = BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static;
  static int Main(string[] a){
    string dir=a[0], src=File.ReadAllText(a[1]);
    AppDomain.CurrentDomain.ReflectionOnlyAssemblyResolve += (s,e)=>{ string n=new AssemblyName(e.Name).Name; string p=Path.Combine(dir,n+".dll"); return File.Exists(p)?Assembly.ReflectionOnlyLoadFrom(p):Assembly.ReflectionOnlyLoad(e.Name); };
    Assembly game=Assembly.ReflectionOnlyLoadFrom(Path.Combine(dir,"Assembly-CSharp.dll"));
    Assembly unity=Assembly.ReflectionOnlyLoadFrom(Path.Combine(dir,"UnityEngine.dll"));
    var vars=new Dictionary<string,Type>(); int checks=0, missing=0;
    foreach(Match m in Regex.Matches(src,@"(?:Type (\w+) = )?Find\(game, ""([^""]+)"", missing\)")){ Type t=game.GetType(m.Groups[2].Value,false); checks++; if(t==null){missing++; Console.WriteLine("MISSING type "+m.Groups[2].Value);} if(m.Groups[1].Success) vars[m.Groups[1].Value]=t; }
    foreach(Match m in Regex.Matches(src,@"(Method|Property|Field)\((\w+), ""(\w+)"", missing((?:, [\w\(\)]+)*)\);")){
      Type t; if(!vars.TryGetValue(m.Groups[2].Value,out t)||t==null){ Console.WriteLine("SKIP (no type) "+m.Value); missing++; continue; }
      checks++; string name=m.Groups[3].Value; bool ok;
      if(m.Groups[1].Value=="Property") ok=t.GetProperty(name,Any)!=null;
      else if(m.Groups[1].Value=="Field") ok=t.GetField(name,Any)!=null;
      else { var args=new List<Type>(); foreach(string raw in m.Groups[4].Value.Split(new[]{", "},StringSplitOptions.RemoveEmptyEntries)){ if(raw=="typeof(GameObject)") args.Add(unity.GetType("UnityEngine.GameObject",true)); else args.Add(vars[raw]); } ok=t.GetMethod(name,Any,null,args.ToArray(),null)!=null; }
      if(!ok){missing++; Console.WriteLine("MISSING "+t.Name+"."+name);} }
    Console.WriteLine(checks+" lookups, "+missing+" missing"); return missing==0 && checks>=38 ? 0 : 1; }
}
