using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// One explicit handoff, not a global which another concurrent/new lobby could consume.
internal sealed record RestartPreferences(string Name,ulong Owner,ushort Port,string Invite,bool ShareMods,
    string? Seed,int Ascension,string? Character,bool Custom)
{
    internal static RestartPreferences Capture(RunEntry entry,SerializableRun run,LanSettings settings,string? seed){
        if(entry.Owner!=settings.PlayerId || run.GameMode!=GameMode.Standard)throw new IOException("房主身份或模式已变化。");
        if(seed!=null && (seed!=run.SerializableRng.Seed || SeedHelper.CanonicalizeSeed(seed)!=seed))
            throw new IOException("种子不兼容，未离开本局。请改用随机重开。");
        var local=run.Players.Single(p=>p.NetId==1);
        return new(RunCatalog.ValidateName(entry.Name),entry.Owner,settings.HostPort,settings.ExternalEndpoint,settings.ShareMods,
            seed,run.Ascension,local.CharacterId?.ToString(),run.IsCustomGame || run.Modifiers is {Count:>0} || run.DailyTime!=null);
    }
    internal void RequireSettings(LanSettings settings){
        if(settings.PlayerId!=Owner || settings.HostPort!=Port || settings.ExternalEndpoint!=Invite || settings.ShareMods!=ShareMods)
            throw new IOException("房主或房间设置已变化，请重新确认。不会覆盖当前设置。");
    }
    internal string Preview=>$"沿用房名「{Name}」、UDP {Port}、邀请与共享设置。尝试恢复进阶 {Ascension} 和房主角色。"+
        (Custom?"\n特殊规则不兼容，将回退普通大厅。":"");

    internal string Apply(bool standard,Func<bool> select,Func<int> maximum,Func<int,bool> sync){
        if(!standard)return "大厅不兼容，已保留原生设置。请手动选角并确认难度。";
        var notes=new List<string>();
        if(Custom)notes.Add("特殊规则未继承，已回退普通模式");
        if(string.IsNullOrEmpty(Character)||!select())notes.Add("房主角色不可用或未解锁，请手动选角");
        if(Ascension<0||Ascension>maximum()||!sync(Ascension))notes.Add("原进阶不可用，请手动确认难度");
        return string.Join("；",notes);
    }
    internal bool Eligible(string? id,bool visible,bool enabled,bool random,bool locked,bool unlocked)=>
        !string.IsNullOrEmpty(Character) && Character==id && visible && enabled && !random && !locked && unlocked;

    internal static void InitializeSeed(StartRunLobby lobby,string seed){
        if(lobby.GameMode!=GameMode.Standard || lobby.NetService.Type!=NetGameType.Host ||
            lobby.Players.Count!=1 || lobby.Players[0].id!=1 || lobby.Players[0].isReady ||
            SeedHelper.CanonicalizeSeed(seed)!=seed)throw new IOException("大厅或种子不兼容，已取消同种重开。");
        try{lobby.SetSeed(seed);}
        // v0.115.0 stores the seed and then notifies the screen. The standard screen has
        // no seed editor; only this final UI callback is unimplemented. No peers yet.
        catch(NotImplementedException ex) when(lobby.LobbyListener is NCharacterSelectScreen &&
            ex.TargetSite?.DeclaringType==typeof(NCharacterSelectScreen) && ex.Message=="Seed should not be changed in standard mode!" && lobby.Seed==seed){ }
        LanCrew.Plugin.CheckSeed(seed,lobby.Seed);
    }
    internal string Restore(NCharacterSelectScreen screen,INetGameService host){
        var lobby=screen.Lobby;
        if(!ReferenceEquals(host,lobby.NetService)||lobby.LocalPlayer.id!=1)throw new IOException("选角大厅身份已变化。");
        bool Select(){
            var unlocks=SaveManager.Instance.GenerateUnlockStateFromProgress().Characters;
            var button=NativeUi.Walk(screen).OfType<NCharacterSelectButton>().FirstOrDefault(b=>
                !b.IsQueuedForDeletion() && !b.IsRandom && b.Character is {} character &&
                Eligible(character.Id.ToString(),b.IsVisibleInTree(),b.IsEnabled,b.IsRandom,b.IsLocked,unlocks.Contains(character)));
            if(button==null)return false;
            // Same delegate path as a local UI selection; never select/ready a remote player.
            button.Select();return lobby.LocalPlayer.character?.Id.ToString()==Character;
        }
        return Apply(lobby.GameMode==GameMode.Standard && !lobby.LocalPlayer.isReady && !lobby.IsAboutToBeginGame(),
            Select,()=>lobby.MaxAscension,level=>{
                lobby.SyncAscensionChange(level);return lobby.Ascension==level;
            });
    }
}
