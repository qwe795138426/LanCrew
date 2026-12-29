using Godot;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

static partial class SavesUiTests
{
    static Dictionary<string,byte[]> Snapshot(string root)=>Directory.GetFiles(root,"*",SearchOption.AllDirectories)
        .ToDictionary(p=>Path.GetRelativePath(root,p),File.ReadAllBytes);
    static void Unchanged(string root,Dictionary<string,byte[]> before){
        var after=Snapshot(root);Check(after.Count==before.Count&&before.All(p=>after.TryGetValue(p.Key,out var data)&&data.AsSpan().SequenceEqual(p.Value)),"browser modified files");
    }
    static RunEntry UiSave(RunCatalog c)=>c.Commit(new(){Name="fixture-review",Owner=42,PlayerCount=2,Act=1,SourceKey="review",
        Slots=[new(){NativeId=1,Character="IRONCLAD"},new(){NativeId=2,Character="SILENT"}]},
        JsonSerializer.SerializeToUtf8Bytes(new {players=new[]{new{net_id=1,character_id="CHARACTER.IRONCLAD"},new{net_id=2,character_id="CHARACTER.SILENT"}},run_time=3661}));
    static async Task ReviewCases(){
        var menu=new NMultiplayerSubmenu();World.Tree.Root.AddChild(menu);
        foreach(var fault in new[]{"broken-retirement","mismatched-retirement-ID","reappeared-ID","missing-players","missing-character","mismatched-slots"}){
            var c=SaveLibrary.Catalog=new RunCatalog(Directory.CreateDirectory("review-"+fault).FullName);var e=UiSave(c);
            var run=Path.Combine(c.RootPath,e.Id);var payload=Path.Combine(run,"revisions",e.Revision,"native-run.save");
            if(fault=="broken-retirement"){
                Directory.CreateDirectory(Path.Combine(c.RootPath,"retired"));File.WriteAllText(Path.Combine(c.RootPath,"retired",e.Id+".json"),"{");
            }else if(fault=="mismatched-retirement-ID"){
                Directory.CreateDirectory(Path.Combine(c.RootPath,"retired"));
                File.WriteAllBytes(Path.Combine(c.RootPath,"retired",e.Id+".json"),JsonSerializer.SerializeToUtf8Bytes(
                    new RetiredRun(Guid.NewGuid().ToString("N"),e.SourceKey,"deleted",[e.PayloadHash])));
            }else if(fault=="reappeared-ID"){
                var saved=Snapshot(run);c.Retire(e.Id,e.Revision,"deleted");
                foreach(var file in saved){var path=Path.Combine(run,file.Key);Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllBytes(path,file.Value);}
                File.WriteAllText(payload,"different recovered material");File.WriteAllText(Path.Combine(run,"recovered-notes.txt"),"preserve this unrelated later material");
            }else{
                var json=JsonNode.Parse(c.ReadPayload(e))!.AsObject();
                if(fault=="missing-players")json.Remove("players");
                else if(fault=="missing-character")json["players"]![0]!.AsObject().Remove("character_id");
                else json["players"]![1]!["net_id"]=99;
                e=c.Commit(e,JsonSerializer.SerializeToUtf8Bytes(json));
            }
            // Sentinel working/config files are fixture material, never real user paths.
            File.WriteAllText(Path.Combine(c.RootPath,"current_run.save"),"untouched-main");
            File.WriteAllText(Path.Combine(c.RootPath,"current_run.save.backup"),"untouched-backup");
            var original=Snapshot(c.RootPath);
            SaveBrowser.Open(menu,false);var page=menu.GetNode<NativePage>("RunSaveBrowser");
            await Wait(()=>NativeUi.Walk(page).OfType<Label>().Any(l=>l.Text.StartsWith("读取异常：")||l.Text.StartsWith("存档读取失败：")));
            Check(NativeUi.Walk(page).OfType<Button>().Any(b=>b.Text=="安全修复引导")&&
                !NativeUi.Walk(page).OfType<Button>().Any(b=>b.Text=="删除存档"),"damaged material has delete/no repair");
            Find(page,"继续此对局").Click();Check(LanSession.Hosts==0,"damaged material hosted");
            NativeUi.Walk(page).OfType<Button>().First(b=>b.Text=="安全修复引导").Click();
            Check(NativeUi.Top!=page&&NativeUi.Walk(NativeUi.Top!).OfType<Label>().Any(l=>l.Text.Contains("原件未改动")&&l.Text.Contains("云端")),"repair guidance missing");
            NativeUi.Top!.CloseRequested!();Node.Flush();Find(page,"返回").Click();Node.Flush();Unchanged(c.RootPath,original);
            Console.WriteLine($"READONLY case={fault} production_Recover=true production_BrowserScan=true files={original.Count} byte_equal=true repair=true delete=false host=0");
            Pass("production browser/recovery preserves "+fault+" byte-for-byte with repair only");
        }
        foreach(var evidence in new[]{"history","marker"}){
            var c=SaveLibrary.Catalog=new RunCatalog(Directory.CreateDirectory("review-late-"+evidence).FullName);
            long start=evidence=="history"?9010:9011;
            var point=new{map_point_type="boss",rooms=new[]{new{model_id="ENCOUNTER.BOSS",room_type="boss"}}};
            var map=new[]{new[]{point},new[]{point},new[]{point}};string[] acts=["ACT.A","ACT.B","ACT.C"];
            var data=JsonSerializer.SerializeToUtf8Bytes(new{start_time=start,win_time=3661,run_time=3661,ascension=0,game_mode="standard",platform_type="none",is_custom_game=false,
                current_act_index=2,pre_finished_room=new{room_type="boss",is_pre_finished=true,encounter_id="ENCOUNTER.BOSS"},rng=new{seed="LATE"},
                players=new[]{new{net_id=1,character_id="CHARACTER.IRONCLAD"},new{net_id=2,character_id="CHARACTER.SILENT"}},acts=acts.Select(id=>new{id}),map_point_history=map});
            var source=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{start}|LATE|Standard|None|1:CHARACTER.IRONCLAD;2:CHARACTER.SILENT")));
            var e=c.Commit(new(){Name="fixture-late",Owner=42,PlayerCount=2,Act=3,GameVersion="v0.115.0",SourceKey=source,
                Slots=[new(){NativeId=1,Character="IRONCLAD"},new(){NativeId=2,Character="SILENT"}]},data);
            SaveBrowser.Open(menu,false);var page=menu.GetNode<NativePage>("RunSaveBrowser");await Wait(()=>PreviewReady(page));
            if(evidence=="history"){
                var history=new{start_time=start,win=true,was_abandoned=false,run_time=3661,ascension=0,build_id="v0.115.0",game_mode="standard",platform_type="none",is_custom_game=false,
                    seed="LATE",players=new[]{new{id=1,character="CHARACTER.IRONCLAD"},new{id=2,character="CHARACTER.SILENT"}},acts,map_point_history=map};
                File.WriteAllBytes(Path.Combine("history",start+".run"),JsonSerializer.SerializeToUtf8Bytes(history));
            }else File.WriteAllBytes(Path.Combine(c.RootPath,e.Id,"crew-ending.json"),JsonSerializer.SerializeToUtf8Bytes(new{e.Id,e.Revision,e.Owner,Source=e.SourceKey,Hash=e.PayloadHash,State=1}));
            var original=Snapshot(c.RootPath);var histories=Snapshot("history");Find(page,"继续此对局").Click();
            await Wait(()=>page.Status.Text.Contains("结束记录"));Check(LanSession.Hosts==0,"late victory reached Host");
            Unchanged(c.RootPath,original);Unchanged("history",histories);Find(page,"返回").Click();Node.Flush();
            Pass("cached browser Continue rechecks late Victory "+evidence+"; Host=0, files byte-equal");
        }
        menu.Free();
    }
}
