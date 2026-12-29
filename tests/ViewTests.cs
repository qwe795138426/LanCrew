using LanCrew;
using Key=Godot.Key;
using Sts2LanCoop.Core;
using System.Text.Json;

static partial class Tests
{
    static void ViewTests()
    {
        Test("view compact chat phrases defaults, separators, limits, controls and fallback",c=>{
            Check(Plugin.QuickColumns(["好"])==1 && Plugin.QuickColumns(sixWords(2))==6 &&
                Plugin.QuickColumns(sixWords(6))==3 && Plugin.QuickColumns(sixWords(12))==2,"quick grid widens the HUD");
            static string[] sixWords(int length)=>Enumerable.Repeat(new string('测',length),6).ToArray();
            Check(ChatPhrases.Defaults.Length==6 && ChatWire.QuickWords.SequenceEqual(ChatPhrases.Defaults),"quick word defaults diverged");
            Check(ChatPhrases.Resolve(null).SequenceEqual(ChatPhrases.Defaults) && ChatPhrases.Resolve("").SequenceEqual(ChatPhrases.Defaults) &&
                ChatPhrases.Resolve("收到|收到").SequenceEqual(ChatPhrases.Defaults),"malformed stored phrases did not fall back");
            Check(ChatPhrases.TryParse("收到| 加油 ｜ 等我",out var phrases,out _) && phrases.SequenceEqual(new[]{"收到","加油","等我"}),"separator trim");
            foreach(var bad in new[]{new string('|',7),"收到||加油","收到|收到","这条快捷语实在是太长超过十二个字了","a\u0001b","a\u202eb"}){
                Check(!ChatPhrases.TryParse(bad,out _,out var error) && error.Length>0 && error.Any(c=>c>=0x4E00&&c<=0x9FFF),"bad phrases accepted: "+bad);
            }
            Check(ChatPhrases.TryParse("一|二|三|四|五|六",out var six,out _) && six.Length==6,"six quick phrases rejected");
            Check(ChatPhrases.Serialize(new[]{"收到","等我"})=="收到|等我" && ChatPhrases.TryParse("收到|等我",out var restored,out _) && restored.Length==2,"serialize round trip");
        });
        Test("view HUD auto-collapse, unread feedback and hotkey focus policy",c=>{
            Check(HudFeedback.ShouldAutoCollapse(true,true,false,true,20_000,0) && !HudFeedback.ShouldAutoCollapse(true,true,false,true,19_999,0),"collapsed timing boundary");
            Check(!HudFeedback.ShouldAutoCollapse(false,true,false,true,99_999,0) && !HudFeedback.ShouldAutoCollapse(true,false,false,true,99_999,0) &&
                !HudFeedback.ShouldAutoCollapse(true,true,true,true,99_999,0) && !HudFeedback.ShouldAutoCollapse(true,true,false,false,99_999,0),"auto collapse conditions");
            Check(HudFeedback.AfterMessage(0,false)==1 && HudFeedback.AfterMessage(99,false)==100 && HudFeedback.AfterMessage(100,false)==100 && HudFeedback.AfterMessage(5,true)==0,"unread cap/clear");
            Check(HudFeedback.ChatTitle("同行 · 流畅",0)=="同行 · 流畅" && HudFeedback.ChatTitle("同行 · 流畅",3)=="同行 · 流畅 (3)" &&
                HudFeedback.ChatTitle("同行 · 流畅",100)=="同行 · 流畅 (99+)","unread title");
            Check(HudFeedback.ShouldFocusHotkey(true,true,false,false,false) &&
                !HudFeedback.ShouldFocusHotkey(false,true,false,false,false) && !HudFeedback.ShouldFocusHotkey(true,false,false,false,false) &&
                !HudFeedback.ShouldFocusHotkey(true,true,true,false,false) && !HudFeedback.ShouldFocusHotkey(true,true,false,true,false) &&
                !HudFeedback.ShouldFocusHotkey(true,true,false,false,true),"hotkey focus guards");
        });
        Test("view event tap without tick, held echoes, editor/modal guards, single-click toggle after hotkey/collapse, room cleanup",c=>{
            bool pressed=false,visible=false,allowed=true;int focused=0;string key="F6";
            var controls=new Plugin.ChatControls(()=>key,()=>allowed,v=>pressed=v,v=>visible=v,()=>focused++);
            SetField("chatControls",controls);
            bool Send(bool down=true,bool echo=false,bool ctrl=false)=>Field<Plugin.ChatControls?>("chatControls")?.OnKey(
                Key.F6,Key.F6,down,echo,ctrl,false,false)==true;
            void Click()=>controls.Toggle(!pressed);
            Check(Send() && !Send(false) && focused==1 && visible && pressed,"tap lost between ticks");
            Click();Check(!visible && !pressed,"one click did not close");
            Check(Send(),"second press lost");
            for(int i=0;i<100;i++)Check(!Send(echo:true),"repeat triggered");
            Check(!Send(false) && focused==2,"hold duplicated focus");
            if(HudFeedback.ShouldAutoCollapse(true,visible,false,true,20000,0))controls.Toggle(false);
            Check(!pressed && !visible,"auto collapse left toggle pressed");
            Click();Check(pressed && visible,"one click did not reopen");Click();
            foreach(var (modal,editor) in new[]{(true,false),(false,true)}){
                allowed=HudFeedback.ShouldFocusHotkey(true,true,modal,editor,false);
                Check(!Send() && !visible,"modal/editor stole focus");
            }
            allowed=true;key="off";Check(!Send(),"off triggered");key="Ctrl+F6";
            Check(!Send() && controls.OnKey(Key.None,Key.F6,true,false,true,false,false),"modifier or logical fallback");
            Plugin.End();Check(Field<Plugin.ChatControls?>("chatControls")==null && !Send(ctrl:true) && focused==3,"room retained callback");
        });
        Test("view Chinese errors concise and actionable; technical details only in log",c=>{
            Check(UiError.LooksUserFacing("昵称应为 1–24 个字符，不能包含控制字符。") && UiError.LooksUserFacing("模组检查未完成：请稍后重试。") &&
                UiError.LooksUserFacing("手机模组文件无法核验，请核对启动器目录与权限：\n网络夹具：本机夹具权限不足。"),"safe Chinese rejected");
            Check(!UiError.LooksUserFacing("手机模组文件无法核验：\nSECRET_TECHNICAL_MARKER stackframe=42"),"technical multi-line accepted");
            foreach(var bad in new[]{"","System.Exception: x","SECRET_TECHNICAL_MARKER","bad /private stack","too long "+new string('字',200),"line1\nline2"})
                Check(!UiError.LooksUserFacing(bad),"technical text accepted: "+bad);
            var logs=new List<string>();
            const string marker="SECRET_TECHNICAL_MARKER stackframe=42";
            var shown=UiError.ForUser(new InvalidOperationException(marker),"建房未完成：请检查端口后重试；详情已写入日志。",logs.Add);
            Check(shown=="建房未完成：请检查端口后重试；详情已写入日志。" && !shown.Contains("SECRET"),"technical error leaked into UI");
            Check(logs.Count==1 && logs[0].Contains(marker) && logs[0].Contains("InvalidOperationException"),"technical details not logged");
            logs.Clear();
            var safe=UiError.ForUser(new InvalidDataException("昵称应为 1–24 个字符，不能包含控制字符。"),"fallback",logs.Add);
            Check(safe=="昵称应为 1–24 个字符，不能包含控制字符。" && logs.Count==1,"safe validation message lost or not logged");
        });
        Test("view chat hotkey settings default, conflict, normalization and legacy JSON",c=>{
            var settings=new LanSettings();
            Check(settings.ChatHotkey=="F6" && settings.QuickReloadHotkey=="Ctrl+F8","chat default");
            foreach(var values in new[]{new[]{"Ctrl+F8","off","off","ctrl+f8"},new[]{"Ctrl+F8","off","off","Alt+F4"},new[]{"Ctrl+F8","off","off","bad"},new[]{"Ctrl+F8","off","off",""}})
                Fails<InvalidDataException>(()=>ReloadShortcut.ValidateSet(values));
            settings.ChatHotkey="Ctrl+F6";
            var store=new SettingsStore(Path.Combine(Path.GetTempPath(),"crew-view-"+Guid.NewGuid().ToString("N"),"settings.json"));
            store.Save(settings);var copy=store.Load();
            Check(copy.ChatHotkey=="Ctrl+F6" && copy.QuickReloadHotkey=="Ctrl+F8","chat hotkey round trip");
            var legacy=JsonSerializer.Deserialize<LanSettings>("{\"SchemaVersion\":1,\"PlayerId\":\"8001\",\"PlayerName\":\"玩家\",\"HostPort\":41234}")!;
            legacy.Validate();Check(legacy.ChatHotkey=="F6","legacy settings did not default chat hotkey");
            var conflict=JsonSerializer.Deserialize<LanSettings>("{\"SchemaVersion\":1,\"PlayerId\":\"8001\",\"PlayerName\":\"玩家\",\"HostPort\":41234,\"QuickReloadHotkey\":\"Ctrl+F8\",\"ChatHotkey\":\"Ctrl+F8\"}")!;
            Fails<InvalidDataException>(()=>conflict.Validate());
        });
        Test("view SettingsStore.Load preserves all three legacy F6 bindings, rejects explicit conflict, no writes",c=>{
            var path=Path.Combine(Path.GetTempPath(),Guid.NewGuid()+".json");
            var store=new SettingsStore(path);
            foreach(var name in new[]{"QuickReloadHotkey","SameRestartHotkey","RandomRestartHotkey"}){
                var raw=new Dictionary<string,object>{{"SchemaVersion",1},{"PlayerId","8001"},{name," f6 "}};
                var json=JsonSerializer.Serialize(raw);File.WriteAllText(path,json);
                var migrated=store.Load();
                Check(migrated.ChatHotkey=="off" && migrated.PlayerId==8001 &&
                    (string?)typeof(LanSettings).GetProperty(name)!.GetValue(migrated)==" f6 " && File.ReadAllText(path)==json,"lost old binding: "+name);
                store.Save(migrated);Check(store.Load().ChatHotkey=="off","migration round trip");
                raw["ChatHotkey"]="F6";json=JsonSerializer.Serialize(raw);File.WriteAllText(path,json);
                Fails<InvalidDataException>(()=>store.Load());Check(File.ReadAllText(path)==json,"conflict rewritten");
                raw.Remove("ChatHotkey");raw[name]="Ctrl+F6";File.WriteAllText(path,JsonSerializer.Serialize(raw));
                Check(store.Load().ChatHotkey=="F6","non-conflicting default disabled");
            }
        });
        Test("view options parse scales/quick chat/auto-collapse without resetting safety fields",c=>{
            object Parse(string json)=>Invoke<object>("ParseOptions",json);
            var defaults=Parse("{}");
            var valid=Parse("{\"HudScale\":120,\"PanelScale\":90,\"AutoCollapse\":true,\"QuickChat\":\"收到|加油\"}");
            var path=Path.Combine(Path.GetTempPath(),"crew-view-"+Guid.NewGuid().ToString("N")+".json");
            Invoke("WriteOptions",path,valid);
            Check(Parse(File.ReadAllText(path)).Equals(valid) && !File.Exists(path+".tmp"),"valid options round trip");
            var badScale=Parse("{\"HudScale\":999,\"PanelScale\":10,\"ConfirmEvery\":true}");
            Check(badScale.Equals(Parse("{\"ConfirmEvery\":true}")),"invalid scales reset safety fields");
            var badChat=Parse("{\"QuickChat\":\"收到|收到\",\"ConfirmEvery\":true}");
            Check(badChat.Equals(Parse("{\"ConfirmEvery\":true}")),"invalid quick chat not dropped or reset safety");
            Check(Parse("{\"QuickChat\":\"收到 ｜ 加油\",\"ConfirmEvery\":true}").Equals(Parse("{\"QuickChat\":\"收到|加油\",\"ConfirmEvery\":true}")),"fullwidth quick chat not canonical");
            try{
                Invoke("ApplyOptions",valid);
                Check(Plugin.HudScalePercent==120 && Plugin.PanelScalePercent==90 && Plugin.AutoCollapseEnabled &&
                    Plugin.QuickChatWords().SequenceEqual(new[]{"收到","加油"}),"runtime options values");
                Invoke("ApplyOptions",defaults);
                Check(Plugin.HudScalePercent==100 && Plugin.PanelScalePercent==100 && !Plugin.AutoCollapseEnabled &&
                    Plugin.QuickChatWords().SequenceEqual(ChatPhrases.Defaults),"default options restore");
            }finally{Invoke("ApplyOptions",defaults);}
        });
        Test("view RFC1918 boundaries, public-only/first incl VPN, missing LAN and configured public endpoint",c=>{
            var lan=new LocalAddress("eth0",FixtureIp.Lan,false);
            var draft=InviteDraftBuilder.Build([lan],41234,"public.invalid:55555","v0.115.0");
            Check(draft.HasLAN && draft.PublicHidden && draft.DefaultInvite.Contains(FixtureIp.Lan+":41234") &&
                !draft.DefaultInvite.Contains("public.invalid") && RoomInvite.Parse(draft.DefaultInvite)==new Endpoint(FixtureIp.Lan,41234),"LAN draft");
            foreach(var ip in new[]{FixtureIp.V4(10,0,0,1),FixtureIp.V4(172,16,0,1),FixtureIp.V4(172,31,255,254),FixtureIp.V4(192,168,0,1)})
                Check(LocalAddresses.IsPrivateLan(new("test",ip,false)),"private range rejected");
            foreach(var ip in new[]{FixtureIp.V4(203,0,113,1),FixtureIp.V4(8,8,8,8),FixtureIp.V4(26,0,0,1),FixtureIp.V4(172,15,255,255),FixtureIp.V4(172,32,0,1),FixtureIp.V4(192,169,1,1),FixtureIp.V4(100,64,0,1),FixtureIp.V4(169,254,2,1),FixtureIp.V4(127,0,0,1),"::1","10.1","0"+FixtureIp.V4(10,0,0,1),"invalid"}){
                var other=new LocalAddress("Radmin",ip,true);
                var only=InviteDraftBuilder.Build([other],41234,"public.invalid:55555","v0.115.0");
                Check(!only.HasLAN && only.DefaultInvite=="" && InviteDraftBuilder.Build([other,lan],41234,"public.invalid:55555","v0.115.0")==draft,"unsafe adapter selection");
            }
            var none=InviteDraftBuilder.Build([],41234,"public.invalid:55555","v0.115.0");
            Check(!none.HasLAN && none.DefaultInvite.Length==0 && none.PublicHidden && !none.DefaultInvite.Contains("public.invalid"),"public fallback leaked");
        });
        Test("view HUD and panel independent scaling across resolutions and drag ratios",c=>{
            foreach(var (w,h) in new[]{(320,180),(480,320),(800,600),(1280,720),(1920,1080),(3840,2160)})
            foreach(var scale in new[]{.7f,1f,1.3f}){
                var (x,y,s)=Plugin.PlaceHud(w,h,174,40,1,.4f,.4f,scale);
                Check(s>0 && s<=scale+.001f && x>=0 && y>=0 && x+174*s<=w+.01f && y+40*s<=h-Math.Min(110,h*.35f)+.01f,"HUD scale overflow");
                if(w==1920&&scale>1)Check(s>1f,"HUD scale >100% not applied");
                var old=Plugin.PlaceHud(w,h,174,40,1,.4f,.4f);
                if(scale==1f)Check(old==(x,y,s),"default HUD scaling changed");
            }
            foreach(var (w,h) in new[]{(800,600),(1280,720),(1366,768),(1920,1080),(2560,1080),(3840,2160)})
            foreach(int percent in new[]{80,100,120}){
                var (x,y,s)=Sts2LanCoop.Mod.CrewLayout.Fit(w,h,1220,690,116,110,percent);
                Check(s>0 && x>=0 && y>=0 && x+1220*s<=w+.01f && y+690*s<=h-110+.01f,"panel scale overflow");
            }
            var fit100=Sts2LanCoop.Mod.CrewLayout.Fit(3840,2160,1220,690,116,110,100).Scale;
            var fit120=Sts2LanCoop.Mod.CrewLayout.Fit(3840,2160,1220,690,116,110,120).Scale;
            Check(fit120>fit100,"panel scale had no effect on 4K");
            Check(Sts2LanCoop.Mod.CrewLayout.Fit(1920,1080,1220,690,116,110)==Sts2LanCoop.Mod.CrewLayout.Fit(1920,1080,1220,690,116,110,100),"default panel fit changed");
        });
    }
}
