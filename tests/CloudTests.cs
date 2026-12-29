using System.Reflection.Emit;
using System.Text;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static readonly DateTime CloudTime = new(2025,1,2,3,4,5,DateTimeKind.Utc);
    static string? otherCloudPath;
    sealed class MockCloud : ICloudSaveStore, IDisposable
    {
        public readonly Dictionary<string,byte[]> Files = new();
        public readonly List<string> Calls = new();
        public bool RejectUpload,RejectProbe,RejectMainProbe;
        public Action? AfterUpload;
        public DateTime Time = CloudTime;
        readonly bool existing;
        public MockCloud(bool existing){
            this.existing=existing;
            if(existing){Files[WorkingPath]=Payload(700);Files[WorkingPath+".backup"]=Payload(699);}
        }
        public void Originals(){
            Check(existing ? Files[WorkingPath].SequenceEqual(Payload(700)) && Files[WorkingPath+".backup"].SequenceEqual(Payload(699)) :
                !Files.ContainsKey(WorkingPath) && !Files.ContainsKey(WorkingPath+".backup"),"cloud original/backup changed");
        }
        public void Dispose(){Originals();Check(Calls.Count==0,"unexpected cloud activity "+string.Join(", ",Calls));}
        public void WriteFile(string path,byte[] data){
            Calls.Add("write "+path);
            if(RejectUpload)throw new IOException("injected cloud outage");
            Files[path]=data.ToArray();AfterUpload?.Invoke();
        }
        public void WriteFile(string path,string content)=>WriteFile(path,Encoding.UTF8.GetBytes(content));
        public Task WriteFileAsync(string path,byte[] data){WriteFile(path,data);return Task.CompletedTask;}
        public Task WriteFileAsync(string path,string content){WriteFile(path,content);return Task.CompletedTask;}
        public string ReadFile(string path){Calls.Add("read "+path);return Encoding.UTF8.GetString(Files[path]);}
        public Task<string?> ReadFileAsync(string path)=>Task.FromResult<string?>(ReadFile(path));
        public bool FileExists(string path){Calls.Add("exists "+path);if(RejectProbe || RejectMainProbe && path==WorkingPath)throw new IOException("injected probe outage");return Files.ContainsKey(path);}
        public int GetFileSize(string path){Calls.Add("size "+path);return Files[path].Length;}
        public DateTimeOffset GetLastModifiedTime(string path){Calls.Add("time "+path);return path==WorkingPath?Time:CloudTime;}
        public void DeleteFile(string path){Calls.Add("delete "+path);Files.Remove(path);}
        public void RenameFile(string from,string to){Calls.Add("rename "+from);Files[to]=Files[from];Files.Remove(from);}
        public void ForgetFile(string path)=>Calls.Add("forget "+path);
        public void SetLastModifiedTime(string path,DateTimeOffset time)=>Calls.Add("timestamp "+path);
        public string GetFullPath(string filename)=>filename;
        public bool HasCloudFiles()=>Files.Count!=0;
        public bool IsFilePersisted(string path)=>FileExists(path);
        public bool HasUserEnabledCloudSync()=>true;
        public void BeginSaveBatch(){}
        public void EndSaveBatch(){}
        public bool DirectoryExists(string path)=>false;
        public string[] GetFilesInDirectory(string path)=>[];
        public string[] GetDirectoriesInDirectory(string path)=>[];
        public void CreateDirectory(string path)=>Calls.Add("mkdir "+path);
        public void DeleteDirectory(string path)=>Calls.Add("rmdir "+path);
        public void DeleteTemporaryFiles(string path)=>Calls.Add("cleanup "+path);
    }
    static bool CloudProfilePath(IProfileIdProvider ____profileIdProvider,ref string __result){
        __result=____profileIdProvider.CurrentProfileId==2?otherCloudPath!:WorkingPath;return false;
    }
    static bool TempProfile(ref string __result){__result=Path.Combine(Path.GetDirectoryName(WorkingPath)!,"profile.save");return false;}
    static bool TempJournal(string scope,ref string __result){
        __result=Path.Combine(Path.GetDirectoryName(Catalog.RootPath)!,scope,"lease.json");return false;
    }
    static bool DiskExists(string path,ref bool __result){__result=File.Exists(path);return false;}
    static bool DiskTime(string path,ref DateTimeOffset __result){__result=File.GetLastWriteTimeUtc(path);return false;}
    static bool DiskStamp(string path,DateTimeOffset time){File.SetLastWriteTimeUtc(path,time.UtcDateTime);return false;}
    static bool DiskSize(string path,ref int __result){__result=(int)new FileInfo(path).Length;return false;}
    static bool DiskRead(string path,ref Task<string> __result){__result=File.ReadAllTextAsync(path);return false;}
    static void SyncLocal(GodotFileIo store,string path,byte[] bytes)=>WriteLocalAsync(store,path,bytes).GetAwaiter().GetResult();
    static IEnumerable<CodeInstruction> SyncWriter(IEnumerable<CodeInstruction> instructions){
        yield return new(OpCodes.Ldarg_0);yield return new(OpCodes.Ldarg_1);yield return new(OpCodes.Ldarg_2);
        yield return CodeInstruction.Call(typeof(Tests),nameof(SyncLocal));yield return new(OpCodes.Ret);
    }
    static IEnumerable<CodeInstruction> DiskRename(IEnumerable<CodeInstruction> instructions){
        yield return new(OpCodes.Ldarg_1);yield return new(OpCodes.Ldarg_2);yield return new(OpCodes.Ldc_I4_1);
        yield return new(OpCodes.Call,AccessTools.Method(typeof(File),nameof(File.Move),[typeof(string),typeof(string),typeof(bool)]));
        yield return new(OpCodes.Ret);
    }
    static IEnumerable<CodeInstruction> SkipCloudLog(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is System.Reflection.MethodInfo m && m.DeclaringType==typeof(MegaCrit.Sts2.Core.Logging.Log) && m.IsStatic && m.ReturnType==typeof(void)){
                foreach(var arg in m.GetParameters())yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(op);
            }else yield return op;
        }
    }
    static void InstallCloudBoundaries(){
        HarmonyMethod Hook(string name)=>new(typeof(Tests),name);
        Hooks.Patch(AccessTools.Method(typeof(RunStorage),"JournalPath"),prefix:Hook(nameof(TempJournal)));
        Hooks.Patch(AccessTools.Method(typeof(ProfileSaveManager),"GetProfileSavePath"),prefix:Hook(nameof(TempProfile)));
        foreach(var t in new[]{typeof(LocalCloudWrite),typeof(LocalCloudWriteAsync),typeof(DeferSlotSync),typeof(GuardCloudFiles),typeof(QueuedLanSave),typeof(ReloadSource)})
            Hooks.CreateClassProcessor(t).Patch();
        foreach(var method in new[]{"SyncCloudToLocalInternal","SyncCloudToLocal","OverwriteCloudWithLocal"})
            Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(CloudSaveStore),method)),transpiler:Hook(nameof(SkipCloudLog)));
        var io=typeof(GodotFileIo);
        foreach(var (method,handler) in new[]{("FileExists",nameof(DiskExists)),("GetLastModifiedTime",nameof(DiskTime)),
            ("GetFileSize",nameof(DiskSize)),("ReadFileAsync",nameof(DiskRead)),("SetLastModifiedTime",nameof(DiskStamp))})
            Hooks.Patch(AccessTools.Method(io,method),prefix:Hook(handler));
        Hooks.Patch(AccessTools.Method(io,"WriteFile",[typeof(string),typeof(byte[])]),transpiler:Hook(nameof(SyncWriter)));
        Hooks.Patch(AccessTools.Method(io,"RenameFile"),transpiler:Hook(nameof(DiskRename)));
    }
    static void FirstCloudStartup(RunCatalog root,string mode,GodotFileIo local,MockCloud remote,byte[] lan,Action pair){
        void Wait(Task t)=>t.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        string path=WorkingPath,backup=path+".backup",profile=ProfileSaveManager.GetProfileSavePath();
        string progress=Path.Combine(local.SaveDir,"progress.save");
        string second=Path.Combine(Directory.CreateDirectory(Path.Combine(root.RootPath,"second","saves")).FullName,Path.GetFileName(path));
        File.WriteAllBytes(profile,Payload(10));File.WriteAllBytes(progress,Payload(11));File.WriteAllBytes(second,Payload(12));
        var conflict=mode.StartsWith("first-conflict");bool newer=mode.EndsWith("new-cloud");
        if(conflict)File.WriteAllBytes(backup,unknown);
        AccessTools.Field(typeof(RunStorage),"_slot").SetValue(null,null);
        var before=Tree(local.SaveDir);var journal=File.ReadAllBytes(LeaseFile);
        CloudSaveStore Startup(bool upload){
            var store=new CloudSaveStore(local,remote);var manager=Blank<SaveManager>();
            AccessTools.Field(typeof(SaveManager),"_saveStore").SetValue(manager,store);
            Check(manager.ShouldOverwriteCloudWithLocal()==upload,"wrong native startup branch");
            foreach(string file in new[]{profile,progress,path,second})
                Wait(upload?store.OverwriteCloudWithLocal(file):store.SyncCloudToLocal(file));
            Check(remote.Files[profile].SequenceEqual(Payload(10)) && remote.Files[progress].SequenceEqual(Payload(11)) &&
                remote.Files[second].SequenceEqual(Payload(12)) && File.ReadAllBytes(second).SequenceEqual(Payload(12)),"profile isolation");
            return store;
        }
        Startup(true);remote.Originals();
        Check(remote.Calls.Where(c=>c.EndsWith(path)).SequenceEqual(["exists "+path]) &&
            before.SequenceEqual(Tree(local.SaveDir)),"first sync touched borrowed files");
        var registered=File.ReadAllBytes(LeaseFile);
        if(mode=="first-no-original")LeaseExact(LeaseFile,journal);
        else OnlyUploadDecisionChanged(journal,registered);
        journal=registered;
        remote.Calls.Clear();Startup(false);remote.Originals();
        Check(!remote.Calls.Any(c=>c.Contains(path)) && before.SequenceEqual(Tree(local.SaveDir)),"download during lease");
        if(conflict){
            var kept=RunStorage.Lease.PreserveConflictAndRestore(Path.Combine(root.RootPath,"kept"));
            Check(File.ReadAllBytes(Path.Combine(kept,Path.GetFileName(path))).SequenceEqual(lan) &&
                File.ReadAllBytes(Path.Combine(kept,Path.GetFileName(backup))).SequenceEqual(unknown) &&
                File.ReadAllBytes(Path.Combine(kept,"lease.json")).SequenceEqual(journal),"first conflict copy");
        }else RunStorage.Lease.Restore();
        pair();Check(!RunStorage.Lease.Exists,"lease still active");
        if(newer){remote.Files[path]=Payload(80);remote.Files[backup]=Payload(79);} // same length, different content
        remote.Time=CloudTime.AddDays(2);
        if(mode=="first-late-local"){
            // Submission succeeded, but before verification another writer replaced the local main.
            var stamp=CloudTime.AddDays(1);
            remote.AfterUpload=()=>{File.WriteAllBytes(path,Payload(81));File.SetLastWriteTimeUtc(path,stamp);};
            remote.Calls.Clear();Startup(false);remote.AfterUpload=null;Startup(false);
            Check(remote.Files[path].SequenceEqual(Payload(90)) && !remote.Files.ContainsKey(backup) &&
                remote.Calls.Count(c=>c=="write "+path)==1 && RunStorage.Lease.DeferredUpload()!=null &&
                File.ReadAllBytes(path).SequenceEqual(Payload(81)) && File.GetLastWriteTimeUtc(path)==stamp &&
                File.ReadAllBytes(backup).SequenceEqual(Payload(89)),"late local save changed or pending marker consumed");
            File.WriteAllBytes(path,Payload(90));Startup(false);
            Check(remote.Calls.Count(c=>c=="write "+path)==1 && RunStorage.Lease.DeferredUpload()==null &&
                File.GetLastWriteTimeUtc(path)==remote.Time,"verified retry duplicated upload or failed to finish");
            return;
        }
        if(mode=="first-write-error"){
            // Even a synchronous IOException cannot prove that no bytes were committed.
            remote.RejectUpload=true;Startup(false);remote.RejectUpload=false;pair();remote.Originals();
            Check(RunStorage.Lease.DeferredUpload()!=null,"lost upload after outage");
            ColdLeaseMemory();Startup(false);Startup(false);pair();remote.Originals();
            Check(remote.Calls.Count(c=>c=="write "+path)==1 && RunStorage.Lease.DeferredUpload()!=null,"blind retry after uncertain submission");
            remote.Files[path]=Payload(90);Startup(false);
            Check(remote.Calls.Count(c=>c=="write "+path)==1 && RunStorage.Lease.DeferredUpload()==null &&
                File.GetLastWriteTimeUtc(path)==remote.Time,"verified recovery after write error");
            return;
        }
        if(mode=="first-retry"){
            // Retry is safe when the failure precedes the submission call.
            remote.RejectMainProbe=true;Startup(false);remote.RejectMainProbe=false;pair();remote.Originals();
            Check(!remote.Calls.Contains("write "+path) && RunStorage.Lease.DeferredUpload()!=null,"lost upload after probe outage");
        }
        if(mode.StartsWith("first-swapped")){
            File.WriteAllBytes(mode.EndsWith("main")?path:backup,lan);
            var swapped=Tree(local.SaveDir);Startup(false);remote.Originals();
            Check(swapped.SequenceEqual(Tree(local.SaveDir)),"unverified pair removed");
            File.WriteAllBytes(path,Payload(90));File.WriteAllBytes(backup,Payload(89));
            File.SetLastWriteTimeUtc(backup,CloudTime.AddDays(-1));
        }
        remote.Calls.Clear();Startup(false);Startup(false);
        var changes=remote.Calls.Where(c=>c.Contains(path) && !new[]{"exists ","read ","size ","time "}.Any(c.StartsWith)).ToArray();
        if(newer){
            pair();Check(remote.Files[path].SequenceEqual(Payload(80)) && remote.Files[backup].SequenceEqual(Payload(79)) &&
                changes.Length==0 && RunStorage.Lease.DeferredUpload()!=null,"another device overwritten");
            // Explicit vanilla save or deletion should still synchronize and retire the marker.
            var vanilla=new CloudSaveStore(local,remote);
            if(conflict){
                endingFault="vanilla";vanilla.DeleteFile(path);vanilla.DeleteFile(backup);endingFault="";
                remote.Originals();Check(!File.Exists(path) && !File.Exists(backup),"vanilla deletion blocked");
            }else{
                Wait(vanilla.WriteFileAsync(path,Payload(60)));
                Check(remote.Files[path].SequenceEqual(Payload(60)) && File.ReadAllBytes(path).SequenceEqual(Payload(60)),"vanilla save blocked");
            }
            Startup(false);Check(RunStorage.Lease.DeferredUpload()==null,"stale pending record");
        }else if(mode=="first-no-original"){
            pair();remote.Originals();Check(changes.Length==0 && RunStorage.Lease.DeferredUpload()==null,"uploaded LAN without originals");
        }else{
            Check(changes.SequenceEqual(["write "+path]) && remote.Files[path].SequenceEqual(Payload(90)) && !remote.Files.ContainsKey(backup) &&
                File.ReadAllBytes(path).SequenceEqual(Payload(90)) && File.ReadAllBytes(backup).SequenceEqual(Payload(89)) &&
                File.GetLastWriteTimeUtc(path)==remote.Time && File.GetLastWriteTimeUtc(backup)==CloudTime.AddDays(-1) &&
                RunStorage.Lease.DeferredUpload()==null,"deferred upload bytes, time or retry");
        }
    }
    static void CloudTests(){
        var failures=new List<Exception>();
        foreach(Action suite in new Action[]{CloudJournalFailureTests,CloudDecisionTests})
            try{suite();}catch(AggregateException ex){failures.AddRange(ex.InnerExceptions);}
        if(failures.Count!=0)throw new AggregateException(failures);
        void Wait(Task t)=>t.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Hooks.Unpatch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(SaveLibrary),"RestoreReloadPoint")),HarmonyPatchType.Transpiler,Hooks.Id);
        foreach(var mode in new[]{"existing","empty","local-only","extensions","queued","conflict","restart","verification","other-profile",
            "late-existing","late-empty","late-next-room","lobby-host","lobby-vanilla","first-return","first-conflict","first-new-cloud","first-conflict-new-cloud",
            "first-retry","first-write-error","first-late-local","first-swapped-main","first-swapped-backup","first-no-original"})
        Test("cloud slot "+mode,root=>{
            var c=Scoped(root);var saves=SaveManager.Instance;
            bool first=mode.StartsWith("first-"), empty=mode is "empty" or "late-empty" or "first-no-original";
            var existing=!first && !empty && mode!="local-only";var remote=new MockCloud(existing);
            var local=Blank<GodotFileIo>();local.SaveDir=Path.GetDirectoryName(WorkingPath)!;
            var cloud=new CloudSaveStore(local,remote);var writer=new RunSaveManager(1,cloud,null!);
            AccessTools.Field(typeof(SaveManager),"_runSaveManager").SetValue(saves,writer);
            AccessTools.Field(typeof(SaveManager),"_saveStore").SetValue(saves,cloud);
            var path=WorkingPath;var backup=path+".backup";
            if(!empty){
                File.WriteAllBytes(path,Payload(90));File.WriteAllBytes(backup,Payload(89));
                File.SetLastWriteTimeUtc(path,CloudTime);File.SetLastWriteTimeUtc(backup,CloudTime.AddDays(-1));
            }
            void Pair(){
                if(empty)Check(!File.Exists(path) && !File.Exists(backup),"created local files");
                else Check(File.ReadAllBytes(path).SequenceEqual(Payload(90)) && File.ReadAllBytes(backup).SequenceEqual(Payload(89)) &&
                    File.GetLastWriteTimeUtc(path)==CloudTime && File.GetLastWriteTimeUtc(backup)==CloudTime.AddDays(-1),"original pair or timestamps lost");
            }
            endingFault="";saveGate=null;SaveLibrary.FinishReload(false);SaveLibrary.Failed(null!);
            foreach(var name in new[]{"_ended","_ending"})AccessTools.Field(typeof(SaveLibrary),name).SetValue(null,false);
            var initial=Save(c);var entry=c.Commit(initial with{Id=Guid.NewGuid().ToString("N"),Revision="",Owner=Settings.PlayerId},Payload(1));
            AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[entry]);
            RunStorage.AcquireLanSlot(RunStorage.Lease.Inspect());var host=GameBuild.Host();
            void Active(bool value){
                AccessTools.PropertySetter(typeof(LanSession),"HostedService").Invoke(null,[value?host:null]);
                AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[value]);
            }
            Active(true);var run=SaveLibrary.Decode(Payload(2));
            LanSession.BindHost(host,(int)AccessTools.Field(typeof(LanSession),"_generation").GetValue(null)!);
            void Service(NetHostGameService service)=>AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(RunManager.Instance,[service]);
            Service(host);endingRun=run;
            AccessTools.PropertySetter(typeof(RunManager),"IsAbandoned").Invoke(RunManager.Instance,[false]);
            AccessTools.PropertySetter(typeof(RunManager),"ShouldSave").Invoke(RunManager.Instance,[true]);
            if(mode=="existing"){
                Wait(saves.SaveRun(null,false));
            }else Wait(writer.SaveRun(run,true));
            var bytes=c.ReadPayload(SaveLibrary.ActiveEntry!);
            Check(File.ReadAllBytes(path).SequenceEqual(bytes) && SaveLibrary.Decode(bytes).SaveTime==2,"missed local save");
            void FromLobby(NetHostGameService service){
                AccessTools.Field(typeof(NetHostGameService),"_netHost").SetValue(service,new ENetHost(service));
                var lobby=new LoadRunLobby(service,GameBuild.ReloadListener(_=>{}),run);
                var manager=RunManager.Instance;ClearEnding(manager);
                int n=run.NumReloads;
                Wait(manager.SetUpSavedMultiplayer(RunState.FromSerializable(run),lobby));
                Check(run.NumReloads==n+1 && SaveLibrary.Decode(File.ReadAllBytes(path)).NumReloads==n+1,"missed lobby count");
                lobby.CleanUp(false);ClearEnding(manager);
            }
            if(mode=="lobby-host"){
                var old=GameBuild.Host();EndingDeletion.Remember(old);Service(old);
                FromLobby(host);Service(host);
            }else if(mode=="extensions"){
                string meta=Encoding.UTF8.GetString(bytes).TrimEnd().TrimEnd('}')+",\"lan_extension\":1}";
                Task? late=null;var release=new TaskCompletionSource();
                async Task Delayed(){await release.Task;await cloud.WriteFileAsync(path,meta);}
                var sync=new RunSaveManager(1,cloud,null!,true);
                sync.Saved+=()=>{cloud.WriteFile(path,meta);Wait(cloud.WriteFileAsync(path,meta+" "));late=Delayed();};
                Wait(sync.SaveRun(run,true));
                Check(c.ReadPayload(SaveLibrary.ActiveEntry!).SequenceEqual(Encoding.UTF8.GetBytes(meta+" ")) &&
                    File.ReadAllText(backup)==meta,"extension bytes lost");
                Active(false);Wait(RunStorage.ReleaseLanSlot());release.SetResult();Fails<IOException>(()=>Wait(late!));
            }else if(mode=="queued"){
                var gate=new TaskCompletionSource();var pending=AccessTools.PropertySetter(typeof(SaveManager),"CurrentRunSaveTask");
                pending.Invoke(saves,[gate.Task]);var queued=saves.IncrementNumReloads(run,NetGameType.Host,true);
                Check(!queued.IsCompleted,"missing queued writer");Active(false);pending.Invoke(saves,[null]);Wait(RunStorage.ReleaseLanSlot());
                gate.SetResult();Fails<IOException>(()=>Wait(queued));
            }else if(mode=="verification"){
                Fails<IOException>(()=>cloud.WriteFile(path,unknown));Fails<IOException>(()=>Wait(cloud.WriteFileAsync(backup,unknown)));
                Fails<IOException>(()=>Wait(new RunSaveManager(1,new CloudSaveStore(remote,remote),null!).SaveRun(run,true)));
                endingFault="other-profile";Fails<IOException>(()=>Wait(writer.SaveRun(run,true)));endingFault="";
                Check(File.ReadAllBytes(path).SequenceEqual(bytes),"unverified store wrote bytes");
            }else if(mode=="other-profile"){
                var dir=Directory.CreateDirectory(Path.Combine(root.RootPath,"second","saves")).FullName;
                otherCloudPath=Path.Combine(dir,Path.GetFileName(path));var second=Blank<GodotFileIo>();second.SaveDir=dir;
                var other=new CloudSaveStore(second,remote);var independent=new RunSaveManager(2,other,null!);
                Wait(independent.SaveRun(SaveLibrary.Decode(Payload(8)),true));
                Check(remote.Files[otherCloudPath].SequenceEqual(File.ReadAllBytes(otherCloudPath)) && SaveLibrary.Decode(remote.Files[otherCloudPath]).SaveTime==8 &&
                    remote.Calls.SequenceEqual(["write "+otherCloudPath,"time "+otherCloudPath]),"other profile suppressed");
                endingFault="vanilla";independent.DeleteCurrentMultiplayerRun();endingFault="";
                Check(remote.Calls.Skip(2).SequenceEqual(["delete "+otherCloudPath,"delete "+otherCloudPath+".backup"]) && !File.Exists(otherCloudPath),"other profile delete suppressed");
                remote.Calls.Clear();otherCloudPath=null;
            }else if(mode=="existing"){
                SaveLibrary.HoldForReload(SaveLibrary.ActiveEntry!);Wait(SaveLibrary.RestoreReloadPoint(bytes));
                Wait(saves.IncrementNumReloads(run,NetGameType.Host,true));SaveLibrary.RequireReloadCount(run,run.NumReloads-1);
                Wait(SaveLibrary.PublishReload(default,()=>{}));
                Check(SaveLibrary.Decode(File.ReadAllBytes(path)).NumReloads==run.NumReloads,"lost SL count");
            }
            Active(false);
            if(first){
                remote.Dispose();
                FirstCloudStartup(root,mode,local,remote,bytes,Pair);
                return;
            }
            if(mode is "conflict" or "restart"){
                if(mode=="conflict"){File.WriteAllBytes(backup,unknown);Wait(RunStorage.ReleaseLanSlot());}
                AccessTools.Field(typeof(RunStorage),"_slot").SetValue(null,null);
                var before=Tree(local.SaveDir);var journal=File.ReadAllBytes(LeaseFile);
                cloud=new CloudSaveStore(local,remote);Wait(cloud.SyncCloudToLocal(path));Wait(cloud.OverwriteCloudWithLocal(path));
                cloud.DeleteFile(path);cloud.ForgetFile(path);cloud.RenameFile(backup,path);
                Check(remote.Calls.SequenceEqual(["exists "+path]),"protected startup did more than check for existing remote");
                remote.Calls.Clear();
                Check(before.SequenceEqual(Tree(local.SaveDir)) && File.ReadAllBytes(LeaseFile).SequenceEqual(journal),"startup touched leased pair");
                if(mode=="conflict"){
                    var kept=RunStorage.Lease.PreserveConflictAndRestore(Path.Combine(root.RootPath,"kept"));
                    Check(File.ReadAllBytes(Path.Combine(kept,Path.GetFileName(path))).SequenceEqual(bytes) &&
                        File.ReadAllBytes(Path.Combine(kept,Path.GetFileName(backup))).SequenceEqual(unknown) &&
                        File.ReadAllBytes(Path.Combine(kept,"lease.json")).SequenceEqual(journal),"conflict copy");
                }else RunStorage.Lease.Restore();
            }else Wait(RunStorage.ReleaseLanSlot());
            Pair();remote.Dispose();Check(!RunStorage.Lease.Exists,"unreleased slot");
            if(mode=="lobby-vanilla"){
                FromLobby(GameBuild.Host());
                Check(remote.Calls.SequenceEqual(["write "+path,"time "+path]) && remote.Files[path].SequenceEqual(File.ReadAllBytes(path)),"vanilla lobby suppressed");
                return;
            }
            if(mode.StartsWith("late-")){
                Check(!QueuedLanSave.PendingSave && NativeContext.Value==null && EndingDeletion.Known(host),"missing late host setup");
                if(mode=="late-next-room"){
                    RunStorage.AcquireLanSlot(RunStorage.Lease.Inspect());Active(true);
                    LanSession.BindHost(GameBuild.Host(),(int)AccessTools.Field(typeof(LanSession),"_generation").GetValue(null)!);
                }
                int count=run.NumReloads;
                Wait(saves.SaveRun(null,false));Wait(saves.IncrementNumReloads(run,NetGameType.Host,true));
                Fails<IOException>(()=>Wait(writer.SaveRun(run,true)));
                Check(run.NumReloads==count && saves.CurrentRunSaveTask==null,"late callbacks ran");
                Pair();remote.Dispose();
                if(mode=="late-next-room"){Active(false);Wait(RunStorage.ReleaseLanSlot());}
            }
            Service(GameBuild.Host()); // genuine non-LAN service, same profile and store
            cloud=new CloudSaveStore(local,remote);
            if(empty || mode=="local-only"){
                Wait(cloud.OverwriteCloudWithLocal(path));
                if(mode=="local-only")Check(remote.Files[path].SequenceEqual(Payload(90)) && remote.Calls.SequenceEqual(["write "+path,"time "+path]),"uploaded LAN residue");
                else remote.Originals();
                remote.Calls.Clear();
            }
            Wait(cloud.SyncCloudToLocal(path));Pair();
            Check(remote.Calls.SequenceEqual(empty?["exists "+path]:new[]{"exists "+path,"time "+path,"size "+path}),"startup sync "+string.Join(",",remote.Calls));
            Check(RunStorage.Lease.DeferredUpload()==null,"normal startup created pending");
            if(mode!="local-only")remote.Originals();
            remote.Calls.Clear();run.SaveTime=81;Wait(saves.SaveRun(null,false));
            Check(remote.Calls.SequenceEqual(["write "+path,"time "+path]) && remote.Files[path].SequenceEqual(File.ReadAllBytes(path)) &&
                SaveLibrary.Decode(remote.Files[path]).SaveTime==81,"non-LAN cloud save suppressed");
            remote.Calls.Clear();int previous=run.NumReloads;Wait(saves.IncrementNumReloads(run,NetGameType.Host,true));
            Check(remote.Calls.SequenceEqual(["write "+path,"time "+path]) && remote.Files[path].SequenceEqual(File.ReadAllBytes(path)) &&
                SaveLibrary.Decode(remote.Files[path]).NumReloads==previous+1,"non-LAN reload suppressed");
            endingFault="vanilla";writer.DeleteCurrentMultiplayerRun();
            Check(!remote.Files.ContainsKey(path) && !remote.Files.ContainsKey(backup) && !File.Exists(path) && !File.Exists(backup),"vanilla cloud deletion suppressed");
        });
    }
}
