using LanCrew;
using HarmonyLib;
using System.Reflection;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static void LobbyTests()
    {
        HudLifetimeTests();
        var queue=new FrameJobs();
        var seen=new List<int>();
        foreach(var i in Enumerable.Range(0,21))queue.Add(()=>seen.Add(i));
        for(ulong i=0;i<21;i++){
            queue.Advance(i);queue.Advance(i);
            Check(seen.Count==(int)i+1 && seen.Last()==(int)i,"duplicate warm frame");
        }
        Check(queue.Count==0,"warmup did not drain");
        queue.Add(()=>throw new IOException());queue.Add(()=>seen.Add(99));
        Fails<IOException>(()=>queue.Advance(30));queue.Advance(30);queue.Advance(31);
        Check(seen.Last()==99&&queue.Count==0,"warmup recovery");
        Check(Plugin.Icon("users")==null,"cold icon must not touch Godot");

        var store=new SettingsStore("lobby-tests.json");
        var settings=new LanSettings{RecentConnections=["example.invalid:1234"]};
        store.Save(settings);var id=settings.PlayerId;
        settings=store.Load();
        Check(settings.PlayerId==id && settings.RecentFriends.Count==0,"no fabricated friends from history");
        for(int i=1;i<=6;i++)settings.RememberSuccessfulConnection(new($"room{i}.invalid",1234),"房主"+i);
        var ep=new Endpoint("room5.invalid",1234);
        settings.RememberSuccessfulConnection(ep,"新昵称");store.Save(settings);settings=store.Load();
        Check(settings.RecentConnections.Count==5&&settings.RecentConnections[0]==ep.ToString()&&settings.RecentFriends.Count==5&&
              settings.RecentFriends[ep.ToString()].HostName=="新昵称"&&settings.RecentFriends.Keys.All(settings.RecentConnections.Contains),"friend MRU");
        foreach(var bad in new[]{"example.invalid","127.0.0.1","XX\nXX","\u202eX",new string('x',25)}){
            settings.RememberSuccessfulConnection(ep,bad);
            Check(!settings.RecentFriends.ContainsKey(ep.ToString()),"unsafe nickname");
        }
        settings.RecentFriends["orphan"]=new("Name",DateTimeOffset.UtcNow);settings.Validate();
        Check(settings.RecentFriends.Count==4 && settings.PlayerId==id,"stale metadata");
        Check(!System.Text.Encoding.UTF8.GetString(AdmissionWire.Encode(new())).Contains("room5.invalid"),"friend sent on wire");

        var singleLabel=new Endpoint("private-host",1234);
        settings.RememberSuccessfulConnection(singleLabel," Private-HOST ");
        store.Save(settings);
        Check(store.Load().RecentFriends[singleLabel.ToString()].HostName=="房主","nickname exposed LAN hostname");

        // Inspect the actual compiled click and async entry points without constructing a Godot window.
        static MethodBase[] Calls(Type type,string name,bool asyncMethod=false)
        {
            var entry=AccessTools.Method(type,name);
            return PatchProcessor.GetOriginalInstructions(asyncMethod?AccessTools.AsyncMoveNext(entry):entry)
                .Select(op=>op.operand).OfType<MethodBase>().ToArray();
        }
        static int At(MethodBase[] calls,Type owner,string name)
        {
            int found=Array.FindIndex(calls,m=>m.DeclaringType==owner&&m.Name==name);
            Check(found>=0,"missing gate: "+owner.Name+"."+name);return found;
        }
        var click=Calls(typeof(LanPanel),"UseRecent");
        Check(At(click,typeof(LanPanel),"ResetInspection")<At(click,typeof(LanPanel),"Join")&&
              !click.Any(m=>m.DeclaringType==typeof(LanSession)),"shortcut bypasses preflight");
        var join=Calls(typeof(LanPanel),"Join",true);
        // The explicit return shortcut has one additional read-only destination lookup. It cannot
        // use that response as admission instead of the required platform check and fresh room lookup.
        var lookups=join.Select((m,i)=>(m,i)).Where(p=>p.m.DeclaringType==typeof(AdmissionTransport)&&p.m.Name=="Request").Select(p=>p.i).ToArray();
        var target=At(join,typeof(ReturnAddress),"RequireTarget");var pcCheck=At(join,typeof(ModSyncWorkflow),"Check");
        var mobileCheck=At(join,typeof(MobileModSync),"Check");var choice=At(join,typeof(SavedRolePicker),"Choose");
        Check(lookups.Length==2 && lookups[0]<target && target<pcCheck && target<mobileCheck &&
            pcCheck<lookups[1] && mobileCheck<lookups[1] && lookups[1]<choice && choice<At(join,typeof(LanSession),"Join"),"join gate order");
        Check(!Calls(typeof(LanPanel),"Inspect",true).Any(m=>m.DeclaringType==typeof(LanPanel)&&m.Name=="ApplySettings")&&
              !Calls(typeof(LanPanel),"SyncMods",true).Any(m=>m.DeclaringType==typeof(LanPanel)&&m.Name=="ApplySettings"),"preview persists unrelated settings");
        var actionCalls=PatchProcessor.GetOriginalInstructions(typeof(UiAction).GetConstructors().Single())
            .Select(op=>op.operand).OfType<MethodBase>().ToArray();
        Check(actionCalls.Count(m=>m.DeclaringType==typeof(Plugin)&&m.Name=="Paint")==1,"action repainted");
        foreach(var owner in new[]{typeof(MultiplayerUi),typeof(Plugin)}){
            var entry=Calls(owner,owner==typeof(Plugin)?"Menu":"Attach");
            Check(!entry.Any(m=>m.DeclaringType==typeof(Plugin)&&m.Name=="Paint"),"lobby repainted action");
        }
        const BindingFlags declared=BindingFlags.Static|BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.DeclaredOnly;
        // Harmony's IL reader needs concrete generic context for QueueAsset<T>'s closure.
        var warmTypes=new[]{typeof(LobbyWarmup)}.Concat(typeof(LobbyWarmup).GetNestedTypes(declared)
            .Select(t=>t.IsGenericTypeDefinition?t.MakeGenericType(Enumerable.Repeat(typeof(Godot.PackedScene),t.GetGenericArguments().Length).ToArray()):t));
        var warmMethods=warmTypes.SelectMany(t=>t.GetMethods(declared))
            .Select(m=>m.IsGenericMethodDefinition?m.MakeGenericMethod(Enumerable.Repeat(typeof(Godot.PackedScene),m.GetGenericArguments().Length).ToArray()):m);
        var warmCalls=warmMethods.Where(m=>m.GetMethodBody()!=null).SelectMany(m=>PatchProcessor.GetOriginalInstructions(m))
            .Select(op=>op.operand).OfType<MethodBase>().ToArray();
        Check(!warmCalls.Any(m=>m.DeclaringType==typeof(Godot.GD)&&m.Name=="Load")&&
            warmCalls.Any(m=>m.DeclaringType==typeof(Godot.ResourceLoader)&&m.Name=="LoadThreadedRequest"),"synchronous role asset load");
        Console.WriteLine("PASS compiled menu IL: single action Paint, no lobby repaint, read-only inspect/sync, threaded role resource request");
        var transfer=Calls(typeof(LanSession),"Join",true);
        var remember=At(transfer,typeof(LanSettings),"RememberSuccessfulConnection");
        Check(remember>At(transfer,typeof(GameBuild),"BeginJoin")&&remember>At(transfer,typeof(LanSession),"ValidateGrant")&&
            remember>Array.FindLastIndex(transfer,m=>m.Name=="Push"),"friend captured before lobby transfer");
        var core=new SyncMod{Id="LanCrew",Version=Plugin.Version,Fingerprint="same",Loaded=true};
        var mod=new SyncMod{Id="Rules",Version="2",Loaded=true,Gameplay=true,Fingerprint="abcdef"};
        var host=new SyncProfile{Game="v0.115.0",Mods=[core,mod]};
        var diff=Plugin.Diff(host,[core,mod with{Version="1"},mod with{Id="QuickSlAndRerollStart"}],"v0.114.0");
        Check(diff.Contains("房主 2 / 本机 1")&&diff.Contains("v0.114.0")&&diff.Contains("v0.115.0")&&diff.Contains("网络冲突")&&diff.Contains("重启"),"preview direction");
        long now=0;var cache=new SaveEnvironmentCache(()=>now);cache.Publish(cache.Begin(),[core,mod]);
        var preview=cache.Preview(out var scan);preview.Clear();
        Check(cache.Preview(out _).Count==2 && scan.HasValue && scan==cache.PreviewScan,"menu cannot mutate save evidence");
        var next=cache.Begin();
        Check(cache.PreviewScan==null && cache.Preview(out _).Count==0,"stale menu during rescan");
        cache.Publish(next,[core,mod]);
        Check(cache.PreviewScan==next && scan!=next,"stale menu after same-digest rescan");
        now=SaveEnvironmentCache.Lifetime;
        Check(cache.PreviewScan==null,"expired menu evidence");
        var cosmetics=Enumerable.Range(1,20).Select(i=>mod with{Id="Style"+i,Gameplay=false});
        diff=Plugin.Diff(host,[core,mod,..cosmetics,mod with{Id="QuickSL",Gameplay=false}],host.Game);
        Check(diff.Contains("网络冲突清单 · QuickSL")&&diff.Contains("另有 6 项"),"actionable conflict truncated");
        var hostile=host with{Mods=[core,mod with{Version="2\n伪造行"}]};
        var reason=ModSyncRules.Compare(hostile,[core,mod],host.Game).Changes.Single().Reason;
        Check(!reason.Contains('\n'),"untrusted version injected line into sync reason");
        foreach(var invalidHost in new[]{false,true}){
            string[] valid=["A"],duplicate=["A","A"];
            try{
                _=new NativeMessageMap(invalidHost?valid:duplicate,invalidHost?duplicate:valid);
                throw new Exception("duplicate messages accepted");
            }catch(InvalidDataException ex){Check(ex.Message.StartsWith(invalidHost?"房主：":"加入方："),"invalid table wrong side");}
        }
        diff=Plugin.Diff(host,[core,mod with{Fingerprint="defabc"}],host.Game);
        Check(diff.Contains("指纹 房主 abcdef / 本机 defabc"),"fingerprint evidence");
        foreach(bool mobileGuest in new[]{false,true}){
            var profile=mobileGuest?host:host with{Platform=ModSyncRules.AndroidPlatform};
            diff=Plugin.Diff(profile,[core,mod with{Fingerprint="defabc"}],host.Game,mobileGuest);
            Check(!diff.Contains("指纹")&&diff.Contains("连接时复核"),"mobile preview inferred binary mismatch from manifest");
            diff=Plugin.Diff(profile,[core,mod with{Version="1"}],host.Game,mobileGuest);
            Check(diff.Contains("房主 2 / 本机 1"),"mobile preview lost version evidence");
        }
        var extra=mod with{Id="Extra"};
        foreach(var profile in new[]{host,host with{Mods=[core,mod,extra with{Gameplay=false}]}}){
            diff=Plugin.Diff(profile,[core,mod,extra],host.Game);
            Check(diff.Contains("额外玩法 · Extra")&&diff.Contains("本机停用")&&
                ModSyncRules.Compare(profile,[core,mod,extra],host.Game).Changes.Single().Action=="disable","preview contradicted preflight");
        }
        var verdict=ModSyncRules.Compare(host,[core with{Version="old"},mod],host.Game);
        Check(!verdict.Matches&&verdict.Errors.Single().Contains("本机 old"),"core mismatch gate");
        Check(new NativeMessageMap(["A","B"],["B","A"]).ChangedCount==2,"ID remap not conflict");
        try{
            _=new NativeMessageMap(["A","B","C","D","E","QuickSlAndRerollStart.Msg"],["Other.Msg"]);
            throw new Exception("message mismatch accepted");
        }catch(InvalidDataException ex){Check(ex.Message.Contains("仅加入方 6")&&ex.Message.Contains("仅房主 1")&&ex.Message.Contains("加入方存在 QuickSl"),"late known namespace");}
        try{
            AdmissionWire.Decode(AdmissionWire.Encode(new(){Protocol=5,CrewVersion="old\nversion"}));
            throw new Exception("protocol accepted");
        }catch(InvalidDataException ex){Check(ex.Message.Contains("本机 6")&&ex.Message.Contains("对端 5")&&!ex.Message.Contains('\n'),"protocol evidence");}
        Console.WriteLine("PASS lobby frame budget, local friend MRU, preview snapshot, bilateral conflict diagnostics and remap");
    }
}
