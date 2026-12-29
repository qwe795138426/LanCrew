using Godot;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using LanCrew;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using System.Text.Json;

static partial class SavesUiTests
{
    static int count;
    static void Check(bool yes,string message){if(!yes)throw new Exception(message);}
    static void Pass(string message){count++;Console.WriteLine("PASS "+message);}
    static Button Find(Node n,string text)=>NativeUi.Walk(n).OfType<Button>().Single(b=>b.Text==text);
    static LineEdit Input(Node n,string hint)=>NativeUi.Walk(n).OfType<LineEdit>().Single(e=>e.PlaceholderText==hint);
    static async Task Wait(Func<bool> ready){for(int i=0;i<1000;i++){if(ready())return;await Task.Delay(5);}throw new Exception("UI wait timed out");}
    static int SaveButtons(NativePage page)=>NativeUi.Walk(page).OfType<Button>().Count(b=>b.Text.StartsWith("fixture-"));
    static bool PreviewReady(NativePage p)=>NativeUi.Walk(p).OfType<Label>().Any(l=>l.Text.Contains("时长：01:01:01"));
    static async Task Main(){
        GD.WarningSink=message=>Console.WriteLine("UI WARNING "+message);
        Console.WriteLine("BOUNDARY production SaveBrowser/SaveBrowseUi/NativeUi/RunCatalog/RunStorage.Recover/BrowserScan/StatusOf/FinalHistory; profile context bound to temporary history; managed Godot scene model, inert sessions and game. Real temporary files, not engine frame times.");
        Directory.CreateDirectory("history");
        var root=Directory.CreateDirectory("catalog");SaveLibrary.Catalog=new(root.FullName);
        var legacy=new RunCatalog(Path.GetFullPath("solo"),RunKind.Solo);
        for(int i=0;i<1207;i++){
            var e=SaveLibrary.Catalog.Commit(new(){Name=$"fixture-{i:D4}",Owner=42,PlayerCount=2,Act=1,Floor=i,SourceKey="fixture",
                Slots=[new(){NativeId=1,Character="IRONCLAD",CharacterTitle="铁甲战士"},new(){NativeId=2,Character="SILENT"}]},
                JsonSerializer.SerializeToUtf8Bytes(new {players=new[]{new{net_id=1,character_id="CHARACTER.IRONCLAD"},new{net_id=2,character_id="CHARACTER.SILENT"}},rng=new {seed="UISEED"},ascension=8,run_time=3661}));
        }
        var old=legacy.Commit(new(){Kind=RunKind.Solo,Name="fixture-solo",Owner=42,PlayerCount=1,Slots=[new(){NativeId=1,Character="IRONCLAD"}]},"{\"players\":[{\"net_id\":1,\"character_id\":\"CHARACTER.IRONCLAD\"}],\"rng\":{\"seed\":\"SOLO\"},\"run_time\":3661}"u8.ToArray());
        var original=legacy.ReadPayload(old);
        var menu=new NMultiplayerSubmenu();World.Tree.Root.AddChild(menu);
        SaveBrowser.Open(menu,false);var page=menu.GetNode<NativePage>("RunSaveBrowser");await Wait(()=>PreviewReady(page));
        Check(SaveButtons(page)==12&&Find(page,"上一页").Disabled&&!Find(page,"下一页").Disabled,"initial bound");
        var row=Find(page,"筛选").GetParent<HBoxContainer>();
        var fields=row.GetChildren().OfType<LineEdit>().ToArray();
        int gap=(int)row.Overrides["separation"];
        Check(fields.Length==5 && fields.All(f=>f.Theme==fields[0].Theme) && gap>=8 &&
            fields.Sum(f=>f.CustomMinimumSize.X)+6*gap+2*100<=page.Scroll.Size.X-24,"filter row cannot fit with scrollbar");
        Check(((StyleBoxFlat)Find(page,"删除存档").Theme!.Values["Buttonnormal"]).BgColor.Value=="552d36","delete lost danger tone");
        Pass("save filter width budget, shared input theme and destructive button style");
        int firstNodes=NativeUi.Walk(page).Count();int reads=Plugin.MetadataReads;Find(page,"下一页").Click();await Wait(()=>PreviewReady(page));
        Check(SaveButtons(page)==12&&NativeUi.Walk(page).Count()==firstNodes&&Plugin.MetadataReads-reads==2,"page rescanned/rebuilt unbounded rows");
        Node.Flush();Console.WriteLine($"MEASURE entries=1207 first_page_controls={firstNodes} second_page_controls={NativeUi.Walk(page).Count()} rendered_save_buttons=12 page_change_manifest_reads={Plugin.MetadataReads-reads}");
        Pass("1207 entries: real browser creates 12 save buttons; page change reuses metadata, bounded nodes");
        Input(page,"最低层").Text="1200";Input(page,"最高层").Text="1206";Input(page,"角色").Text="铁甲";Find(page,"筛选").Click();await Wait(()=>PreviewReady(page));
        Check(SaveButtons(page)==7&&Find(page,"下一页").Disabled&&Find(page,"上一页").Disabled,"filter page not reset");
        Input(page,"起始 yyyy-MM-dd").Text="bad";Find(page,"筛选").Click();Check(page.Status.Text.Contains("日期")&&SaveButtons(page)==7,"invalid date changed visible selection");
        Find(page,"重置").Click();await Wait(()=>PreviewReady(page));Check(SaveButtons(page)==12,"reset");
        Pass("production filter buttons combine character/floor, reset to page one, invalid date leaves list intact");
        var buttons=NativeUi.Walk(page).OfType<Button>().ToArray();Find(page,"返回").Click();Node.Flush();Check(buttons.All(b=>b.PressedHandlers==0),"signals retained");
        using(var gate=new ManualResetEventSlim()){
            Plugin.ScanGate=gate;SaveBrowser.Open(menu,false);page=menu.GetNode<NativePage>("RunSaveBrowser");
            Find(page,"返回").Click();Node.Flush();gate.Set();await Task.Delay(40);
            Check(!menu.HasNode("RunSaveBrowser")&&LanSession.Hosts==0,"late scan resurrected page/hosted");Plugin.ScanGate=null;
        }
        Pass("close during blocked catalog scan cancels result; no resurrection, host or signal leak");
        using(var gate=new ManualResetEventSlim()){
            Plugin.ScanGate=gate;SaveBrowser.Open(menu,false);page=menu.GetNode<NativePage>("RunSaveBrowser");LanSession.Settings.PlayerId=99;
            gate.Set();await Task.Delay(50);Check(SaveButtons(page)==0&&LanSession.Hosts==0,"changed owner accepted late scan");
            Find(page,"返回").Click();Node.Flush();LanSession.Settings.PlayerId=42;Plugin.ScanGate=null;
        }
        Pass("changed identity rejects late scan and never enables continuation");
        var latest=SaveLibrary.Catalog.List()[0];File.WriteAllText(Path.Combine(root.FullName,latest.Id,"manifest.json"),"{");
        // Filter out healthy entries: damaged records intentionally stay visible.
        SaveBrowser.Open(menu,false);page=menu.GetNode<NativePage>("RunSaveBrowser");await Wait(()=>PreviewReady(page));
        Input(page,"角色").Text="not-a-role";Find(page,"筛选").Click();await Wait(()=>NativeUi.Walk(page).OfType<Button>().Any(b=>b.Text=="安全修复引导"));
        Check(SaveButtons(page)==0&&!NativeUi.Walk(page).OfType<Button>().Any(b=>b.Text=="删除存档"),"corrupt entry hidden/deletable");
        Find(page,"继续此对局").Click();Check(LanSession.Hosts==0,"corrupt item continued");Find(page,"安全修复引导").Click();
        Check(NativeUi.Top!=page&&NativeUi.Walk(NativeUi.Top!).OfType<Label>().Any(l=>l.Text.Contains("云端版本冲突")),"repair/cloud guidance unavailable");
        NativeUi.Top!.CloseRequested!();Node.Flush();Find(page,"返回").Click();Node.Flush();
        Pass("damaged entry survives filters; continuation/delete unavailable; safety/cloud repair guide opens");
        SaveBrowser.Open(menu,true);
        Check(!menu.HasNode("RunSaveBrowser")&&legacy.ReadPayload(legacy.Read(old.Id)).SequenceEqual(original)&&LanSession.Hosts==0,"solo browser still active");
        menu.Free();Pass("retired solo entry cannot import, open UI, load or host");
        await ReviewCases();
        Console.WriteLine($"PASS saves UI total {count}");
    }
}
