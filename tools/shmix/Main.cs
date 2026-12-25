// Puts the shaders of the game, other mods and this mod together the way the game does, and writes them out for glslang.
// shmix <out> <game assets/game> [mod assets folder ...]    env DARK=<Dark Vision's shaderpatches folder>
using System.Runtime.Loader; using System.Text.RegularExpressions;
AssemblyLoadContext.Default.Resolving += (c, n) => { foreach (var d in new[]{"/home/user/vs/srv27","/home/user/vs/srv27/Lib","/home/user/vs/srv27/Mods"}) { var f=Path.Combine(d,n.Name+".dll"); if (File.Exists(f)) return c.LoadFromAssemblyPath(f);} return null; };
if(args[0]=="wire") Wire.Go(args[1]); else Run.Go(args);
static class Run {
 public static void Go(string[] a){
  string dir=a[0]; Directory.CreateDirectory(dir); foreach(var f in Directory.GetFiles(dir)) File.Delete(f);
  var inc=new Dictionary<string,string>(); var sh=new Dictionary<string,string>();
  foreach(var f in Directory.GetFiles(a[1]+"/shaderincludes")) inc[Path.GetFileName(f).ToLower()]=File.ReadAllText(f);
  foreach(var f in Directory.GetFiles(a[1]+"/shaders")) sh[Path.GetFileName(f)]=File.ReadAllText(f);
  var gameInc=inc.Keys.ToHashSet();
  foreach(var m in a.Skip(2)) foreach(var f in Directory.GetFiles(m,"*sh",SearchOption.AllDirectories)){ var n=Path.GetFileName(f); if(!Regex.IsMatch(n,@"\.(ash|vsh|fsh)$")) continue;
    var t=File.ReadAllText(f); if(sh.ContainsKey(n)&&!gameInc.Contains(n)&&(f.Contains("/game/")||m.Contains("/fz"))) sh[n]=t; else { inc[n.ToLower()]=t; if(m.Contains("/fz")) sh[n]=t; else if(t.Contains("#version")&&!sh.ContainsKey(n)) sh[n]=t; } }
  foreach(var n in new[]{"farland","space"}) foreach(var e in new[]{".vsh",".fsh"}) sh[n+e]=File.ReadAllText("/home/user/vs/mod/vsglobe/assets/vsglobe/shaders/"+n+e);
  var dark=new List<(string t,string has,List<(string op,string mt,string pat,string con)> ps)>();
  if(Environment.GetEnvironmentVariable("DARK") is {Length:>0} dv) foreach(var f in Directory.GetFiles(dv,"*.txt")){ var t=File.ReadAllText(f).Replace("\r","");
    var ps=new List<(string,string,string,string)>(); foreach(Match m in Regex.Matches(t,@"@@patch \S+\nop: (\w+)\nmatch: (\w+)\n(?:flags:[^\n]*\n)?@@pattern\n(.*?)\n@@content\n(.*?)@@end",RegexOptions.Singleline)) ps.Add((m.Groups[1].Value,m.Groups[2].Value,m.Groups[3].Value,m.Groups[4].Value));
    dark.Add((Regex.Match(t,@"@@target (\S+)").Groups[1].Value,Regex.Match(t,@"@@target_contains (\S+)").Groups[1].Value,ps)); }
  string Inc(string s,HashSet<string> seen)=>Regex.Replace(s,@"^#include\s+(.*)",m=>{var n=m.Groups[1].Value.Trim().ToLower(); if(!seen.Add(n)) return ""; if(!inc.TryGetValue(n,out var x)){Console.WriteLine("missing include "+n);return "";} return Inc(x,seen);},RegexOptions.Multiline);
  foreach(var (n,src) in sh){ var c=Inc(src,new()).Replace("\r","");
   foreach(var d in dark) if(d.t==n||d.has!=""&&n.EndsWith(".vsh")&&c.Contains(d.has)) foreach(var (op,mt,pat,con) in d.ps){ var ms=Regex.Matches(c,mt=="regex"?pat:Regex.Escape(pat),RegexOptions.Singleline); if(ms.Count!=1){if(n.EndsWith(".fsh"))Console.WriteLine($"dark {n}: {ms.Count} x {pat.Split('\n')[0]}");continue;} var m=ms[0];
     c=op=="insert_before"?c.Insert(m.Index,con):op=="insert_after"?c.Insert(m.Index+m.Length,"\n"+con):c.Remove(m.Index,m.Length).Insert(m.Index,con);}
   var before=c; string pass=n[..^4]; 
   c=n.EndsWith(".vsh")?VSGlobe.OtherShaders.Vertex(c,pass):VSGlobe.OtherShaders.Fragment(c,pass,a.Any(x=>x.Contains("agx")));
   var twice=n.EndsWith(".vsh")?VSGlobe.OtherShaders.Vertex(c,pass):VSGlobe.OtherShaders.Fragment(c,pass,a.Any(x=>x.Contains("agx"))); if(twice!=c) Console.WriteLine("NOT THE SAME TWICE "+n);
   if(Environment.GetEnvironmentVariable("SAY")!=null&&before!=c) Console.WriteLine("changed "+n+(c.Contains("globeCurve")?" bend":"")+(c.Contains("globeDip")?" dip":"")+(c.Contains("vsglobeFar")?" far":""));
   File.WriteAllText(Path.Combine(dir,n),c); }
 }}

