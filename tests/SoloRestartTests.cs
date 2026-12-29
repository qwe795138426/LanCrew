using Sts2LanCoop.Mod;

static partial class Tests
{
    static object[]? soloStartArguments;
    static void RecordSoloStart(object[] __args)=>soloStartArguments=__args.ToArray();
    static void CheckSoloRestartHandoff(MegaCrit.Sts2.Core.Runs.RunState state)
    {
        var game=Blank<MegaCrit.Sts2.Core.Nodes.NGame>();
        var player=state.Players.Single();
        var acts=Array.Empty<MegaCrit.Sts2.Core.Models.ActModel>();
        Hooks.Patch(HarmonyLib.AccessTools.Method(game.GetType(),"StartNewSingleplayerRun"),prefix:new HarmonyLib.HarmonyMethod(typeof(Tests),nameof(RecordSoloStart)));
        foreach(var seed in new[]{"ORIGINAL","FRESH"}){
            var plan=new SoloRestart("hero",6,seed,42);
            soloStartArguments=null;soloCalls=0;soloNative=Task.FromResult(state);
            var task=NativeSoloRestart.StartNative(game,player,acts,plan);
            Check(ReferenceEquals(task,soloNative) && soloCalls==1 && soloStartArguments is {Length:9} a &&
                ReferenceEquals(a[0],player) && a[1] is true && ReferenceEquals(a[2],acts) &&
                a[3] is IReadOnlyList<MegaCrit.Sts2.Core.Models.ModifierModel> {Count:0} &&
                (string)a[4]==seed && a[5] is MegaCrit.Sts2.Core.Runs.GameMode.Standard && a[6] is false && a[7] is 6 && a[8]==null,
                "native solo start arguments or task changed");
        }
        soloStartArguments=null;
        Console.WriteLine("PASS solo restart native dispatch: one task, saved standard singleplayer, same/random seed, ascension, no daily/modifiers");
    }
    static async Task SoloRestartCases()
    {
        var keys=("Ctrl+F8","Shift+F9","Shift+F10");
        string Route(int n,bool ctrl,bool shift,bool echo=false)=>SoloShortcut.Select(keys,n,ctrl,false,shift,echo).ToString();
        Check(Route(8,true,false)=="Reload" && Route(9,false,true)=="Same" && Route(10,false,true)=="Random" &&
            Route(9,false,true,true)=="None" && Route(9,false,false)=="None","solo reload/restart keys");
        // BEGIN cases
        Check(SoloShortcut.Select(("Ctrl+F8","off","off"),9,false,false,true,false)==SoloAction.None,"off restarted");
        int rolls=0;
        SoloRestart Plan(SoloAction action,bool solo=true,bool standard=true)=>SoloRestart.Plan(action,solo,standard,"hero",6,42,"ORIGINAL",()=>{rolls++;return "FRESH";},x=>x);
        var fixedRun=Plan(SoloAction.Same);Check(fixedRun.Seed=="ORIGINAL" && rolls==0,"same consumed randomness");
        var rerolled=Plan(SoloAction.Random);Check(rerolled.Seed=="FRESH" && rolls==1 && rerolled with{Seed="ORIGINAL"}==fixedRun,"random changed identity");
        fixedRun.CheckPlayer("hero",6,42,6);
        void Refuse(Action attempt){try{attempt();}catch(Exception e) when(e is InvalidOperationException or InvalidDataException or IOException){return;}throw new Exception("unsafe restart allowed");}
        Refuse(()=>Plan(SoloAction.Random,false));Refuse(()=>Plan(SoloAction.Same,true,false));Refuse(()=>Plan(SoloAction.Reload));
        Refuse(()=>fixedRun.CheckPlayer("other",6,42,6));Refuse(()=>fixedRun.CheckPlayer("hero",5,42,6));
        Refuse(()=>fixedRun.CheckPlayer("hero",6,43,6));Refuse(()=>fixedRun.CheckPlayer("hero",6,42,5));
        Refuse(()=>SoloRestart.Plan(SoloAction.Random,true,true,"hero",6,42,"X",()=>"X",x=>x));
        Check(rolls==1,"wrong mode consumed random");
        var dir=Directory.CreateTempSubdirectory("solo-restart-");
        try {
            var file=Path.Combine(dir.FullName,"current_run.save");var copies=Path.Combine(dir.FullName,"copies");
            byte[] original=[1,2,3,4],other=[9,8,7];File.WriteAllBytes(file,original);File.WriteAllBytes(file+".backup",other);
            var flow=new SoloTransition();var owner=new object();int exits=0,starts=0,errors=0;
            var ready=new TaskCompletionSource<bool>();
            Task Leave(){SoloRestart.Protect(file,original,copies);exits++;return Task.CompletedTask;}
            Task Start(){SoloRestart.RequireUnchanged(file,original);starts++;return Task.CompletedTask;}
            Task Go(Func<Task<bool>> confirm,Func<Task>? start=null)=>flow.Run(owner,Leave,start??Start,TimeSpan.FromSeconds(2),_=>errors++,confirm:confirm);
            Task<bool> Yes()=>Task.FromResult(true);
            var prompt=Go(()=>ready.Task);await Go(Yes);Check(flow.Busy && exits==0 && starts==0,"double prompt");
            ready.SetResult(false);await prompt;Check(!flow.Busy && exits==0 && !Directory.Exists(copies),"cancel wrote or left");
            await Go(Yes,()=>throw new IOException());Check(errors==1 && exits==1 && starts==0 && File.ReadAllBytes(file).SequenceEqual(original),"launch failure lost original");
            var retained=Directory.GetFiles(copies).Single();Check(File.ReadAllBytes(retained).SequenceEqual(original),"backup unreadable");
            await Go(Yes);await Go(Yes);Check(starts==2 && exits==3 && Directory.GetFiles(copies).Length==1,"repeat or duplicate protection");
            await Go(Yes,()=>{File.WriteAllBytes(file,other);throw new IOException();});
            Check(errors==2 && File.ReadAllBytes(retained).SequenceEqual(original) && File.ReadAllBytes(file).SequenceEqual(other),"late native write overwritten or protection lost");
            await Go(Yes);Check(errors==3 && exits==4 && starts==2 && !flow.Busy,"changed file reused");
            File.WriteAllBytes(file,original);File.WriteAllBytes(retained,other);await Go(Yes);
            Check(errors==4 && exits==4 && starts==2 && File.ReadAllBytes(retained).SequenceEqual(other) && File.ReadAllBytes(file+".backup").SequenceEqual(other),"bad copy or backup overwritten");
        } finally {dir.Delete(true);}
        Console.WriteLine("PASS solo restart: same/random, character, ascension, owner, mode, off, cancel, repeat, failure before/after native write, preserved copy");
        // END cases
    }
}
