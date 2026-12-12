using System.Reflection;
using System.Runtime.Loader;
var steam = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)+"/.local/share/Steam/steamapps/";
var game = steam+"common/Slay the Spire 2/";
var rt = steam+"workshop/content/2868840/3747602295/";
AssemblyLoadContext.Default.Resolving += (ctx,name)=>{
 foreach (var dir in new[]{game+"data_sts2_linuxbsd_x86_64/",game+"mods/sts2_lan_coop/",rt+"shared/",rt+"compat/0.114.0/",rt}) {
 var path=dir+name.Name+".dll"; if(File.Exists(path))return ctx.LoadFromAssemblyPath(path); }return null;};
if(args.Length!=1)throw new ArgumentException("Pass the path to a copied LAN manifest.json");
var plugin=Assembly.LoadFrom(Path.GetFullPath("src/bin/Release/net9.0/LanCrew.dll")).GetType("LanCrew.Plugin",true);
plugin.GetMethod("Init").Invoke(null,null);
object Invoke(string name, params object[] args)=>plugin.GetMethod(name, BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,args);
var core=Assembly.Load("sts2_lan_coop");
var gameAsm=Assembly.Load("sts2");
Console.WriteLine(gameAsm.GetType("MegaCrit.Sts2.Core.Multiplayer.Game.INetHostGameService").GetEvent("ClientDisconnected").EventHandlerType.GetMethod("Invoke"));
foreach(var type in new[]{"Saves.SaveManager","Runs.RunManager","Runs.RunState"})foreach(var m in gameAsm.GetType("MegaCrit.Sts2.Core."+type).GetMethods().Where(m=>m.Name.Contains("SaveRun")||m.Name.Contains("CurrentRoom")||m.Name.Contains("Serializ")||m.Name.Contains("Transition")))Console.WriteLine(m);
var root=Directory.CreateTempSubdirectory("lancrew-");
try {
 dynamic cat=Activator.CreateInstance(core.GetType("Sts2LanCoop.Core.RunCatalog"),root.FullName,Enum.ToObject(core.GetType("Sts2LanCoop.Core.RunKind"),0));
 var fixture=Path.GetFullPath(args[0]);
 dynamic e=System.Text.Json.JsonSerializer.Deserialize(File.ReadAllText(fixture),core.GetType("Sts2LanCoop.Core.RunEntry"));
 byte[] payload=File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(fixture),"revisions",(string)e.Revision,"native-run.save"));
 string room=(string)Invoke("Room",(object)payload);
 if(room=="房间未知"||(string)Invoke("Room",(object)new byte[]{0})!="房间未知")throw new Exception("room");
 int Limit(int n){var opt=Invoke("ParseOptions",System.Text.Json.JsonSerializer.Serialize(new{Backups=n,Corner=1,Opacity=50}));return (int)opt.GetType().GetProperty("Backups").GetValue(opt);}
 if(Limit(0)!=5||Limit(11)!=5||Limit(1)!=1||Limit(10)!=10)throw new Exception("settings");
 Console.WriteLine("PASS: room="+room+", unknown fallback, options bounds");
 for(int i=0;i<32;i++) {
 e.GetType().GetProperty("Floor").SetValue(e,i/2);
 e=cat.Commit(e,payload);cat.Prune(e,Array.Empty<string>());
 }
 var floors=((System.Collections.IEnumerable)Invoke("Floors",cat,e)).Cast<dynamic>().ToList();
 if(floors.Count!=12 || floors.Last().Floor!=4)throw new Exception("floor count "+floors.Count);
 var old=floors.Last();dynamic fork=Invoke("Branch",cat,e,old.Revision);
 if(fork.Id==e.Id||!payload.SequenceEqual((byte[])cat.ReadPayload(fork)))throw new Exception("branch");
 File.WriteAllBytes(Path.Combine(root.FullName,(string)e.Id,"revisions",(string)old.Revision,"native-run.save"),[0]);
 try{Invoke("Branch",cat,e,old.Revision);throw new Exception("corrupt accepted");}catch(TargetInvocationException ex)when(ex.InnerException is IOException){}
 if(!payload.SequenceEqual((byte[])cat.ReadPayload(e)))throw new Exception("original");
 var lib=core.GetType("Sts2LanCoop.Mod.SaveLibrary");
 var match=core.GetType("Sts2LanCoop.Mod.RunStorage").GetMethod("Matches",BindingFlags.Static|BindingFlags.NonPublic);
 var active=lib.GetProperty("ActiveEntry");
 string key=e.SourceKey;
 bool Matches(object entry)=>(bool)match.Invoke(null,new object[]{cat,entry,key});
 if(fork.SourceKey==key)throw new Exception("shared key");
 fork.GetType().GetProperty("SourceKey").SetValue(fork,key);
 fork=cat.Commit(fork,payload);
 active.SetValue(null,fork);
 if(!Matches(fork)||Matches(e))throw new Exception("branch end targets original");
 active.SetValue(null,e);
 if(Matches(fork)||!Matches(e))throw new Exception("original end targets branch");
 active.SetValue(null,null);
 cat.Retire(fork.Id,fork.Revision,"deleted","");
 if(cat.IsRetired(e.Id,key,null))throw new Exception("retired original");
 var vault=Activator.CreateInstance(cat.GetType(),Path.Combine(root.FullName,"crew-backups"),Enum.ToObject(core.GetType("Sts2LanCoop.Core.RunKind"),0));
 if(!payload.SequenceEqual((byte[])vault.ReadPayload(vault.Read(e.Revision))))throw new Exception("backup");
 e=cat.Commit(e,payload);
 if(!payload.SequenceEqual((byte[])cat.ReadPayload(e)))throw new Exception("parent not writable");
 Console.WriteLine("PASS: retention, corruption, branch commit, both end directions, delete, backup, parent rewrite");
 object db=cat; dynamic store=Invoke("Vault",db);
 Invoke("Backup",db,(object)e,"断线");
 if(((System.Collections.ICollection)store.List()).Count!=1)throw new Exception("duplicate backup");
 var keep=store.List()[0];
 Invoke("Toggle",(object)store,(object)keep);
 for(int i=0;i<23;i++){e=cat.Commit(e,payload.Append((byte)i).ToArray());Invoke("Backup",db,(object)e,"断线");}
 if(((System.Collections.ICollection)store.List()).Count!=6||!(bool)Invoke("Favorite",(object)store,(object)keep))throw new Exception("rotation");
 dynamic restored=Invoke("Restore",db,(object)keep,(object)e.Owner);
 if(restored.Id==e.Id||!payload.SequenceEqual((byte[])cat.ReadPayload(restored)))throw new Exception("restore");
 try{Invoke("Restore",db,(object)keep,0UL);throw new Exception("owner bypass");}catch(TargetInvocationException ex)when(ex.InnerException is IOException){}
 if(!(bool)Invoke("CheckBuild",game+"release_info.json"))throw new Exception("build");
 var fake=Path.Combine(root.FullName,"future.json");File.WriteAllText(fake,System.Text.Json.JsonSerializer.Serialize(new {version="v0.116.0",commit="unknown"}));
 if((bool)Invoke("CheckBuild",fake))throw new Exception("unknown build accepted");
 Console.WriteLine("PASS: duplicate suppression, 5 auto + favorite, restore, owner and build checks");
}finally{root.Delete(true);}
foreach (var name in new[]{"RitsuLibSidecarHighLevelSend","RitsuLibSidecarDeliverySemantics","RitsuLibSidecarBus"}) {
 var t=Assembly.Load("STS2-RitsuLib.Runtime").GetType("STS2RitsuLib.Networking.Sidecar."+name,true);
 Console.WriteLine(name+" public="+t.IsPublic); if(t.IsEnum) Console.WriteLine(string.Join(",",Enum.GetNames(t)));
 foreach(var m in t.GetMethods().Where(m=>m.Name is "RegisterHandler" or "TrySendAsClient" or "TrySendAsHostBroadcast").DistinctBy(m=>m.Name)) Console.WriteLine(m.ReturnType+" "+string.Join(" ",m.GetParameters().Select(p=>p.Name+"="+p.DefaultValue)));}
