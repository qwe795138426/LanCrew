using HarmonyLib;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using System.Reflection;
static partial class Tests
{
    static void SlApi(){
        foreach(var t in new[]{typeof(MegaCrit.Sts2.Core.Entities.Multiplayer.NetFullCombatState),typeof(MegaCrit.Sts2.Core.Multiplayer.Game.ChecksumTracker)}){
            Console.WriteLine("TYPE "+t.FullName);
            foreach(var f in t.GetFields(BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic))Console.WriteLine("FIELD "+f);
            foreach(var p in t.GetProperties())Console.WriteLine("PROPERTY "+p);
            foreach(var m in t.GetMethods(BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Static|BindingFlags.DeclaredOnly))Console.WriteLine("METHOD "+m);
        }
        foreach(var i in PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(MegaCrit.Sts2.Core.Entities.Multiplayer.NetFullCombatState),"Serialize")))Console.WriteLine(i);
    }
}
