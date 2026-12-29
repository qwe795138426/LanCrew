using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Transport.ENet;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static Task? slReviewWork;
    static Func<Task>? slOnRelease;
    static bool slThrowFailed;
    static int slFailureThrows;
    static bool slExpireVerify;
    static void SlExpireVerification(){
        if(slExpireVerify)AccessTools.Field(SlAttempt!.GetType(),"Deadline").SetValue(SlAttempt,slNow-1);
    }
    // Model/title lookup is an engine boundary; act/floor must match native serialized fields.
    static bool SlSummary(SerializableRun run,ref RunEntry __result){
        LanSummary(run,ref __result);
        __result=__result with{Act=run.CurrentActIndex+1,Floor=run.VisitedMapCoords.Count};return false;
    }
    static RunSaveManager SlWriter=>(RunSaveManager)AccessTools.Field(typeof(SaveManager),"_runSaveManager").GetValue(SaveManager.Instance)!;
    static RunEntry SlRecoveryCopy(RunCatalog c,VerifiedSave point){
        var vault=Vault(c);var copy=vault.List().Single(e=>e.Name=="SL 恢复点");
        Check(Invoke<bool>("Favorite",vault,copy) && vault.ReadPayload(copy).SequenceEqual(point.Bytes),"independent favorite/raw payload missing");
        return copy;
    }
    static void SlReadRecovery(RunCatalog c,VerifiedSave point){
        var copy=SlRecoveryCopy(c,point);
        // The same restore action used by the backup browser creates another branch, not a slot write.
        var working=Tree(Path.GetDirectoryName(WorkingPath)!);
        var restored=Invoke<RunEntry>("Restore",c,copy,Settings.PlayerId);
        var target=SaveLibrary.ValidateTarget(restored);
        Check(restored.Id!=point.Entry.Id && target.Bytes.SequenceEqual(point.Bytes) &&
            SaveLibrary.Decode(target.Bytes).Players.All(p=>p.CurrentHp>0) && Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(working),"backup browser recovery is not resumable or changed native pair");
        Console.WriteLine("INDEPENDENT-RECOVERY favorite=true restore=backup-browser-action target=production-ValidateTarget raw-payload-exact=true playabilityChecked=true no-slot-write=true");
    }
    static void SlReviewTests(){
        SlRecoveryLogTests();
        Test("SL independent recovery copy failure stops before commit and preserves source",c=>{
            slFault="ok";var point=SlSetup(c);File.WriteAllText(Path.Combine(c.RootPath,"crew-backups"),"blocked backup directory");
            var before=Tree(Path.Combine(c.RootPath,point.Entry.Id));var working=Tree(Path.GetDirectoryName(WorkingPath)!);
            SlPump(()=>QuickReload.StartApproved("",point));
            Check(slLoads==0 && slPublished==0 && slReturned==0 && !QuickReload.CanRetry && !slPackets.Any(x=>x.Frame.Operation=="commit") &&
                Tree(Path.Combine(c.RootPath,point.Entry.Id)).SequenceEqual(before) && Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(working),"unbacked commit or changed source after recovery-copy failure");
        });
        foreach(var edit in new[]{"none","rename","summary","unknown-field"})
        Test("SL finished withheld: full published manifest comparison: "+edit,c=>{
            slFault="drop-finished";var point=SlSetup(c);
            byte[]? manifest=null;string[]? working=null;RunEntry? published=null;
            slOnRelease=()=>{
                published=SlField("Published") as RunEntry ?? throw new Exception("publication missing");
                Check((string)SlField("Awaiting")! == "finished","not waiting for final receipt after publication");
                if(edit=="rename"){
                    var renamed=c.Rename(published.Id,"已完成的改名");
                    Check(renamed.Revision==published.Revision && renamed.Name!=published.Name,"rename fixture advanced revision or did not rename");
                }
                if(edit is "summary" or "unknown-field"){
                    var path=Manifest(c,published);
                    var json=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(path))!;
                    if(edit=="summary")json["Slots"]![0]!["Gold"]=777;
                    else json["FutureMetadata"]="keep this same-revision edit";
                    File.WriteAllText(path,json.ToJsonString(new(){WriteIndented=true}));
                }
                manifest=File.ReadAllBytes(Manifest(c,published));working=Tree(Path.GetDirectoryName(WorkingPath)!);
                return Task.CompletedTask;
            };
            SlPump(()=>QuickReload.StartApproved("",point));
            Check(slPublished==1 && slReturned==1 && !QuickReload.CanRetry && slRetryPrompts==0 && !RunStateTrust.Trusted,"final timeout skipped exit or offered retry");
            if(edit=="none"){
                Check(slRestored==1,"unchanged publication did not restore");SlCheckRecovery(point);
            }else{
                Check(slRestored==0 && File.ReadAllBytes(Manifest(c,published!)).SequenceEqual(manifest!) &&
                    Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(working!),"SL overwrote changed manifest or working pair");
                if(edit=="rename")Check(c.Read(published!.Id).Name=="已完成的改名","completed rename lost");
            }
            SlReadRecovery(c,point);
            Console.WriteLine($"FINAL-MANIFEST edit={edit} sameRevision=true manifestAndWorkingPairUnchanged={edit!="none"} realRestore={slRestored} independentOriginalRecoverable=true return=1 retry=false");
        });
        Test("SL finished withheld: four native same-floor saves prune original, independent recovery survives",c=>{
            slFault="drop-finished";var point=SlSetup(c);
            byte[]? headManifest=null;string[]? working=null;RunEntry? head=null;
            slOnRelease=async ()=>{
                Check(SlField("Published") is RunEntry && (string)SlField("Awaiting")! == "finished","writes not inside final receipt barrier");
                SlRecoveryCopy(c,point);
                for(int i=0;i<4;i++){
                    slLive.SaveTime++;
                    await SlWriter.SaveRun(slLive,true);
                    var next=SaveLibrary.ActiveEntry!;
                    Check(next.Act==point.Entry.Act && next.Floor==point.Entry.Floor && !RunStorage.Slot!.HasConflict() && File.ReadAllBytes(WorkingPath).SequenceEqual(c.ReadPayload(next)),"native save changed floor or bypassed lease/readback");
                    Console.WriteLine($"FINAL-WAIT nativeSave={i+1} sameFloorChecked=true revisionChanged=true rawReadbackMatchesArchive={File.ReadAllBytes(WorkingPath).SequenceEqual(c.ReadPayload(next))}");
                }
                Check(!File.Exists(FileAt(c,point.Entry,"native-run.save")),"test did not actually prune the original revision");
                head=SaveLibrary.ActiveEntry!;headManifest=File.ReadAllBytes(Manifest(c,head));working=Tree(Path.GetDirectoryName(WorkingPath)!);
            };
            SlPump(async ()=>{await QuickReload.StartApproved("",point);if(slReviewWork!=null)await slReviewWork;});
            Check(slPublished==1 && slRestored==0 && slReturned==1 && !QuickReload.CanRetry && slRetryPrompts==0,"final timeout failed closed");
            Check(head!=null && RunCatalog.SameRevision(c.Read(head.Id),head) && File.ReadAllBytes(Manifest(c,head)).SequenceEqual(headManifest!) &&
                Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(working!),"recovery overwrote newer manifest or native pair");
            Check(RunStateTrust.Keys.Contains(RunStorage.Key(slLive)) && Vault(c).List().Any(e=>e.Name=="自动 · SL 中止"),"production failure marker/backup absent");
            SlReadRecovery(c,point);
            Console.WriteLine("FINAL-WAIT timeout: originalRevisionPruned=true newerHeadAndWorkingPairUnchanged=true realRestore=0 return=1 retry=false production-marker-and-desync-backup=true");
        });
        foreach(var conflict in new[]{"none","main","backup"})
        Test("SL published failed-send exception does not skip recovery/exit: "+conflict,c=>{
            slFault="drop-finished";var point=SlSetup(c);string[]? working=null;byte[]? manifest=null;
            slThrowFailed=true;
            slOnRelease=()=>{
                Check(SlField("Published") is RunEntry,"send fault before publication");
                if(conflict!="none")File.WriteAllBytes(WorkingPath+(conflict=="backup"?".backup":""),unknown);
                working=Tree(Path.GetDirectoryName(WorkingPath)!);manifest=File.ReadAllBytes(Manifest(c,point.Entry));
                return Task.CompletedTask;
            };
            SlPump(()=>QuickReload.StartApproved("",point));
            Check(slFailureThrows==4 && slPackets.Count(x=>x.Target==3&&x.Frame.Operation=="failed")==1,"failed-send exception suppressed later recipient");
            Check(slPublished==1 && slReturned==1 && !QuickReload.CanRetry && slRetryPrompts==0 && !RunStateTrust.Trusted,"failed notification skipped exit or allowed retry");
            if(conflict=="none"){Check(slRestored==1,"send failure skipped native restore");SlCheckRecovery(point);}
            else{
                Check(slRestored==0 && Tree(Path.GetDirectoryName(WorkingPath)!).SequenceEqual(working!) &&
                    File.ReadAllBytes(Manifest(c,point.Entry)).SequenceEqual(manifest!),"send error bypassed conflicting slot/current manifest");
                SlReadRecovery(c,point);
            }
            Console.WriteLine($"FAILED-SEND published=true throws=1 remainingPeerAttempted=true slot={conflict} realRestore={slRestored} return={slReturned} retry=false");
        });
        foreach(var phase in new[]{"prepare","receive"})foreach(bool missing in new[]{false,true})
        Test($"SL real client {phase} timeout reaches not-yet-timed-out host; rollback missing={missing}",c=>{
            slFault="client-timeout-"+phase+(missing?"-missing-rollback":"");var point=SlSetup(c);
            SlPump(()=>QuickReload.StartApproved("",point));
            Check(!slPackets.Any(x=>x.Frame.Operation=="commit") && slLoads==0 && slReturned==0,"precommit client timeout committed/left world");
            Check(QuickReload.CanRetry==!missing && slRetryPrompts==(missing?0:1),"client timeout lost classification or ignored missing rollback");
            Check(RunCatalog.SameRevision(c.Read(point.Entry.Id),point.Entry) && c.ReadPayload(point.Entry).SequenceEqual(point.Bytes),"precommit timeout changed source");
            if(!missing){
                slFault="ok";slRetryPoint=point;slRetried=null;slRetryRequests=0;
                SlPump(()=>{QuickReload.Retry();return slRetried??Task.CompletedTask;});QuickReload.Retry();
                Check(slRetryRequests==1 && QuickReload.Completed==1,"client timeout retry not single-use/fresh");
            }
            Console.WriteLine($"CLIENT-TIMEOUT sourceCatch={phase} wireState=timeout hostDeadlineNotReached=true allRollback={!missing} retryPrompts={slRetryPrompts} requestAfterRetry={(missing?0:slRetryRequests)}");
        });
    }
    static string slPrivacyMode="";
    const string SlPrivateError="PRIVATE_FIXTURE player=private-user digest=abc123 address=fixture.invalid:12345 path=/private/save act=9 floor=99 {\"players\":[]}";
    static bool SlPrivacyBackup(){if(slPrivacyMode.StartsWith("backup-error"))throw new IOException(SlPrivateError);return true;}
    static bool SlPrivacyRestore(){if(slPrivacyMode=="slot-restore")throw new IOException(SlPrivateError);return true;}
    static int slTrimFaults;
    static string[]? slTrimTree;
    // Fault only the scan inside rotation, never the lookup or verification in Backup.
    // A new/reused automatic copy must already be present before injecting the error.
    static IReadOnlyList<CatalogItem> SlInspectAtTrim(RunCatalog vault){
        var items=LanCrew.Plugin.InspectCatalog(vault);
        if(slPrivacyMode is "backup-trim-new" or "backup-trim-reuse"){
            Check(items is [{Entry:not null}],"rotation ran before verified copy was visible");
            slTrimTree=Tree(vault.RootPath);slTrimFaults++;
            throw new IOException(SlPrivateError);
        }
        return items;
    }
    static IEnumerable<CodeInstruction> SlTrimScan(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is MethodInfo m && m==AccessTools.Method(PluginType,"InspectCatalog"))
                op.operand=AccessTools.Method(typeof(Tests),nameof(SlInspectAtTrim));
            yield return op;
        }
    }
    static bool SlPrivacyCheckpoint(ref Task<RunEntry?> __result){
        if(slPrivacyMode!="interruption")return true;
        __result=Task.FromException<RunEntry?>(new IOException(SlPrivateError));return false;
    }
    static void SlRawGodot(string text)=>Console.Error.WriteLine(text);
    static void SlRawGodot(object[] text)=>Console.Error.WriteLine(string.Concat(text));
    static IEnumerable<CodeInstruction> SlRawLogs(IEnumerable<CodeInstruction> code){
        foreach(var op in code){
            if(op.operand is MethodInfo m && m.DeclaringType==typeof(Godot.GD) && m.Name is "PushError" or "PushWarning" or "Print"){
                op.opcode=System.Reflection.Emit.OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(SlRawGodot),[m.GetParameters().Single().ParameterType]);
            }
            yield return op;
        }
    }
    static void SlRecoveryLogTests(){
        var backup=AccessTools.Method(PluginType,"Backup");var checkpoint=AccessTools.Method(PluginType,"Checkpoint");
        var restore=AccessTools.Method(typeof(WorkingSaveLease),"Restore");var release=AccessTools.AsyncMoveNext(AccessTools.Method(typeof(RunStorage),"ReleaseLanSlot"));
        var trim=AccessTools.Method(PluginType,"TrimVault");
        Hooks.Patch(trim,transpiler:new HarmonyMethod(typeof(Tests),nameof(SlTrimScan)));
        Hooks.Patch(backup,prefix:new HarmonyMethod(typeof(Tests),nameof(SlPrivacyBackup)));
        Hooks.Patch(checkpoint,prefix:new HarmonyMethod(typeof(Tests),nameof(SlPrivacyCheckpoint)));
        Hooks.Patch(restore,prefix:new HarmonyMethod(typeof(Tests),nameof(SlPrivacyRestore)));
        Hooks.Patch(release,transpiler:new HarmonyMethod(typeof(Tests),nameof(SlRawLogs)));
        try{
            foreach(var mode in new[]{"backup-success","backup-trim-new","backup-trim-reuse","backup-pending","backup-error-pending","backup-error","interruption","slot-success","slot-drain","slot-restore"})
            Test("SL recovery production log source before any redactor: "+mode,c=>{
                slFault="ok";var point=SlSetup(c);slTrimFaults=0;slTrimTree=null;
                bool trimming=mode.StartsWith("backup-trim-"),retained=false;string[]? previous=null;
                var oldOut=Console.Out;var oldError=Console.Error;using var raw=new StringWriter();
                try{
                    Console.SetOut(raw);Console.SetError(raw);
                    if(mode=="backup-trim-reuse"){
                        Backup(c,point.Entry);previous=Tree(Vault(c).RootPath);
                    }
                    slPrivacyMode=mode;
                    if(mode.StartsWith("slot-")){
                        AccessTools.PropertySetter(typeof(LanSession),"Active").Invoke(null,[false]);
                        if(mode=="slot-drain")AccessTools.PropertySetter(typeof(SaveManager),"CurrentRunSaveTask").Invoke(SaveManager.Instance,[Task.FromException(new IOException(SlPrivateError))]);
                        RunStorage.ReleaseLanSlot().GetAwaiter().GetResult();
                        Check(RunStorage.Lease.Exists==(mode=="slot-restore"),"slot return protection result changed");
                    }else if(mode=="interruption"){
                        var lost=new LanCrew.Plugin.Interruption(Field<long>("connection"),1,"fixture",1,2,true);
                        Invoke<Task>("OnInterrupted",lost,point.Entry,null,true).GetAwaiter().GetResult();
                    }else{
                        Task? pending=mode=="backup-pending"?Task.FromException(new IOException(SlPrivateError)):mode=="backup-error-pending"?Task.CompletedTask:null;
                        var saved=Invoke<Task<RunEntry?>>("Checkpoint",Field<long>("connection"),point.Entry,pending).GetAwaiter().GetResult();
                        Check((saved!=null)==(mode=="backup-success" || trimming),"checkpoint outcome changed");
                        if(mode is "backup-success" or "backup-pending")Check(Vault(c).List().Count==1,"real disconnect backup missing");
                        if(trimming){
                            var vault=Vault(c);var copy=vault.List().Single();var after=Tree(vault.RootPath);
                            retained=slTrimTree!=null && slTrimTree.SequenceEqual(after) && (previous==null || previous.SequenceEqual(after)) &&
                                copy.Name==(previous==null?"自动 · 断线":"自动 · 重开") && SaveBrowse.ReadCheckedPayload(vault,copy).SequenceEqual(point.Bytes);
                            Check(slTrimFaults==1 && retained && RunCatalog.SameRevision(saved!,point.Entry),"trim fault lost or rewrote verified backup");
                        }
                    }
                }finally{
                    Console.SetOut(oldOut);Console.SetError(oldError);slPrivacyMode="";
                    AccessTools.PropertySetter(typeof(SaveManager),"CurrentRunSaveTask").Invoke(SaveManager.Instance,[null]);
                }
                var output=raw.ToString();
                Check(!output.Contains("PRIVATE_FIXTURE") && !output.Contains("private-user") && !output.Contains("192.0.2") && !output.Contains("/private/") && !output.Contains("players") && !output.Contains("幕") && !output.Contains("层"),"production source leaked private context");
                var lines=output.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
                Check(lines.All(l=>System.Text.RegularExpressions.Regex.IsMatch(l,@"^\[LanCrew\] recovery category=(status|disconnect-backup|backup-rotation|interruption|working-slot) stage=(notice|complete|pending|checkpoint|trim|async|drain|restore)( type=IOException)?$")),"production source output not fixed category/stage/type");
                if(trimming){
                    Check(lines.SequenceEqual(["[LanCrew] recovery category=backup-rotation stage=trim type=IOException",
                        "[LanCrew] recovery category=status stage=notice","[LanCrew] recovery category=disconnect-backup stage=complete"]),"raw trim output escaped recovery-only boundary");
                    Console.WriteLine($"BACKUP-TRIM {mode}: injectedInsideRotation={slTrimFaults} previousCopy={previous!=null} verifiedCopyRetained={retained} rawLines={lines.Length}");
                }
                string expected=mode switch{"backup-success" or "backup-trim-new" or "backup-trim-reuse"=>"stage=complete","backup-pending" or "backup-error"=>"stage=checkpoint type=IOException","backup-error-pending"=>"stage=pending type=IOException","interruption"=>"stage=async type=IOException","slot-drain"=>"stage=drain type=IOException","slot-restore"=>"stage=restore type=IOException",_=>""};
                Check(expected.Length==0?lines.Length==0:output.Contains(expected),"expected production source branch not observed");
                Console.Write(output);Console.WriteLine("SOURCE-PRIVACY "+mode+": capturedBeforeRedactor=true fixedCategoriesOnly=true syntheticSensitiveTextRejected=true");
            });
        }finally{
            slPrivacyMode="";
            foreach(var pair in new[]{(trim,nameof(SlTrimScan)),(backup,nameof(SlPrivacyBackup)),(checkpoint,nameof(SlPrivacyCheckpoint)),(restore,nameof(SlPrivacyRestore)),(release,nameof(SlRawLogs))})
                Hooks.Unpatch(pair.Item1,AccessTools.Method(typeof(Tests),pair.Item2));
        }
    }
    static ReloadFrame SlClientTimeout(ReloadFrame description,bool preparing){
        // Switch endpoint globals only while the host's synchronous transport callback is suspended.
        // Both coordinators use the identical encoded description; only their clocks differ.
        var hostAttempt=SlAttempt;var now=slNow;var seen=AccessTools.Field(typeof(QuickReload),"_seenAttempt").GetValue(null);
        var host=RunManager.Instance.NetService;var oldClient=LanSession.ClientService;var local=LanSession.LocalId;
        var client=Blank<NetClientGameService>();AccessTools.PropertySetter(client.GetType(),"NetClient").Invoke(client,[Blank<ENetClient>()]);
        var payload=(byte[])SlField("Bytes")!;var first=slPackets.Count;
        try{
            SlSet("_attempt",null);SlSet("_seenAttempt",0);
            AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[client]);AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[3UL]);
            AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(RunManager.Instance,[client]);
            void From(ReloadFrame f)=>SlPacket(client,1,f);
            From(description);From(description with{Operation="begin"});
            for(int index=0,offset=0;offset<payload.Length;index++,offset+=ReloadWire.ChunkSize)
                From(description with{Operation="chunk",Index=index,Data=payload[offset..Math.Min(payload.Length,offset+ReloadWire.ChunkSize)]});
            if(preparing){
                // The actual prepare frame starts real VerifyAsync; expire only its local deadline
                // when the verifier returns its Task, before the coordinator resumes.
                slExpireVerify=true;
                try{SlDrain(()=>From(description with{Operation="prepare"}),()=>!QuickReload.Busy);}
                finally{slExpireVerify=false;}
            }else{
                SlDrain(()=>From(description with{Operation="prepare"}),()=>slPackets.Skip(first).Any(x=>x.Frame.Operation=="ready"));
                slNow+=30001;From(description with{Operation="check"});
            }
            var failed=slPackets.Skip(first).Single(x=>x.Target==1&&x.Frame.Operation=="failed").Frame;
            Check(failed.State=="timeout" && !QuickReload.CanRetry && !QuickReload.Busy,"client did not send typed timeout");
            return ReloadWire.Decode(ReloadWire.Encode(failed));
        }finally{
            SlSet("_attempt",hostAttempt);SlSet("_seenAttempt",seen);slNow=now;
            AccessTools.PropertySetter(typeof(LanSession),"ClientService").Invoke(null,[oldClient]);AccessTools.PropertySetter(typeof(LanSession),"LocalId").Invoke(null,[local]);
            AccessTools.PropertySetter(typeof(RunManager),"NetService").Invoke(RunManager.Instance,[host]);
        }
    }
    static readonly List<string> slPrompts=[];
    static bool slConfirmNewDesync;
    static Task<bool> SlConfirm(object? owner,string title,string text,string button,string key){
        slPrompts.Add(text);if(slConfirmNewDesync){slConfirmNewDesync=false;slFault="peer-desync";}return Task.FromResult(true);
    }
    static void SlConfirmationTests(){
        var methods=(ConcurrentDictionary<(string,string),MethodInfo>)AccessTools.Field(PluginType,"methods").GetValue(null)!;
        methods[("NativeUi","Confirm")]=AccessTools.Method(typeof(Tests),nameof(SlConfirm));
        methods[("NativeUi","Notice")]=AccessTools.Method(typeof(Tests),nameof(Notice));
        Hooks.Patch(PluginType.GetNestedTypes(BindingFlags.NonPublic).Append(PluginType).SelectMany(t=>AccessTools.GetDeclaredMethods(t)).Single(m=>m.Name.StartsWith("<Decide>g__Valid|")),prefix:new HarmonyMethod(typeof(Tests),nameof(Valid)));
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(PluginType,"Decide")),transpiler:new HarmonyMethod(typeof(Tests),nameof(GameBoundaries)));
        Test("ordinary ConfirmEvery approval cannot authorize a newly desynced guest before probe",c=>{
            slFault="ok";var point=SlSetup(c);Invoke("NewSession");slPrompts.Clear();slConfirmNewDesync=true;
            SetField("options",Invoke<object>("ParseOptions","{\"ConfirmEvery\":true}"));
            SlPump(()=>Decide());
            var probe=slPackets.First(x=>x.Frame.Operation=="probe").Frame;
            Check(slPrompts.Count==1 && !slPrompts[0].Contains("失步") && !probe.AllowDiverged,"ordinary confirmation authorized unknown desync");
            Check(!slPackets.Any(x=>x.Frame.Operation=="commit") && QuickReload.Completed==0 && !RunStateTrust.Trusted &&
                QuickReload.LastFailure?.Contains("队友已失步")==true,"guest-only desync not reported/stopped");
            SlPump(()=>Decide());
            var fresh=slPackets.Last(x=>x.Frame.Operation=="probe").Frame;
            Check(slPrompts.Count==2 && slPrompts[1].Contains("已失步") && fresh.AllowDiverged && fresh.Request!=probe.Request && QuickReload.Completed==1,"explicit fresh desync confirmation did not recover");
            Console.WriteLine("CONSENT ordinaryPrompt=1 allowDiverged=false guestNewDesync=true firstCommit=false hostInformed=true explicitDesyncPrompt=1 freshRequest=true secondCompleted=true");
        });
        QuickReload.Reset();SetField("options",Invoke<object>("ParseOptions","{}"));
    }
}
