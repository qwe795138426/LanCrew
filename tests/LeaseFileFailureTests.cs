using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using HarmonyLib;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    // Patch only this class's IO call sites, not System.IO globally. Real files,
    // readback, tickets, hashes, cloud guards and restoration still execute.
    static Action<string,string,string?>? leaseIoFault;
    static void LeaseIo(string operation,string path,string? destination=null)=>leaseIoFault?.Invoke(operation,path,destination);
    static void LeaseBytes(string path,byte[] bytes){
        using var stream=new FileStream(path,FileMode.Create,FileAccess.Write,FileShare.None);
        LeaseStream(stream,bytes);
    }
    static void LeaseStream(FileStream stream,ReadOnlySpan<byte> bytes){
        int half=bytes.Length/2;
        stream.Write(bytes[..half]);LeaseIo("write",stream.Name);stream.Write(bytes[half..]);
    }
    static void LeaseFlush(FileStream stream,bool disk){LeaseIo("flush",stream.Name);stream.Flush(disk);}
    static void LeaseMove(string from,string to){LeaseIo("move",from,to);File.Move(from,to);}
    static void LeaseReplace(string from,string to,bool replace){LeaseIo("move",from,to);File.Move(from,to,replace);}
    static void LeaseDelete(string path){LeaseIo("delete",path);File.Delete(path);}
    static bool LeaseVisible(string journal){
        try{LeaseIo("exists",journal);return File.Exists(journal);}
        catch(UnauthorizedAccessException){return false;} // File.Exists suppresses access failures
    }
    static IEnumerable<CodeInstruction> LeaseFileBoundaries(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is MethodInfo method){
                string? wrapper=method.DeclaringType==typeof(File)?method.Name switch{
                    "WriteAllBytes"=>nameof(LeaseBytes),"Move"=>method.GetParameters().Length==2?nameof(LeaseMove):nameof(LeaseReplace),
                    "Delete"=>nameof(LeaseDelete),"Exists"=>nameof(LeaseVisible),_=>null
                }:method.DeclaringType==typeof(FileStream) && method.Name=="Flush"?nameof(LeaseFlush):
                    method.Name=="Write" && method.GetParameters() is [{ParameterType:var type}] && type==typeof(ReadOnlySpan<byte>)?nameof(LeaseStream):null;
                if(wrapper!=null){op.opcode=OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),wrapper);}
            }
            yield return op;
        }
    }
    sealed class LeaseIoScope : IDisposable {
        readonly MethodInfo[] methods;
        public LeaseIoScope(){
            methods=new[]{"WriteRecord","RestoreFile","Install","PreserveConflictAndRestore","FinishUpload"}
                .Select(name=>AccessTools.Method(typeof(WorkingSaveLease),name))
                .Append(AccessTools.PropertyGetter(typeof(WorkingSaveLease),"Exists"))
                .Concat(new[]{typeof(WorkingSaveLease)}.Concat(typeof(WorkingSaveLease).GetNestedTypes(BindingFlags.NonPublic))
                    .SelectMany(type=>type.GetMethods(BindingFlags.Static|BindingFlags.Instance|BindingFlags.NonPublic))
                    .Where(method=>method.Name.Contains("<PreserveConflictAndRestore>g__Copy"))).Distinct().ToArray();
            foreach(var method in methods)Hooks.Patch(method,transpiler:new HarmonyMethod(typeof(Tests),nameof(LeaseFileBoundaries)));
        }
        public void Dispose(){
            leaseIoFault=null;
            foreach(var method in methods)Hooks.Unpatch(method,AccessTools.Method(typeof(Tests),nameof(LeaseFileBoundaries)));
        }
    }
    static string LeaseDigest(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));
    static void LeaseExact(string path,byte[] bytes)=>Check(File.ReadAllBytes(path).SequenceEqual(bytes),"lease IO bytes changed: "+Path.GetFileName(path));
    static void LeaseEvidence(string name,string stage,string root,IReadOnlyDictionary<string,byte[]>? remote=null){
        var files=Directory.GetFiles(root,"*",SearchOption.AllDirectories).Order().ToArray();
        Console.WriteLine($"LEASE-IO {name} {stage}: "+string.Join("; ",files.Select(p=>$"{Path.GetRelativePath(root,p)}={LeaseDigest(File.ReadAllBytes(p))}")));
        if(remote!=null)Console.WriteLine($"LEASE-CLOUD {name} {stage}: "+string.Join("; ",remote.OrderBy(p=>p.Key).Select(p=>$"{Path.GetFileName(p.Key)}={LeaseDigest(p.Value)}")));
        if(Environment.GetEnvironmentVariable("CREW_LEASE_EVIDENCE") is not {Length:>0} output)return;
        var target=Path.Combine(output,name,stage);
        foreach(var path in files){
            var copy=Path.Combine(target,Path.GetRelativePath(root,path));Directory.CreateDirectory(Path.GetDirectoryName(copy)!);File.Copy(path,copy,false);
        }
        if(remote!=null){
            Directory.CreateDirectory(Path.Combine(target,"mock-cloud"));
            foreach(var file in remote)File.WriteAllBytes(Path.Combine(target,"mock-cloud",Path.GetFileName(file.Key)),file.Value);
        }
    }
    static void LeaseFileFailureTests(){
        using var io=new LeaseIoScope();
        foreach(var fault in new[]{"write","flush","replace"})Test("lease IO acquisition "+fault,root=>{
            string main=Path.Combine(root.RootPath,"current_run_mp.save"),journal=Path.Combine(root.RootPath,"lease.json");
            File.WriteAllBytes(main,Payload(90));File.WriteAllBytes(main+".backup",Payload(89));
            var lease=new WorkingSaveLease(journal,main);int hits=0;
            leaseIoFault=(op,path,to)=>{
                if(path.StartsWith(journal+".") && (fault==op || fault=="replace" && op=="move" && to==journal)){
                    hits++;throw new IOException("injected "+fault+" (no real full disk)");
                }
            };
            try{Fails<IOException>(()=>lease.Acquire(lease.Inspect()));}finally{leaseIoFault=null;}
            Check(hits==1 && !lease.Exists && !Directory.GetFiles(root.RootPath,"*.tmp").Any(),"acquisition failure not atomic");
            LeaseExact(main,Payload(90));LeaseExact(main+".backup",Payload(89));
            LeaseEvidence("acquire-"+fault,"failed",root.RootPath);
            lease=new(journal,main);lease.Acquire(lease.Inspect());lease.Restore();
            LeaseExact(main,Payload(90));LeaseExact(main+".backup",Payload(89));Check(!lease.Exists,"acquisition retry failed");
        });
        Test("lease IO occupied original blocks acquisition and retries",root=>{
            string main=Path.Combine(root.RootPath,"current_run_mp.save"),journal=Path.Combine(root.RootPath,"lease.json");
            File.WriteAllBytes(main,Payload(90));File.WriteAllBytes(main+".backup",Payload(89));
            var lease=new WorkingSaveLease(journal,main);var approved=lease.Inspect();
            using(var occupied=new FileStream(main,FileMode.Open,FileAccess.Read,FileShare.None))Fails<IOException>(()=>lease.Acquire(approved));
            Check(!lease.Exists,"occupied file allowed acquisition");LeaseExact(main,Payload(90));LeaseExact(main+".backup",Payload(89));
            lease.Acquire(approved);lease.Restore();Check(!lease.Exists,"occupied-file retry failed");
        });
        foreach(var fault in new[]{"journal-write","journal-replace","main-write","backup-write","backup-install","rollback","conflict-copy"})
        Test("lease IO restore and external retry "+fault,root=>{
            string main=Path.Combine(root.RootPath,"current_run_mp.save"),backup=main+".backup",journal=Path.Combine(root.RootPath,"lease.json");
            File.WriteAllBytes(main,Payload(90));File.WriteAllBytes(backup,Payload(89));
            var lease=new WorkingSaveLease(journal,main);lease.Acquire(lease.Inspect());lease.DeferUpload();
            var pending=File.ReadAllBytes(journal+".cloud-pending");var ticket=lease.BeginWrite();
            File.WriteAllBytes(main,Payload(2));File.WriteAllBytes(backup,Payload(90));lease.ObserveHash(ticket,ticket.Current,LeaseDigest(Payload(2)));
            var saved=File.ReadAllBytes(journal);int hits=0;
            if(fault=="conflict-copy")File.WriteAllBytes(backup,unknown);
            leaseIoFault=(op,path,to)=>{
                bool fail=fault switch{
                    "journal-write"=>op=="write" && path.StartsWith(journal+"."),
                    "journal-replace"=>op=="move" && to==journal,
                    "main-write"=>op=="write" && path.StartsWith(main+".lan-restore-"),
                    "backup-write"=>op=="write" && path.StartsWith(backup+".lan-restore-"),
                    "backup-install"=>op=="move" && to==backup && path.Contains(".lan-restore-") && !path.EndsWith(".previous"),
                    "rollback"=>op=="move" && to==backup && path.Contains(".lan-restore-"),
                    "conflict-copy"=>op=="write" && Path.GetFileName(path)=="current_run_mp.save.backup",
                    _=>false
                };
                if(fail){hits++;throw new IOException("injected "+fault);}
            };
            try{
                Fails<IOException>(()=>{if(fault=="conflict-copy")lease.PreserveConflictAndRestore(Path.Combine(root.RootPath,"kept"));else lease.Restore();});
            }finally{leaseIoFault=null;}
            Check(hits==(fault=="rollback"?2:1) && lease.Exists,"failed recovery discarded journal or missed injection");
            using(var record=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(journal))){
                Check(record.RootElement.GetProperty("Original").GetBytesFromBase64().SequenceEqual(Payload(90)) &&
                    record.RootElement.GetProperty("Backup").GetBytesFromBase64().SequenceEqual(Payload(89)),"originals missing from journal");
            }
            LeaseExact(journal+".cloud-pending",pending);
            if(fault.StartsWith("journal") || fault=="conflict-copy")LeaseExact(journal,saved);
            if(fault=="rollback"){
                Check(!File.Exists(backup),"rollback should have failed with claimed file retained");
                LeaseExact(Directory.GetFiles(root.RootPath,"*.previous").Single(),Payload(90));
                Fails<IOException>(()=>new WorkingSaveLease(journal,main).Restore()); // cannot authorize unexplained absence
            }
            LeaseEvidence("restore-"+fault,"failed",root.RootPath);
            // A second failed recovery must retain the new external writer and the
            // original pending pair. Explicit conflict recovery copies both first.
            File.WriteAllBytes(backup,unknown);var before=File.ReadAllBytes(journal);
            lease=new(journal,main);Fails<IOException>(lease.Restore);
            LeaseExact(backup,unknown);LeaseExact(journal,before);LeaseExact(journal+".cloud-pending",pending);
            var kept=lease.PreserveConflictAndRestore(Path.Combine(root.RootPath,"kept-retry"));
            LeaseExact(Path.Combine(kept,"current_run_mp.save.backup"),unknown);LeaseExact(Path.Combine(kept,"lease.json"),before);
            LeaseExact(main,Payload(90));LeaseExact(backup,Payload(89));LeaseExact(journal+".cloud-pending",pending);
            Check(!lease.Exists,"explicit retry left lease");
            LeaseEvidence("restore-"+fault,"recovered",root.RootPath);
        });
        Test("lease IO consecutive main and backup restoration failures resume",root=>{
            string main=Path.Combine(root.RootPath,"current_run_mp.save"),journal=Path.Combine(root.RootPath,"lease.json");
            File.WriteAllBytes(main,Payload(90));File.WriteAllBytes(main+".backup",Payload(89));
            var lease=new WorkingSaveLease(journal,main);lease.Acquire(lease.Inspect());var ticket=lease.BeginWrite();
            File.WriteAllBytes(main,Payload(2));File.WriteAllBytes(main+".backup",Payload(90));lease.ObserveHash(ticket,ticket.Current,LeaseDigest(Payload(2)));
            foreach(var file in new[]{main,main+".backup"}){
                int hits=0;leaseIoFault=(op,path,to)=>{if(op=="write" && path.StartsWith(file+".lan-restore-")){hits++;throw new IOException("injected repeated full-disk write");}};
                try{Fails<IOException>(()=>new WorkingSaveLease(journal,main).Restore());}finally{leaseIoFault=null;}
                Check(hits==1 && lease.Exists,"missed repeated restore failure");
            }
            new WorkingSaveLease(journal,main).Restore();LeaseExact(main,Payload(90));LeaseExact(main+".backup",Payload(89));Check(!lease.Exists,"fresh lease retry failed");
        });
    }
    static void PendingPair(string path,WorkingSaveLease.Pair expected){
        var bytes=File.ReadAllBytes(path);
        Check(System.Text.Json.JsonSerializer.Deserialize<WorkingSaveLease.Pair>(bytes)==expected,"pending is not the exact original pair");
    }
    static void CloudJournalFailureTests(){
        using var io=new LeaseIoScope();
        var failures=new List<Exception>();
        foreach(var mode in new[]{"return-write","return-replace","return-external","restart-write","restart-replace","restart-new-cloud","restart-probe-write","restart-probe-replace","finish-delete",
            "finish-reborrow","finish-ambiguous","finish-existing","finish-state-fail","finish-legacy","finish-away","finish-swapped-fault","finish-borrowed-probe"}){
            try{Test("cloud pending IO "+mode,root=>{
                Scoped(root);AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
                AccessTools.Field(typeof(RunStorage),"_slot").SetValue(null,null);
                var path=WorkingPath;var backup=path+".backup";var journal=LeaseFile;var pending=journal+".cloud-pending";
                File.WriteAllBytes(path,Payload(90));File.WriteAllBytes(backup,Payload(89));
                File.SetLastWriteTimeUtc(path,CloudTime);File.SetLastWriteTimeUtc(backup,CloudTime.AddDays(-1));
                var lease=new WorkingSaveLease(journal,path);lease.Acquire(lease.Inspect());var ticket=lease.BeginWrite();
                File.WriteAllBytes(path,Payload(2));File.WriteAllBytes(backup,Payload(90));lease.ObserveHash(ticket,ticket.Current,LeaseDigest(Payload(2)));
                var local=Blank<GodotFileIo>();local.SaveDir=Path.GetDirectoryName(path)!;var remote=new MockCloud(false);
                var cloud=new CloudSaveStore(local,remote);int hits=0;
                void Wait(Task task)=>task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                leaseIoFault=(op,file,to)=>{
                    if(!mode.StartsWith("finish-") && (
                        mode.EndsWith("replace")?op=="move" && to==pending:op=="write" && file.StartsWith(pending+"."))){
                        hits++;throw new IOException("injected pending "+mode);
                    }
                };
                try{
                    // Account-wide upload has already submitted another file. Native
                    // startup will therefore select download on its next invocation.
                    var profile=Path.Combine(local.SaveDir,"profile.save");File.WriteAllBytes(profile,Payload(10));
                    Wait(cloud.OverwriteCloudWithLocal(profile));Wait(cloud.OverwriteCloudWithLocal(path));
                    var manager=Blank<SaveManager>();AccessTools.Field(typeof(SaveManager),"_saveStore").SetValue(manager,cloud);
                    Check(!manager.ShouldOverwriteCloudWithLocal(),"not in native next-startup download branch");
                    if(!mode.StartsWith("finish-"))Check(hits==1 && !File.Exists(pending),"pending write injection missed");
                    LeaseEvidence("cloud-"+mode,"initial",root.RootPath,remote.Files);
                    if(mode.StartsWith("return")){
                        bool stopped=false;try{new WorkingSaveLease(journal,path).Restore();}catch(IOException){stopped=true;}
                        LeaseEvidence("cloud-"+mode,"return-failed",root.RootPath,remote.Files);
                        Check(stopped && hits==2 && File.Exists(journal),"failed pending publication allowed return to discard the only recovery journal");
                    }
                    leaseIoFault=null;
                    cloud=new CloudSaveStore(local,remote); // next startup: fresh store and journal reader
                    if(mode.StartsWith("restart-probe-")){
                        ColdLeaseMemory();remote.Files[path]=Payload(80);remote.Calls.Clear();
                        Wait(cloud.OverwriteCloudWithLocal(path));
                        Check(!remote.Calls.Any(c=>c.EndsWith(path)),"durable lease intent bypassed authority gate: "+mode);
                        PendingPair(pending,ticket.Current);new WorkingSaveLease(journal,path).Restore();
                        Wait(cloud.SyncCloudToLocal(path));
                        Check(remote.Calls.Contains("exists "+path) && remote.Files[path].SequenceEqual(Payload(80)),"missing guarded cloud observation");
                        remote.Files.Remove(path);ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                        Wait(cloud.SyncCloudToLocal(path));Wait(cloud.SyncCloudToLocal(path));
                        Check(!remote.Files.ContainsKey(path) && !remote.Calls.Contains("write "+path),"lease intent revived remote deletion");
                        LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));PendingPair(pending,ticket.Current);
                        return;
                    }
                    if(mode=="restart-new-cloud"){remote.Files[path]=Payload(80);remote.Time=CloudTime.AddDays(2);}
                    bool startupIntent=true;
                    if(mode.StartsWith("restart")){
                        // Discard volatile retry memory, as a process restart would.
                        // Optional reflection keeps this exact test compilable on 0.8.10.
                        ColdLeaseMemory();
                        Wait(cloud.SyncCloudToLocal(path));
                        startupIntent=File.Exists(pending);
                        if(startupIntent)PendingPair(pending,ticket.Current);
                    }
                    if(mode=="return-external"){
                        File.WriteAllBytes(backup,unknown);var saved=File.ReadAllBytes(journal);
                        Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                        LeaseExact(backup,unknown);LeaseExact(journal,saved);
                        var kept=new WorkingSaveLease(journal,path).PreserveConflictAndRestore(Path.Combine(root.RootPath,"kept"));
                        LeaseExact(Path.Combine(kept,"current_run_mp.save.backup"),unknown);LeaseExact(Path.Combine(kept,"lease.json"),saved);
                    }
                    new WorkingSaveLease(journal,path).Restore();
                    if(mode is "finish-away" or "finish-swapped-fault" or "finish-borrowed-probe"){
                        var pair=File.ReadAllBytes(pending);
                        remote.Files[path]=Payload(80);remote.Calls.Clear();
                        if(mode=="finish-away"){
                            File.Move(path,path+".away");File.Move(backup,backup+".away");
                            Wait(cloud.SyncCloudToLocal(path));
                            Check(remote.Calls.Contains("exists "+path),"missing-pair probe not exercised");
                            File.Move(path+".away",path);File.Move(backup+".away",backup);
                        }else if(mode=="finish-swapped-fault"){
                            File.WriteAllBytes(backup,Payload(77));
                            leaseIoFault=(op,file,to)=>{if(op=="move" && to==pending){hits++;throw new IOException("blocked state write");}};
                            Wait(cloud.SyncCloudToLocal(path));leaseIoFault=null;
                            Check(hits==1 && !remote.Calls.Any(c=>c.EndsWith(path)),"backend reached before failed state write");
                            LeaseExact(pending,pair);LeaseExact(backup,Payload(77));
                            Wait(cloud.SyncCloudToLocal(path));
                            Check(remote.Calls.Contains("exists "+path),"swapped pair retry never probed");
                            File.WriteAllBytes(backup,Payload(89));
                        }else{
                            lease.Acquire(lease.Inspect());Wait(cloud.OverwriteCloudWithLocal(path));lease.Restore();
                            Check(!remote.Calls.Any(c=>c.EndsWith(path)),"borrowed old intent probed remote before protected resume");
                            Wait(cloud.SyncCloudToLocal(path));
                            Check(remote.Calls.Contains("exists "+path),"reborrowed pair not checked on return");
                        }
                        Check(remote.Files[path].SequenceEqual(Payload(80)),"overwrote external version");
                        remote.Files.Remove(path);ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                        Wait(cloud.SyncCloudToLocal(path));Wait(cloud.SyncCloudToLocal(path));
                        Check(!remote.Files.ContainsKey(path) && !remote.Calls.Contains("write "+path),"deleted remote resurrected after "+mode);
                        LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));PendingPair(pending,ticket.Current);
                        return;
                    }
                    if(mode=="finish-existing")remote.Files[path]=Payload(90);
                    if(mode=="finish-legacy")File.WriteAllBytes(pending,System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ticket.Current));
                    if(mode=="finish-ambiguous")remote.AfterUpload=()=>throw new IOException("lost acknowledgement after commit");
                    if(mode=="finish-state-fail")leaseIoFault=(op,file,to)=>{if(op=="move" && to==pending){hits++;throw new IOException("injected state replacement failure");}};
                    if(mode is "finish-delete" or "finish-reborrow" or "finish-existing")leaseIoFault=(op,file,to)=>{if(op=="delete" && file==pending){hits++;throw new IOException("injected pending delete");}};
                    endingFault="vanilla";Wait(cloud.SyncCloudToLocal(path));endingFault="";
                    LeaseEvidence("cloud-"+mode,"after-sync",root.RootPath,remote.Files);
                    Check(startupIntent,"download startup did not recreate failed pending intent from surviving lease (see after-sync files)");
                    LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));
                    if(mode.StartsWith("finish-") && mode!="finish-delete"){
                        remote.AfterUpload=null;leaseIoFault=null;
                        int Writes()=>remote.Calls.Count(c=>c=="write "+path);
                        if(mode=="finish-state-fail"){
                            Check(hits==1 && Writes()==0 && !remote.Files.ContainsKey(path),"submission without persisted verification state");
                            PendingPair(pending,ticket.Current);ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                            Wait(cloud.SyncCloudToLocal(path));Wait(cloud.SyncCloudToLocal(path));
                            Check(Writes()==1 && remote.Files[path].SequenceEqual(Payload(90)) && !File.Exists(pending),"unattempted retry failed");
                            return;
                        }
                        int expected=mode is "finish-existing" or "finish-legacy"?0:1;
                        if(mode!="finish-legacy"){
                            Check(Writes()==expected && remote.Files[path].SequenceEqual(Payload(90)),"first submission");
                            if(mode!="finish-ambiguous")Check(hits==1 && remote.Calls.Contains("read "+path),"missed post-verification delete failure");
                            PendingPair(pending,ticket.Current);
                            var saved=File.ReadAllBytes(pending);lease.Acquire(lease.Inspect());
                            Wait(cloud.SyncCloudToLocal(path));lease.Restore();LeaseExact(pending,saved);
                            remote.Files.Remove(path);
                        }
                        ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);endingFault="vanilla";
                        Wait(cloud.SyncCloudToLocal(path));Wait(cloud.SyncCloudToLocal(path));endingFault="";
                        LeaseEvidence("cloud-"+mode,"after-delete",root.RootPath,remote.Files);
                        Console.WriteLine($"{mode}: main writes={Writes()}, remote present={remote.Files.ContainsKey(path)}");
                        Check(!remote.Files.ContainsKey(path) && Writes()==expected,"stale pending resurrected deleted remote");
                        LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));PendingPair(pending,ticket.Current);
                    }else if(mode=="restart-new-cloud"){
                        PendingPair(pending,ticket.Current);
                        Check(remote.Files[path].SequenceEqual(Payload(80)) && !remote.Calls.Contains("write "+path),"new cloud overwritten");
                        ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                        remote.Files[path]=Payload(70);remote.Time=CloudTime.AddDays(3);Wait(cloud.SyncCloudToLocal(path));
                        LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));
                        PendingPair(pending,ticket.Current);
                        Check(remote.Files[path].SequenceEqual(Payload(70)) && !remote.Calls.Contains("write "+path),"second external cloud overwritten");
                    }else{
                        Check(remote.Files[path].SequenceEqual(Payload(90)) && remote.Calls.Count(c=>c=="write "+path)==1,"original upload lost or duplicated");
                        if(mode=="finish-delete"){
                            Check(hits==1 && File.Exists(pending),"pending deletion failure consumed retry");
                            leaseIoFault=null;remote.Files[path]=Payload(80);remote.Time=CloudTime.AddDays(2);Wait(cloud.SyncCloudToLocal(path));
                            LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));Check(File.Exists(pending),"external remote consumed pending");
                            remote.Files[path]=Payload(90);
                        }
                        Wait(cloud.SyncCloudToLocal(path));Check(!File.Exists(pending) && !File.Exists(journal),"pending not retired after verified retry");
                        Check(remote.Calls.Count(c=>c=="write "+path)==1,"retry reuploaded over remote");
                    }
                    LeaseEvidence("cloud-"+mode,"retry",root.RootPath,remote.Files);
                }finally{leaseIoFault=null;endingFault="";}
            });}catch(Exception ex){Console.WriteLine("FAIL cloud pending IO "+mode+": "+ex);failures.Add(ex);}
        }
        if(failures.Count!=0)throw new AggregateException("cloud pending IO failures",failures);
    }
}
