using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    // Clear all lease decision memory, not just the old pending retry set. Files
    // and mock remote survive; stores and lease readers are recreated by callers.
    static void ColdLeaseMemory(){
        foreach(var name in new[]{"PendingRetries","LocalReturns"}){
            var state=typeof(WorkingSaveLease).GetField(name,BindingFlags.Static|BindingFlags.NonPublic)?.GetValue(null);
            if(state is HashSet<string> set)set.Clear();
            if(state is Dictionary<string,Guid> ids)ids.Clear();
        }
    }
    static void OnlyUploadDecisionChanged(byte[] before,byte[] after){
        var expected=JsonNode.Parse(before)!.AsObject();expected["UploadPending"]=expected["OriginalHashes"]!.DeepClone();
        Check(JsonNode.DeepEquals(expected,JsonNode.Parse(after)),"first upload must persist only its validated lease decision");
    }
    static void LeaseOriginals(string journal){
        using var record=JsonDocument.Parse(File.ReadAllBytes(journal));
        Check(record.RootElement.GetProperty("Original").GetBytesFromBase64().SequenceEqual(Payload(90)) &&
            record.RootElement.GetProperty("Backup").GetBytesFromBase64().SequenceEqual(Payload(89)),"decision lost original pair");
    }
    static void CloudDecisionTests(){
        using var io=new LeaseIoScope();var failures=new List<Exception>();
        foreach(var mode in new[]{"ordinary-existing","ordinary-delete","ordinary-cold","intent-occupied","intent-metadata","intent-sidecar","intent-write","intent-flush","intent-replace",
            "durable-direct-restore","probe-failure","different-pending","damaged-decision"}){
            try{Test("cloud decision "+mode,root=>{
                Scoped(root);AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
                AccessTools.Field(typeof(RunStorage),"_slot").SetValue(null,null);ColdLeaseMemory();
                string path=WorkingPath,backup=path+".backup",journal=LeaseFile,pending=journal+".cloud-pending";
                File.WriteAllBytes(path,Payload(90));File.WriteAllBytes(backup,Payload(89));
                File.SetLastWriteTimeUtc(path,CloudTime);File.SetLastWriteTimeUtc(backup,CloudTime.AddDays(-1));
                var lease=new WorkingSaveLease(journal,path);lease.Acquire(lease.Inspect());var ticket=lease.BeginWrite();
                File.WriteAllBytes(path,Payload(2));File.WriteAllBytes(backup,Payload(90));lease.ObserveHash(ticket,ticket.Current,LeaseDigest(Payload(2)));
                var before=File.ReadAllBytes(journal);
                var local=Blank<GodotFileIo>();local.SaveDir=Path.GetDirectoryName(path)!;
                var remote=new MockCloud(mode.StartsWith("ordinary"));var cloud=new CloudSaveStore(local,remote);
                void Wait(Task task)=>task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                void Download(){endingFault="vanilla";try{Wait(cloud.SyncCloudToLocal(path));}finally{endingFault="";}}
                void NoUpload()=>Check(!remote.Calls.Any(c=>c.StartsWith("write ") && (c.EndsWith(path)||c.EndsWith(backup))),"download authorized an old local upload");
                try{
                    if(mode.StartsWith("ordinary")){
                        // No upload attempt, missing-file probe or injected error.
                        Download();LeaseExact(journal,before);LeaseExact(path,Payload(2));LeaseExact(backup,Payload(90));
                        bool unauthorized=File.Exists(pending);NoUpload();
                        LeaseEvidence("decision-"+mode,"borrowed",root.RootPath,remote.Files);
                        if(mode=="ordinary-cold"){
                            ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                            Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                            remote.Files.Remove(path);Download();Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                            LeaseExact(journal,before);LeaseExact(backup,Payload(90));LeaseOriginals(journal);NoUpload();
                            LeaseEvidence("decision-"+mode,"blocked",root.RootPath,remote.Files);
                            // Explicit recovery is allowed only after the independent
                            // journal/current-pair copies; it grants no upload intent.
                            var kept=new WorkingSaveLease(journal,path).PreserveConflictAndRestore(Path.Combine(root.RootPath,"kept"));
                            LeaseExact(Path.Combine(kept,"lease.json"),before);LeaseOriginals(Path.Combine(kept,"lease.json"));
                        }else new WorkingSaveLease(journal,path).Restore();
                        LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));unauthorized|=File.Exists(pending);
                        if(mode!="ordinary-existing")remote.Files.Remove(path); // another device deletes only the cloud main
                        ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);Download();Download();
                        LeaseEvidence("decision-"+mode,"after-sync",root.RootPath,remote.Files);NoUpload();
                        Check(!unauthorized,"ordinary download or return created pending");
                        Check(!File.Exists(pending) && !File.Exists(journal),"ordinary download left upload authorization");
                        if(mode=="ordinary-existing"){remote.Originals();LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));}
                        else Check(!remote.Files.ContainsKey(path),"deleted remote main was resurrected");
                    }else if(mode.StartsWith("intent-")){
                        int hits=0;leaseIoFault=(op,file,to)=>{
                            if(mode=="intent-replace"?op=="move" && to==journal:
                                op==mode[7..] && file.StartsWith(journal+".") && !file.StartsWith(pending)){
                                hits++;throw new IOException("injected first decision "+mode);
                            }
                        };
                        var profile=Path.Combine(local.SaveDir,"profile.save");File.WriteAllBytes(profile,Payload(10));
                        Wait(cloud.OverwriteCloudWithLocal(profile));
                        if(mode=="intent-sidecar"){
                            // The sidecar path cannot be read as a file. The protected
                            // main and the lease itself are valid throughout this test.
                            Directory.CreateDirectory(pending);
                            try{Wait(cloud.OverwriteCloudWithLocal(path));}
                            finally{Directory.Delete(pending);}
                            NoUpload();Check(!remote.Calls.Contains("exists "+path),"backend probed despite unreadable sidecar");
                            LeaseExact(journal,before);bool blocked=false;
                            try{new WorkingSaveLease(journal,path).Restore();}catch(IOException){blocked=true;}
                            Check(blocked && File.Exists(journal),"unreadable pending permitted plain return");
                            ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);Download();Download();
                            LeaseOriginals(journal);NoUpload();
                        }else if(mode=="intent-metadata"){
                            Check(remote.Files[profile].SequenceEqual(Payload(10)),"missing first profile upload");
                            leaseIoFault=(op,file,to)=>{
                                if(op=="exists" && file==journal){hits++;throw new UnauthorizedAccessException("injected lease metadata denial");}
                            };
                            Wait(cloud.OverwriteCloudWithLocal(path));leaseIoFault=null;
                            Check(hits>=1 && !remote.Calls.Contains("exists "+path),"metadata denial missed");
                            LeaseExact(journal,before);NoUpload();bool blocked=false;
                            try{new WorkingSaveLease(journal,path).Restore();}catch(IOException){blocked=true;}
                            LeaseEvidence("decision-"+mode,"same-process",root.RootPath,remote.Files);
                            ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);Download();Download();
                            LeaseEvidence("decision-"+mode,"cold",root.RootPath,remote.Files);
                            Check(blocked && File.Exists(journal),"unreadable metadata permitted plain return");
                        }else if(mode=="intent-occupied"){
                            using var busy=new FileStream(journal,FileMode.Open,FileAccess.Read,FileShare.None);
                            Wait(cloud.OverwriteCloudWithLocal(path));
                        }else{
                            Wait(cloud.OverwriteCloudWithLocal(path));Check(hits==1,"first decision fault missed");
                        }
                        Check(!File.Exists(pending) && (mode is "intent-metadata" or "intent-sidecar" or "intent-occupied" || remote.Calls.Contains("exists "+path)),"missing decision attempt");LeaseExact(journal,before);
                        Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                        leaseIoFault=null;ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                        Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore()); // before any startup sync
                        Check(new WorkingSaveLease(journal,path).HasConflict(),"no explicit recovery offered");
                        Download();Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                        LeaseExact(path,Payload(2));LeaseExact(backup,Payload(90));LeaseExact(journal,before);LeaseOriginals(journal);
                        Check(!File.Exists(pending),"unconfirmed decision became upload intent");NoUpload();
                        // Two external versions and a second recovery failure must not
                        // erase either remote, the external local backup or the originals.
                        File.WriteAllBytes(backup,unknown);
                        foreach(int version in new[]{80,70}){
                            remote.Files[path]=Payload(version);remote.Files[backup]=Payload(version-1);remote.Time=CloudTime.AddDays(version);
                            Download();Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                            LeaseExact(backup,unknown);LeaseExact(journal,before);LeaseOriginals(journal);NoUpload();
                            Check(remote.Files[path].SequenceEqual(Payload(version)) && remote.Files[backup].SequenceEqual(Payload(version-1)),"external version overwritten");
                            LeaseEvidence("decision-"+mode,"remote-"+version,root.RootPath,remote.Files);
                        }
                        var kept=new WorkingSaveLease(journal,path).PreserveConflictAndRestore(Path.Combine(root.RootPath,"kept"));
                        LeaseExact(Path.Combine(kept,"lease.json"),before);LeaseOriginals(Path.Combine(kept,"lease.json"));
                        LeaseExact(Path.Combine(kept,"current_run_mp.save.backup"),unknown);
                        LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));Check(!File.Exists(pending),"explicit backup invented upload intent");NoUpload();
                    }else{
                        int hits=0;
                        if(mode is "durable-direct-restore" or "damaged-decision")leaseIoFault=(op,file,to)=>{
                            if(op=="write" && file.StartsWith(pending+".")){hits++;throw new IOException("injected pending disk full");}
                        };
                        if(mode=="probe-failure")remote.RejectProbe=true;
                        Wait(cloud.OverwriteCloudWithLocal(path));remote.RejectProbe=false;
                        OnlyUploadDecisionChanged(before,File.ReadAllBytes(journal));LeaseOriginals(journal);
                        ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                        if(mode=="damaged-decision"){
                            Check(hits==1 && !File.Exists(pending),"pending failure missed");leaseIoFault=null;
                            var good=File.ReadAllBytes(journal);var altered=JsonNode.Parse(good)!;
                            altered["UploadPending"]=altered["Ticket"]!["Current"]!.DeepClone();
                            File.WriteAllText(journal,altered.ToJsonString());var bad=File.ReadAllBytes(journal);
                            Download();Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                            LeaseExact(journal,bad);LeaseExact(path,Payload(2));LeaseExact(backup,Payload(90));NoUpload();
                            Check(!File.Exists(pending),"live pair became pending");
                            LeaseEvidence("decision-"+mode,"blocked",root.RootPath,remote.Files);
                            File.WriteAllBytes(journal,good);
                        }
                        if(mode=="durable-direct-restore"){
                            Check(hits==1 && !File.Exists(pending),"pending failure missed");
                            Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                            Check(hits==2 && File.Exists(journal),"cold restore discarded unpublished intent");LeaseOriginals(journal);
                            leaseIoFault=null;
                        }
                        new WorkingSaveLease(journal,path).Restore();LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));
                        var pendingBytes=File.ReadAllBytes(pending);
                        if(mode=="different-pending"){
                            File.WriteAllBytes(path,Payload(81));File.WriteAllBytes(backup,Payload(78));
                            lease=new(journal,path);lease.Acquire(lease.Inspect());
                            Wait(cloud.OverwriteCloudWithLocal(path));ColdLeaseMemory();cloud=new CloudSaveStore(local,remote);
                            Download();Fails<IOException>(()=>new WorkingSaveLease(journal,path).Restore());
                            LeaseExact(path,Payload(81));LeaseExact(backup,Payload(78));LeaseExact(pending,pendingBytes);
                            Check(File.Exists(journal),"second original pair lost");NoUpload();
                        }else{
                            // Changed local bytes are not entitled to use the pending
                            // pair. Only the exact restored pair may fill a missing cloud.
                            File.WriteAllBytes(backup,unknown);Download();LeaseExact(backup,unknown);LeaseExact(pending,pendingBytes);NoUpload();
                            File.WriteAllBytes(backup,Payload(89));Download();Download();
                            Check(remote.Files[path].SequenceEqual(Payload(90)) && !remote.Files.ContainsKey(backup) &&
                                remote.Calls.Count(c=>c=="write "+path)==1 && !File.Exists(pending),"restricted deferred upload lost or duplicated");
                            LeaseExact(path,Payload(90));LeaseExact(backup,Payload(89));
                        }
                    }
                    LeaseEvidence("decision-"+mode,"final",root.RootPath,remote.Files);
                }finally{leaseIoFault=null;endingFault="";ColdLeaseMemory();}
            });}catch(Exception ex){Console.WriteLine("FAIL cloud decision "+mode+": "+ex);failures.Add(ex);}
        }
        if(failures.Count!=0)throw new AggregateException("cloud decision failures",failures);
    }
}
