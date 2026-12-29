using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace Sts2LanCoop.Mod;

internal enum SoloAction { None, Reload, Same, Random }

// Only a fresh character, ascension and seed cross the menu transition. No live player or deck.
internal sealed record SoloRestart(string Character,int Ascension,string Seed,ulong PlayerId)
{
    internal static SoloRestart Plan(SoloAction action,bool solo,bool standard,string character,int ascension,
        ulong playerId,string original,Func<string> random,Func<string,string> canonical)
    {
        if(!solo || !standard || action is not (SoloAction.Same or SoloAction.Random) ||
           string.IsNullOrEmpty(character) || ascension<0 || string.IsNullOrWhiteSpace(original))throw new InvalidOperationException();
        var seed=action==SoloAction.Same?original:random();
        if(string.IsNullOrWhiteSpace(seed) || canonical(seed)!=seed || action==SoloAction.Random && seed==original)
            throw new InvalidDataException();
        return new(character,ascension,seed,playerId);
    }
    internal void CheckPlayer(string character,int level,ulong id,int maximum)
    {
        if(Character!=character || level!=Ascension || level>maximum || PlayerId!=id)throw new InvalidDataException();
    }
    // Explicit restart only. Never write to a game slot or restore over a later native save.
    internal static void Protect(string path,byte[] original,string directory)
    {
        RequireUnchanged(path,original);
        Directory.CreateDirectory(directory);
        var target=Path.Combine(directory,Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original))+".save");
        if(!File.Exists(target)){
            var temp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
            try {
                using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                    output.Write(original);output.Flush(true);
                }
                File.Move(temp,target,false);
            } finally { if(File.Exists(temp))File.Delete(temp); }
        }
        RequireUnchanged(target,original);
        RequireUnchanged(path,original);
    }
    internal static void RequireUnchanged(string path,byte[] original)
    {
        if(original.Length==0 || !File.ReadAllBytes(path).AsSpan().SequenceEqual(original))throw new IOException();
    }
}

// Native bridge: only standard solo adventures, never the LAN room restart pipeline.
internal sealed class NativeSoloRestart
{
    private readonly SoloRestart plan;
    private readonly string path;
    private readonly byte[] original;
    private readonly ModelId character;
    private readonly ModelId[] acts;
    internal NativeSoloRestart(SoloAction action,RunState state,SerializableRun saved)
    {
        var player=state.Players.Single();character=player.Character.Id;
        var standard=state.GameMode==GameMode.Standard && !state.IsCustomGame && state.Modifiers.Count==0 &&
            saved.GameMode==GameMode.Standard && !saved.IsCustomGame && saved.Modifiers is not {Count:>0} &&
            RunManager.Instance.DailyTime==null && saved.DailyTime==null;
        if(!standard)throw new NotSupportedException();
        plan=SoloRestart.Plan(action,RunStorage.Solo,standard,character.ToString(),state.AscensionLevel,player.NetId,
            state.Rng.StringSeed,()=>SeedHelper.GetRandomSeed(),x=>SeedHelper.CanonicalizeSeed(x));
        acts=action==SoloAction.Same?state.Acts.Select(a=>a.Id).ToArray():[];
        Validate(saved);
        path=Godot.ProjectSettings.GlobalizePath(GameBuild.ScopedPath(Path.Combine(UserDataPathProvider.SavesDir,RunSaveManager.runSaveFileName)));
        original=File.ReadAllBytes(path);
        var disk=SaveLibrary.Decode(original);
        if(RunStorage.Key(disk)!=RunStorage.Key(saved) || disk.SaveTime!=saved.SaveTime || disk.CurrentActIndex!=saved.CurrentActIndex ||
           !disk.VisitedMapCoords.SequenceEqual(saved.VisitedMapCoords))throw new InvalidDataException();
        Validate(disk);
    }
    internal void Validate(SerializableRun saved)
    {
        var player=saved.Players.Single();
        var max=SaveManager.Instance.Progress.CharacterStats.TryGetValue(character,out var stats)?stats.MaxAscension:0;
        plan.CheckPlayer(player.CharacterId?.ToString()??"",saved.Ascension,player.NetId,max);
        if(saved.GameMode!=GameMode.Standard || saved.IsCustomGame || saved.Modifiers is {Count:>0} || saved.DailyTime!=null)
            throw new InvalidDataException();
    }
    internal void Protect()=>SoloRestart.Protect(path,original,Godot.ProjectSettings.GlobalizePath("user://LanCrew-solo-restart"));
    internal Task Launch(NGame game,Action verifyMenu)
    {
        var unlocks=SaveManager.Instance.GenerateUnlockStateFromProgress();
        var model=unlocks.Characters.Single(c=>c.Id.Equals(character));
        var chapters=acts.Length>0?acts.Select(id=>ModelDb.GetById<ActModel>(id)).ToArray():
            ActModel.GetRandomList(new RunRngSet(plan.Seed).UpFront,unlocks,false).ToArray();
        if(chapters.Length==0 || chapters.Any(x=>x==null))throw new InvalidDataException();
        var fresh=Player.CreateForNewRun(model,unlocks,plan.PlayerId);
        verifyMenu();
        SoloRestart.RequireUnchanged(path,original);
        Godot.GD.Print("[LanCrew] solo restart: native new run");
        return StartNative(game,fresh,chapters,plan);
    }
    internal static Task StartNative(NGame game,Player fresh,ActModel[] chapters,SoloRestart plan)
    {
        return game.StartNewSingleplayerRun(fresh,true,chapters,[],plan.Seed,GameMode.Standard,false,plan.Ascension);
    }
}