// Puts the patches on the real classes of the client and plays the compiling of shaders without a graphics card
static class Wire {
 class Log : Vintagestory.API.Common.LoggerBase { protected override void LogImpl(Vintagestory.API.Common.EnumLogType t,string m,params object[] a)=>Console.WriteLine("  log "+t+": "+string.Format(m,a)); }
 static bool Fake(object shader, ref bool __result){ var c=(string)shader.GetType().GetProperty("Code").GetValue(shader); __result=!c.Contains("BROKEN")&&!(c.Contains("NOBEND")&&c.Contains("bendGlobe(")); Console.WriteLine("  compiled "+c.Length+" -> "+__result); return false; }
 public static void Go(string dir){
  var h=new HarmonyLib.Harmony("wire"); var lib=System.Reflection.Assembly.LoadFrom(dir+"/VintagestoryLib.dll");
  var plat=lib.GetType("Vintagestory.Client.NoObf.ClientPlatformWindows"); var m=HarmonyLib.AccessTools.DeclaredMethod(plat,"CompileShader");
  h.Patch(m,prefix:new HarmonyLib.HarmonyMethod(typeof(Wire).GetMethod("Fake",(System.Reflection.BindingFlags)60)){priority=-5});
  VSGlobe.OtherShaders.ApplyClient(h); HarmonyLib.AccessTools.Field(typeof(VSGlobe.OtherShaders),"log").SetValue(null,new Log());
  var p=System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(plat); var st=lib.GetType("Vintagestory.Client.NoObf.Shader");
  foreach(var (name,extra) in new[]{("chunkopaque.vsh",""),("chunkopaque.vsh","NOBEND"),("chunkopaque.vsh","BROKEN"),("chunkopaque.fsh","vec3 applyDesaturation( mix(1, 0.7, smoothstep(")}){
   var s=Activator.CreateInstance(st); HarmonyLib.AccessTools.Field(st,"Filename").SetValue(s,name); st.GetProperty("Type").SetValue(s,Enum.Parse(st.GetProperty("Type").PropertyType,name.EndsWith("vsh")?"VertexShader":"FragmentShader"));
   var code="#version 330 core\n//"+extra+"\n"+File.ReadAllText("/tmp/m/raw/"+(name.EndsWith("vsh")?"vertexwarp.vsh":"none")); st.GetProperty("Code").SetValue(s,code);
   var r=m.Invoke(p,new[]{s}); var after=(string)st.GetProperty("Code").GetValue(s); Console.WriteLine(name+" "+extra+": works "+r+", bends "+after.Contains("bendGlobe(")+", whole numbers "+!after.Contains("mix(1,")); }
 }}