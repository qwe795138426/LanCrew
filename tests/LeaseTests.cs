using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Connection;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static string LeaseFile => Path.Combine(Catalog.RootPath,"lease.json");
    static bool TempLease(ref WorkingSaveLease __result){__result=new(LeaseFile,WorkingPath);return false;}
    static Action? afterReadback;
    static Action? beforeLeaseManifest;
    static void LeaseManifestBoundary(){Interlocked.Exchange(ref beforeLeaseManifest,null)?.Invoke();}
    static bool failSecondRestore;
    static void FailBackupRestore(string path){
        if(failSecondRestore && path==WorkingPath+".backup")throw new IOException("injected backup restoration failure");
    }
    static bool LanSummary(SerializableRun run,ref RunEntry __result){
        afterReadback?.Invoke();
        __result=new(){GameVersion="v0.115.0",PlayerCount=run.Players.Count,SourceKey=RunStorage.Key(run),
            Slots=run.Players.Select(p=>new SlotSummary{NativeId=p.NetId}).ToList()};
        return false;
    }
    static Task? exitSave;
    static readonly ManualResetEventSlim nativeWritten=new(false);
    static Task? ExitSave(SaveManager? manager)=>exitSave;
    static IEnumerable<CodeInstruction> LeaseBoundaries(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is MethodInfo m){
                if(m.DeclaringType==typeof(Godot.GD) && m.Name=="PushError"){op.opcode=OpCodes.Pop;op.operand=null;}
                if(m.DeclaringType==typeof(SaveManager) && m.Name=="get_Instance"){op.opcode=OpCodes.Ldnull;op.operand=null;}
                if(m.DeclaringType==typeof(SaveManager) && m.Name=="get_CurrentRunSaveTask"){
                    op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(ExitSave));
                }
            }
            yield return op;
        }
    }
    // Replace the engine writer only. The real Harmony state, async context, readback,
    // provenance checks, publication, journal and exit paths execute in an isolated profile.
    static readonly AsyncLocal<RunStorage.NativeWrite?> NativeContext =
        (AsyncLocal<RunStorage.NativeWrite?>)AccessTools.Field(typeof(RunStorage),"Writing").GetValue(null)!;
    sealed class SyntheticWriter {
    readonly IProfileIdProvider _profileIdProvider=Blank<SaveManager>();
    readonly ISaveStore _saveStore=Blank<GodotFileIo>();
    [MethodImpl(MethodImplOptions.NoInlining)]
    public async Task NativeWriter(SerializableRun save,bool isMultiplayer,byte[][] buffers,Task done,byte[]? replacement){
        await Task.Yield();
        foreach(var bytes in buffers){
            var buffer=bytes.ToArray();
            NativeContext.Value!.Observe(buffer);
            if(File.Exists(WorkingPath))File.Copy(WorkingPath,WorkingPath+".backup",true);
            File.WriteAllBytes(WorkingPath,buffer);Array.Clear(buffer);
        }
        if(replacement!=null)File.WriteAllBytes(WorkingPath,replacement);
        nativeWritten.Set();
        await done;
    }
    }
    static void LeaseTests(){
        InstallRestartHarness();
        HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
        HarmonyMethod Archive(string name)=>new(typeof(ArchiveNativeSavePatch),name);
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Lease"),prefix:Hook(nameof(TempLease)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(RunStorage),"Scope"),prefix:Hook(nameof(SoloScope)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"WorkingPath"),prefix:Hook(nameof(SoloPath)));
        Hooks.Patch(AccessTools.PropertyGetter(typeof(SaveLibrary),"Catalog"),prefix:Hook(nameof(TestCatalog)));
        Hooks.Patch(AccessTools.Method(typeof(SaveLibrary),"Summarize"),prefix:Hook(nameof(LanSummary)));
        Hooks.Patch(AccessTools.Method(typeof(WorkingSaveLease),"RestoreFile"),prefix:Hook(nameof(FailBackupRestore)));
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),"AtomicManifest"),prefix:Hook(nameof(ManifestFailure)));
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),"AtomicManifest"),prefix:Hook(nameof(LeaseManifestBoundary)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(ArchiveNativeSavePatch),"Capture")),transpiler:Hook(nameof(LeaseBoundaries)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(SaveLibrary),"RestoreReloadPoint")),transpiler:Hook(nameof(LeaseBoundaries)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunStorage),"ReleaseLanSlot")),transpiler:Hook(nameof(LeaseBoundaries)));
        Hooks.Patch(AccessTools.Method(typeof(SyntheticWriter),nameof(SyntheticWriter.NativeWriter)),prefix:Archive("Prefix"),postfix:Archive("Postfix"),finalizer:Archive("Finalizer"));
        HookSaveBoundaries();
        AccessTools.Field(typeof(LanSession),"_settings").SetValue(null,Settings);
        void Host(bool active){
            AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[active]);
            AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[active?Blank<NetHostGameService>():null]);
        }
        RunEntry Setup(RunCatalog root,bool main=true,bool backup=true){
            var c=Scoped(root);var entry=Save(c);
            if(main)File.WriteAllBytes(WorkingPath,Payload(90));
            if(backup)File.WriteAllBytes(WorkingPath+".backup",Payload(89));
            SaveLibrary.FinishReload(false);SaveLibrary.Failed(null!);
            AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[entry]);
            RunStorage.AcquireLanSlot(RunStorage.Lease.Inspect());Host(true);exitSave=null;
            return entry;
        }
        Task Write(byte[] bytes,byte[]? expected=null,byte[]? replacement=null,Task? done=null,byte[]? prior=null){
            nativeWritten.Reset();
            var task=new SyntheticWriter().NativeWriter(SaveLibrary.Decode(expected??bytes),true,prior==null?[bytes]:[prior,bytes],done??Task.CompletedTask,replacement);
            Check(NativeContext.Value==null,"native context leaked to caller");return task;
        }
        void Wait(Task task)=>task.GetAwaiter().GetResult();
        void Pair(byte[]? main,byte[]? backup){
            void Exact(string path,byte[]? bytes)=>Check(bytes==null?!File.Exists(path):File.ReadAllBytes(path).SequenceEqual(bytes),"changed "+path);
            Exact(WorkingPath,main);Exact(WorkingPath+".backup",backup);
        }
        void Exit(bool main=true,bool backup=true){
            Host(false);Wait(RunStorage.ReleaseLanSlot());RunStorage.Lease.Restore();RunStorage.Lease.Restore();
            Check(!RunStorage.Lease.Exists,"journal survived successful exit");Pair(main?Payload(90):null,backup?Payload(89):null);
        }
        void Conflict(bool main=true,bool backup=true){
            var lease=RunStorage.Lease;var before=Tree(Path.GetDirectoryName(WorkingPath)!);
            var journal=File.ReadAllBytes(LeaseFile);
            Check(lease.HasConflict(),"unverified write authorized");
            Host(false);Wait(RunStorage.ReleaseLanSlot());
            for(int i=0;i<2;i++)Fails<IOException>(lease.Restore);
            Check(Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(before) && File.ReadAllBytes(LeaseFile).SequenceEqual(journal),"conflict overwritten");
            var dir=lease.PreserveConflictAndRestore(Path.Combine(Catalog.RootPath,"conflicts"));
            Check(File.ReadAllBytes(Path.Combine(dir,"lease.json")).SequenceEqual(journal),"lost journal");
            Check(Tree(dir).Where(s=>!s.Contains("lease.json")).SequenceEqual(before),"lost conflicting files");
            Pair(main?Payload(90):null,backup?Payload(89):null);lease.Restore();
        }
        foreach(var (main,backup) in new[]{(true,true),(true,false),(false,true),(false,false)})
            Test($"lease native save, rotation and idempotent exit {main}/{backup}",root=>{
                var entry=Setup(root,main,backup);Wait(Write(Payload(2)));Wait(Write(Payload(3)));
                Pair(Payload(3),Payload(2));
                Check(Catalog.ReadPayload(Catalog.Read(entry.Id)).SequenceEqual(Payload(3)),"archive differs from readback");Exit(main,backup);
            });
        foreach(bool cancel in new[]{true,false})Test("lease SL exact extension bytes, buffer reuse, cancel="+cancel,root=>{
            var entry=Setup(root);SaveLibrary.HoldForReload(entry);
            var final=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Payload(2))[..^1]+",\"_extension\":true}");
            Wait(Write(final,prior:Payload(2)));Pair(final,Payload(2));
            if(cancel)SaveLibrary.FinishReload(false);else Wait(SaveLibrary.PublishReload(default,()=>{}));
            Check(Catalog.ReadPayload(Catalog.Read(entry.Id)).SequenceEqual(cancel?Payload(1):final),"incorrect SL publication");Exit();
        });
        Test("lease in-flight native write invalidates prefetch before archive publication",root=>{
            ActiveEntry=Setup(root);
            Wait(SaveLibrary.Ahead.Warm(Catalog,ActiveEntry,AdmissionTransport.Session,SaveLibrary.ArchiveGeneration,SaveLibrary.WriteVersion));
            var point=SaveLibrary.EnsureSaved().GetAwaiter().GetResult();Check(point.CachedRoom!=null,"not warm");
            var barrier=new TaskCompletionSource();var task=Write(Payload(2),done:barrier.Task);
            try{
                Check(nativeWritten.Wait(5000) && SaveLibrary.Writing,"untracked native writer");
                Fails<IOException>(()=>SaveLibrary.CheckPoint(point,default));
                Fails<IOException>(()=>Wait(SaveLibrary.EnsureSaved()));
            }finally{barrier.SetResult();Wait(task);}
            Check(!SaveLibrary.Writing,"native write guard leaked");
            Fails<IOException>(()=>SaveLibrary.CheckPoint(point,default));Exit();
        });
        foreach(var window in new[]{"manifest","pending","rename"})Test("lease late native archive preserves external head "+window,root=>{
            var e=Setup(root);RunEntry? external=null;byte[]? manifest=null;
            void Replace(){
                var otherCatalog=new RunCatalog(Catalog.RootPath);
                external=window=="rename"?otherCatalog.Rename(e.Id,"External"):Save(otherCatalog,77,e);
                manifest=File.ReadAllBytes(Manifest(Catalog,e));
            }
            var gate=new TaskCompletionSource();var pending=Write(Payload(2),done:gate.Task);
            try{
                Check(nativeWritten.Wait(5000),"native write did not reach disk");
                if(window=="pending")Replace();else beforeLeaseManifest=Replace;
            }finally{gate.SetResult();}
            try{
                try{Wait(pending);}catch(IOException){}
                Check(external!=null && File.ReadAllBytes(Manifest(Catalog,e)).SequenceEqual(manifest!),"late archive replaced external manifest: "+window);
                Check(pending.IsFaulted && SaveLibrary.LastError is IOException && SaveLibrary.ActiveEntry==e,"failed publication accepted");
                Check(Catalog.ReadPayload(external!).SequenceEqual(Payload(window=="rename"?1:77)) &&
                    CountRevisions(Catalog,e)==(window=="rename"?1:2),"external payload lost or stale revision leaked");
                Pair(Payload(2),Payload(90));Exit();
            }finally{beforeLeaseManifest=null;}
        });
        Test("lease archive failure after verification, faulted exit",root=>{
            var e=Setup(root);failManifest=true;
            try{exitSave=Write(Payload(2));Fails<IOException>(()=>Wait(exitSave));}finally{failManifest=false;}
            Check(Catalog.Read(e.Id).Revision==e.Revision && SaveLibrary.LastError!=null,"failed archive published");Exit();
        });
        Test("lease cancelled native write, absent originals",root=>{
            Setup(root,false,false);exitSave=Write(Payload(2),done:Task.FromCanceled(new(true)));
            Fails<OperationCanceledException>(()=>Wait(exitSave));Conflict(false,false);
        });
        var other=Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Payload(2)).Replace("TESTSEED","OTHERSEED"));
        foreach(var mode in new[]{"corrupt","foreign","other-source","same-source-replaced","unobserved","bad-rotation"})
            Test("lease rejects "+mode,root=>{
                var e=Setup(root);var journal=File.ReadAllBytes(LeaseFile);
                var task=mode switch{
                    "corrupt"=>Write("{"u8.ToArray(),Payload(2)),
                    "foreign"=>Write(other,Payload(2)),
                    "other-source"=>Write(other),
                    "same-source-replaced"=>Write(Payload(2),replacement:Payload(3)),
                    "unobserved"=>new SyntheticWriter().NativeWriter(SaveLibrary.Decode(Payload(2)),true,[],Task.CompletedTask,Payload(2)),
                    _=>Write(Payload(2),prior:other)
                };
                Fails<Exception>(()=>Wait(task));
                Check(File.ReadAllBytes(LeaseFile).SequenceEqual(journal) && Catalog.Read(e.Id).Revision==e.Revision,"failed readback mutated journal or archive");Conflict();
            });
        Test("lease SL rollback stops after disconnect while awaiting native save",root=>{
            var e=Setup(root);SaveLibrary.HoldForReload(e);var barrier=new TaskCompletionSource();exitSave=barrier.Task;
            var pending=SaveLibrary.RestoreReloadPoint(Payload(1));Check(!pending.IsCompleted,"did not wait for writer");
            Host(false);barrier.SetResult();Fails<IOException>(()=>Wait(pending));
            SaveLibrary.FinishReload(false);Exit();
        });
        Test("lease prior journal cannot grant a previous WriteFile intent",root=>{
            Setup(root);var main=Payload(90);var backup=Payload(89);
            string Digest(byte[] bytes)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            File.WriteAllBytes(LeaseFile,JsonSerializer.SerializeToUtf8Bytes(new{Original=main,Backup=backup,
                Allowed=new[]{Digest(main),Digest(backup),Digest(other)}}));
            File.WriteAllBytes(WorkingPath,other);Conflict();
        });
        Test("lease damaged original fails closed without mutating slot",root=>{
            Setup(root);Wait(Write(Payload(2)));var journal=File.ReadAllBytes(LeaseFile);
            var bad=System.Text.Json.Nodes.JsonNode.Parse(journal)!;bad["Original"]=null;
            File.WriteAllText(LeaseFile,bad.ToJsonString());Fails<IOException>(RunStorage.Lease.Restore);
            Pair(Payload(2),Payload(90));File.WriteAllBytes(LeaseFile,journal);Exit();
        });
        foreach(var suffix in new[]{"",".backup"})Test("lease swapped between readback and authorization "+suffix,root=>{
            var e=Setup(root);var journal=File.ReadAllBytes(LeaseFile);
            afterReadback=()=>File.WriteAllBytes(WorkingPath+suffix,other);
            try{Fails<IOException>(()=>Wait(Write(Payload(2))));}finally{afterReadback=null;}
            Check(File.ReadAllBytes(LeaseFile).SequenceEqual(journal) && Catalog.Read(e.Id).Revision==e.Revision,"changed slot authorized");
            Pair(suffix==""?other:Payload(2),suffix==""?Payload(90):other);Conflict();
        });
        Test("lease interrupted restore resumes after main is restored",root=>{
            Setup(root);Wait(Write(Payload(2)));Host(false);failSecondRestore=true;
            try{Fails<IOException>(RunStorage.Lease.Restore);}finally{failSecondRestore=false;}
            Pair(Payload(90),Payload(90));Check(RunStorage.Lease.Exists,"journal removed before backup restoration");Exit();
        });
        foreach(var suffix in new[]{"",".backup"})Test("lease interrupted return preserves later foreign replacement "+suffix,root=>{
            Setup(root);Wait(Write(Payload(2)));Host(false);failSecondRestore=true;
            try{Fails<IOException>(RunStorage.Lease.Restore);}finally{failSecondRestore=false;}
            Pair(Payload(90),Payload(90));File.WriteAllBytes(WorkingPath+suffix,other);
            Conflict();
        });
        Test("lease old SL generation cannot authorize or consume next write",root=>{
            var e=Setup(root);SaveLibrary.HoldForReload(e);var barrier=new TaskCompletionSource();
            var task=Write(Payload(2),done:barrier.Task);
            Check(nativeWritten.Wait(5000),"write never reached disk");
            SaveLibrary.FinishReload(false);barrier.SetResult();Wait(task);Conflict();
        });
        Test("lease rejects late callback after session replacement",root=>{
            Setup(root);var barrier=new TaskCompletionSource();var task=Write(Payload(2),done:barrier.Task);
            Check(nativeWritten.Wait(5000),"write never reached disk");
            Host(true);barrier.SetResult();Wait(task);Conflict();
        });
        foreach(var mode in new[]{"main","backup","old-main","backup-only","absent"})Test("lease replacement after verification "+mode,root=>{
            var keep=mode!="absent";Setup(root,keep,keep);Wait(Write(Payload(2)));Wait(Write(Payload(3)));
            if(mode=="backup-only")File.WriteAllBytes(WorkingPath+".backup",other);
            else if(mode=="backup")File.WriteAllBytes(WorkingPath+".backup",Payload(3));
            else File.WriteAllBytes(WorkingPath,mode=="old-main"?Payload(2):other);
            Fails<IOException>(()=>Wait(Write(Payload(4))));Conflict(keep,keep);
        });
        EndingLeaseTests();
        AbandonTests();
    }
}
