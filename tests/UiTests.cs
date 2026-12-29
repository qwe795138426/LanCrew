using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using LanCrew;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static int menuAttachments;
    static byte[]? sentChat;
    static bool CaptureChat(byte[] bytes,int length,MegaCrit.Sts2.Core.Multiplayer.Transport.NetTransferMode mode){
        Check(mode==MegaCrit.Sts2.Core.Multiplayer.Transport.NetTransferMode.Reliable&&length==bytes.Length,"chat transport");
        sentChat=bytes;return false;
    }
    static bool CountMenu(){menuAttachments++;return false;}
    static IEnumerable<CodeInstruction> NoScene(IEnumerable<CodeInstruction> original){yield return new CodeInstruction(OpCodes.Ret);}
    static T Blank<T>() where T:class
    {
        var obj=(T)RuntimeHelpers.GetUninitializedObject(typeof(T));GC.SuppressFinalize(obj);return obj;
    }
    static void UiTests(bool ritsu)
    {
        // Run the game's patched _Ready entry. Replace only the scene-dependent body and the node builder.
        var ready=AccessTools.Method(typeof(NMultiplayerSubmenu),"_Ready");
        Hooks.Patch(AccessTools.Method(typeof(MultiplayerUi),"Attach"),prefix:new HarmonyMethod(typeof(Tests),nameof(CountMenu)));
        Hooks.Patch(ready,transpiler:new HarmonyMethod(typeof(Tests),nameof(NoScene)));
        var menu=Blank<NMultiplayerSubmenu>();
        for(int i=0;i<20;i++)ready.Invoke(menu,null);
        Check(menuAttachments==20,"menu hook multiplicity");
        Check(Harmony.GetPatchInfo(AccessTools.PropertyGetter(typeof(NMultiplayerSubmenu),"InitialFocusedControl")).Owners.Contains(Plugin.Owner),"missing focus hook");
        Check(CrewLayout.Local(false,false)&&CrewLayout.Local(true,null)&&!CrewLayout.Local(true,false)&&
            CrewLayout.Initial(true,true)=="CreateLan"&&CrewLayout.Initial(true,false)=="JoinLan","mode/focus");
        int cases=0;
        foreach(var (w,h) in new[]{(800,600),(1280,720),(1366,768),(1920,1080),(2560,1080),(3840,2160)})
        foreach(float zoom in new[]{.75f,1f,1.25f,1.5f,2f}){
            float width=w/zoom,height=h/zoom,bar=Math.Min(1,Math.Min(width/780,height/800));
            foreach(var (x,y,top,bottom) in new[]{(1220,690,116*bar,110*bar),(1240,944,0f,0f),(1240,608,0f,0f)}){
                var (left,up,s)=CrewLayout.Fit(width,height,x,y,top,bottom);
                Check(s>0&&left>0&&up>top&&left+s*x<width&&up+s*y<height-bottom,"layout overlap");cases++;
            }
        }
        Check(CrewLayout.RoomStatus(new(){Running=true}).Contains("进行中")&&CrewLayout.RoomStatus(new()).Contains("新房间")&&CrewLayout.RoomStatus(new(){Resume=true}).Contains("30 秒"),"room status");
        var client=Blank<NetClientGameService>();
        var connection=Blank<MegaCrit.Sts2.Core.Multiplayer.Transport.ENet.ENetClient>();
        Hooks.Patch(AccessTools.Method(connection.GetType(),"SendMessageToHost"),prefix:new HarmonyMethod(typeof(Tests),nameof(CaptureChat)));
        AccessTools.PropertySetter(client.GetType(),"IsConnected").Invoke(client,[true]);
        AccessTools.PropertySetter(client.GetType(),"NetClient").Invoke(client,[connection]);
        AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[client]);
        var room=Guid.NewGuid().ToString("N");AdmissionTransport.AcceptHost(room);
        SetField("hud",Blank<Godot.CanvasLayer>());
        var traffic=Field<object>("traffic");var read=AccessTools.Method(traffic.GetType(),"Read").CreateDelegate<ReadLine>(traffic);
        var incoming=AccessTools.Method(typeof(NetClientGameService),"OnPacketReceived");
        void Deliver(byte[] bytes,ulong sender=1)=>incoming.Invoke(client,incoming.GetParameters().Select(p=>p.ParameterType==typeof(byte[])?(object)bytes:p.ParameterType==typeof(ulong)?sender:Activator.CreateInstance(p.ParameterType)).ToArray());
        foreach(var word in ChatWire.QuickWords.Append(new string('测',72)).Append("收到")){
            sentChat=null;
            Check(ChatWire.Send(word,false)&&sentChat!=null,"message not sent");
            var packet=sentChat!;
            Deliver(packet,2);Deliver(ChatWire.Encode(room,1,word));Deliver(packet);Deliver(packet);
            Check(read(out var line)&&line.Text==word&&!line.Relay&&!read(out _),"chat delivery or duplicate");
        }
        var shortcut=Harmony.GetAllPatchedMethods().Where(m=>Harmony.GetPatchInfo(m).Owners.Contains(Plugin.Owner+".ritsu-input")).ToArray();
        AccessTools.PropertySetter(client.GetType(),"IsConnected").Invoke(client,[false]);
        Check(!ChatWire.Send("离线",false),"offline send");
        Check(shortcut.Length==(ritsu?1:0),"hotkey hook count");
        var guard=AccessTools.Method(typeof(RitsuNetworkInterop),"AllowShortcut");
        Check(guard.Invoke(null,[true]) is true,"shortcut blocked outside chat");
        AccessTools.PropertySetter(PluginType,"ChatEditing").Invoke(null,[true]);
        Check(guard.Invoke(null,[true]) is false,"shortcut leaked into chat");
        if(ritsu)Check(shortcut.Single().Invoke(null,[null]) is false,"real Ritsu hotkey gate");
        AccessTools.PropertySetter(PluginType,"ChatEditing").Invoke(null,[false]);SetField("hud",null);
        var download=new ReloadDownload(ReloadWire.ChunkSize+1,new string('0',64));
        download.Add(1,[0]);download.Add(1,[0]);Check(download.Percent==50,"duplicate progress");
        download.Add(0,new byte[ReloadWire.ChunkSize]);Check(download.Percent==100,"missing progress");
        Console.WriteLine($"PASS UI menu hooks={menuAttachments}, layouts={cases}, chat + quick messages, dedup, input hooks={shortcut.Length}, SL %, ordinary saved/new lobby status");
    }
}
