using System.Security.Cryptography;
using System.Text.Json.Nodes;
using HarmonyLib;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static int pruneCalls,pruneOnMain,stageOnMain;
    static bool failManifest;
    static void TrackPrune(){Interlocked.Increment(ref pruneCalls);if(Environment.CurrentManagedThreadId==mainThread)pruneOnMain++;}
    static void TrackStage(){if(Environment.CurrentManagedThreadId==mainThread)stageOnMain++;}
    static void CountStreamVerification(){
        Interlocked.Increment(ref reads);Interlocked.Increment(ref hashes);
        if(Environment.CurrentManagedThreadId==mainThread){mainReads++;mainHashes++;}
    }
    static void ManifestFailure(){if(failManifest)throw new IOException("injected manifest failure");}
    static string RevisionRoot(RunCatalog c,RunEntry e)=>Path.Combine(c.RootPath,e.Id,"revisions");
    static int CountRevisions(RunCatalog c,RunEntry e)=>Directory.GetDirectories(RevisionRoot(c,e)).Length;
    static void PinWrite(RunEntry pin,RunEntry next,byte[] bytes){
        AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[pin]);
        SaveLibrary.HoldForReload(pin);
        // Stand in for the game's post-load save callback. The pin, stage,
        // validation, publish, floor selection and cleanup execute unchanged.
        AccessTools.Field(typeof(SaveLibrary),"_reloadWrite").SetValue(null,(next,bytes));
    }
    static Action<Exception>? onManifestError;
    static void ManifestError(Exception? __exception){
        if(__exception!=null)Interlocked.Exchange(ref onManifestError,null)?.Invoke(__exception);
    }
    static void CleanupContention(RunCatalog c){
        var peer=new RunCatalog(c.RootPath);var masked=new List<string>();
        foreach(var mode in new[]{"cancel","timeout","stale-commit"}){
            var pin=Save(c);bool commit=mode=="stale-commit";
            var head=commit?peer.Rename(pin.Id,"changed"):pin;
            var manifest=File.ReadAllBytes(Manifest(c,head));var revisions=RevisionRoot(c,head);
            var foreign=peer.Stage(head,Payload(88)); // Unrelated in-flight stage, never ours to discard.
            var other=Path.Combine(revisions,".staging-"+foreign.Revision);var otherTree=Tree(other);
            string own="";string[] ownTree=[];
            using var paused=new ManualResetEventSlim();using var release=new ManualResetEventSlim();
            Task<RunEntry>? rename=null;
            void PauseRename(){
                own=Directory.GetDirectories(revisions,".staging-*").Single(path=>path!=other);
                ownTree=Tree(own);
                beforeCatalogMove=()=>{paused.Set();Check(release.Wait(10000),"A did not return while B held the gate");};
                rename=Task.Factory.StartNew(()=>peer.Rename(pin.Id,"B"),CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
                Check(paused.Wait(5000),"B did not reach manifest Move");
            }
            using var stop=new CancellationTokenSource();Task? publish=null;bool published=false;
            Exception? primary=new TimeoutException("SL deadline");Exception? actual=null;
            try{
                try{
                    if(commit){
                        // Pause B after the real stale-manifest check throws, but before CommitFrom's catch.
                        onManifestError=error=>{primary=error;PauseRename();};
                        c.CommitFrom(pin,Payload(2),pin);
                    }else{
                        PinWrite(pin,pin,Payload(2));
                        publish=SaveLibrary.PublishReload(stop.Token,()=>{
                            PauseRename();if(mode=="cancel")stop.Cancel();else throw primary!;
                        },_=>published=true);
                        publish.GetAwaiter().GetResult();
                    }
                }catch(Exception ex){actual=ex;}
                bool original=mode=="cancel"?actual is OperationCanceledException canceled && canceled.CancellationToken==stop.Token && publish!.IsCanceled:
                    ReferenceEquals(actual,primary);
                if(!original)masked.Add(mode);
                Check(paused.IsSet && rename!=null && !rename.IsCompleted,"B was not paused when A returned");
                Fails<IOException>(()=>c.Rename(pin.Id,"probe")); // A's failed cleanup did not release B's gate.
                Check(!published && File.ReadAllBytes(Manifest(c,head)).SequenceEqual(manifest) && c.ReadPayload(head).SequenceEqual(Payload(1)) &&
                    Directory.GetDirectories(revisions).Count(path=>Guid.TryParseExact(Path.GetFileName(path),"N",out _))==1,"A published on failure");
                Check(Tree(own).SequenceEqual(ownTree) && Tree(other).SequenceEqual(otherTree),"busy cleanup damaged staged material");
                Console.WriteLine($"CLEANUP mode={mode} B=paused-before-Move probe=refused A={actual?.GetType().Name} original={original} published={published} own={Path.GetFileName(own)} retained foreignStage=intact");
            }finally{
                release.Set();onManifestError=null;beforeCatalogMove=null;
                try{rename?.GetAwaiter().GetResult();}finally{if(!commit)SaveLibrary.FinishReload(false);}
            }
            var winner=c.Read(head.Id);Check(winner.Name=="B" && winner.Revision==head.Revision,"B did not finish rename");
            if(commit)c.CommitFrom(winner,Payload(3),winner);
            else{PinWrite(winner,winner,Payload(3));SaveLibrary.PublishReload(default,()=>{}).GetAwaiter().GetResult();}
            var retried=c.Read(head.Id);
            Check(retried.Name=="B" && retried.Revision!=head.Revision && c.ReadPayload(retried).SequenceEqual(Payload(3)) &&
                Tree(own).SequenceEqual(ownTree) && Tree(other).SequenceEqual(otherTree),"retry changed protected material");
            peer.Discard(foreign);
            Console.WriteLine($"CLEANUP mode={mode} after-release retry={retried.Revision} name=B verified={retried.PayloadHash}");
        }
        Check(masked.Count==0,"stage cleanup replaced original failure: "+string.Join(',',masked));
    }
    static void PublishInterleavings(RunCatalog c){
        var reader=typeof(SaveLibrary).GetMethod("PublicationRefusal",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static,[typeof(Exception)]);
        (string Stage,string Reason,string Type)? Read(Exception error)=>
            ((string,string,string)?)reader?.Invoke(null,[error]);
        var missing=new List<string>();
        IOException? first=null;
        foreach(var (mode,stage,reason) in new[]{
            ("in-flight","prepare","writing"), ("gate-held","stage","catalog-busy"),
            ("capture-started","validate","writing"), ("capture-drained","validate","write-version"),
            ("rename","publish","manifest-changed"), ("new-head","validate","disk-head"),
            ("callback","validate","live")}){
            var pin=Save(c);var peer=new RunCatalog(c.RootPath);var head=pin;
            var sentinel=new IOException("PRIVATE_FIXTURE /private/"+pin.Id+pin.PayloadHash);
            bool called=false,published=false,writing=false;IOException? error=null;
            PinWrite(pin,pin,Payload(2));
            void Live(){
                called=true;
                Check(Directory.GetDirectories(RevisionRoot(c,pin),".staging-*").Length==1,"missing stage");
                switch(mode){
                    case "capture-started": SaveLibrary.BeginCapture();writing=true;break;
                    case "capture-drained": SaveLibrary.BeginCapture();SaveLibrary.EndCapture();break;
                    case "rename": head=peer.Rename(pin.Id,"peer");break;
                    case "new-head": head=Save(peer,3,pin);break;
                    case "callback": throw sentinel;
                }
            }
            var prior=Console.Error;using var raw=new StringWriter();
            try{
                using var gate=mode=="gate-held"?RunCatalogWriteGate.Enter(c.RootPath):null;
                if(mode=="in-flight"){SaveLibrary.BeginCapture();writing=true;}
                Console.SetError(raw);
                SaveLibrary.PublishReload(default,Live,_=>published=true).GetAwaiter().GetResult();
            }catch(IOException ex){error=ex;}
            finally{Console.SetError(prior);if(writing)SaveLibrary.EndCapture();SaveLibrary.FinishReload(false);}
            Check(error?.GetType()==typeof(IOException) && (mode!="callback" || ReferenceEquals(error,sentinel)) &&
                !published && called==(mode is not ("gate-held" or "in-flight")),"wrong rejection boundary: "+mode);
            Check(c.Read(pin.Id).Name==head.Name && c.ReadPayload(head).SequenceEqual(Payload(mode=="new-head"?3:1)) &&
                CountRevisions(c,pin)==(mode=="new-head"?2:1),"lost winner or leaked stage: "+mode);
            var exact=raw.ToString()==$"[LanCrew] SL publish stage={stage} reason={reason} type=IOException{Environment.NewLine}";
            var direct=Read(error!)==(stage,reason,"IOException");
            if(mode=="capture-started")first=error;
            if(mode=="capture-drained" && reader!=null)Check( Read(first!)==("validate","writing","IOException"),"previous refusal overwritten");
            Check(Read(new IOException(error!.Message))==null,"unrelated failure acquired publication metadata");
            Console.WriteLine($"PUBLISH mode={mode} callback={called} rejected=True winner=intact fixedDiagnostic={exact} callerDiagnostic={direct}");
            if(!exact || !direct)missing.Add(mode);
        }
        Check(missing.Count==0,"missing or noncanonical publish diagnostics: "+string.Join(",",missing));
    }
    static void PublishTests(){
        Test("PublishReload interleavings preserve winner and report only fixed rejection codes",PublishInterleavings);
        Test("post-publish rename blocks rollback without changing either payload",c=>{
            var pin=Save(c);PinWrite(pin,pin,Payload(2));RunEntry? published=null;
            SaveLibrary.PublishReload(default,()=>{},entry=>published=entry).GetAwaiter().GetResult();
            var renamed=new RunCatalog(c.RootPath).Rename(pin.Id,"peer");var tree=Tree(c.RootPath);
            Fails<IOException>(()=>c.RestoreReloadRevision(published!,pin));
            Check(tree.SequenceEqual(Tree(c.RootPath)) && c.ReadPayload(renamed).SequenceEqual(Payload(2)) &&
                File.ReadAllBytes(FileAt(c,pin,"native-run.save")).SequenceEqual(Payload(1)),"rollback overwrote rename");
        });
        Test("PublishReload respects a rename after staging",c=>{
            var pin=Save(c);
            PinWrite(pin,pin,Payload(2));
            try { Fails<IOException>(()=>SaveLibrary.PublishReload(default,()=>new RunCatalog(c.RootPath).Rename(pin.Id,"peer")).GetAwaiter().GetResult()); }
            finally { SaveLibrary.FinishReload(false); }
            var head=c.Read(pin.Id);
            Check(head.Name=="peer" && head.Revision==pin.Revision && CountRevisions(c,pin)==1 &&
                c.ReadPayload(head).SequenceEqual(Payload(1)),"SL overwrote rename or leaked a revision");
        });
        var atomic=AccessTools.Method(typeof(RunCatalog),"AtomicManifest");
        var moveHook=AccessTools.Method(typeof(Tests),nameof(CatalogMoveHook));var errorHook=AccessTools.Method(typeof(Tests),nameof(ManifestError));
        Hooks.Patch(atomic,transpiler:new HarmonyMethod(moveHook),finalizer:new HarmonyMethod(errorHook));
        try{Test("publication failures keep the original error while another writer holds the gate",CleanupContention);}
        finally{Hooks.Unpatch(atomic,errorHook);Hooks.Unpatch(atomic,moveHook);}
        foreach(var (method,hook) in new[]{("VerifyFile",nameof(CountStreamVerification)),("Prune",nameof(TrackPrune)),("Stage",nameof(TrackStage)),("AtomicManifest",nameof(ManifestFailure))})
            Hooks.Patch(AccessTools.Method(typeof(RunCatalog),method),prefix:new HarmonyMethod(typeof(Tests),hook));
        mainThread=Environment.CurrentManagedThreadId;
        void Publish(Action? live=null,CancellationToken stop=default)=>SaveLibrary.PublishReload(stop,live??(()=>{})).GetAwaiter().GetResult();
        static void Verify(RunCatalog c,RunEntry e){
            var bytes=File.ReadAllBytes(FileAt(c,e,"native-run.save"));
            Check(Convert.ToHexString(SHA256.HashData(bytes))==e.PayloadHash,"missing or corrupt protected payload");
        }
        Test("PublishReload keeps live/rollback, migration and floor payloads on disk",c=>{
            var initial=Save(c);
            var old=JsonNode.Parse(File.ReadAllBytes(Manifest(c,initial)))!.AsObject();
            old["Schema"]=1;old.Remove("ModEnvironment");old.Remove("ModProfile");
            File.WriteAllText(Manifest(c,initial),old.ToJsonString());
            var current=c.Read(initial.Id);
            int peak=0;
            var expected=new Dictionary<int,RunEntry>();
            pruneCalls=pruneOnMain=stageOnMain=0;
            for(int i=1;i<=64;i++){
                var last=current;
                int floor=Math.Min(i+1,17);
                var summary=ModSyncInventory.Saves.Stamp(initial with {Floor=floor},last);
                PinWrite(last,summary,Payload(i+1));
                // Force the previous checkpoint outside the three newest directories.
                Directory.SetLastWriteTimeUtc(Path.Combine(RevisionRoot(c,last),last.Revision),DateTime.UnixEpoch);
                Publish();current=c.Read(initial.Id);
                Check(RunCatalog.SameRevision(current,SaveLibrary.ActiveEntry!) && current.Revision!=last.Revision &&
                    c.ReadPayload(current).SequenceEqual(Payload(i+1)),"revision not published");
                expected[floor]=current;
                Verify(c,last);Verify(c,initial);
                foreach(var point in expected.OrderByDescending(p=>p.Key).Take(12))Verify(c,point.Value);
                var count=CountRevisions(c,current);peak=Math.Max(peak,count);
                Check(count<=17,"unbounded revisions "+count);
            }
            var migration=Path.Combine(c.RootPath,initial.Id,"manifest.schema1.backup");
            Check(RunCatalog.ParseMetadata(File.ReadAllBytes(migration)).Revision==initial.Revision,"wrong migration reference");
            Check(Floors(c,current).Length==12 && pruneCalls==64 && stageOnMain==0 && pruneOnMain==0,"cleanup skipped or ran on caller");
            Console.WriteLine($"SL-PUBLISH cycles=64 peak={peak} final={CountRevisions(c,current)} floors=12 stageOnMain={stageOnMain} pruneOnMain={pruneOnMain}");
        });
        Test("PublishReload rejects cancellation, replacement, corruption and failed manifest without pruning",c=>{
            var e=Save(c);for(int i=2;i<8;i++)e=Save(c,i,e);
            var before=Tree(c.RootPath);var calls=pruneCalls;
            void Attempt<T>(Action live,CancellationToken token=default) where T:Exception{
                PinWrite(e,e,Payload(20));
                try{Fails<T>(()=>Publish(live,token));}finally{SaveLibrary.FinishReload(false);}
                Check(pruneCalls==calls && c.Read(e.Id).Revision==e.Revision && CountRevisions(c,e)==7,"failed publish pruned or leaked");
            }
            using var cancel=new CancellationTokenSource();Attempt<OperationCanceledException>(cancel.Cancel,cancel.Token);
            Attempt<OperationCanceledException>(()=>throw new Exception("called after cancel"),cancel.Token);
            Attempt<IOException>(()=>AccessTools.PropertySetter(typeof(SaveLibrary),"ActiveEntry").Invoke(null,[e with {Id=Guid.NewGuid().ToString("N")} ]));
            try{Attempt<IOException>(()=>Catalog=new RunCatalog(Path.Combine(c.RootPath,"other")));}finally{Catalog=c;}
            Attempt<IOException>(()=>File.WriteAllText(Path.Combine(Directory.GetDirectories(RevisionRoot(c,e),".staging-*").Single(),"native-run.save"),"bad"));
            try{failManifest=true;Attempt<IOException>(()=>{});}finally{failManifest=false;}
            var payload=FileAt(c,e,"native-run.save");var bytes=File.ReadAllBytes(payload);
            File.WriteAllBytes(payload,Payload(9));Attempt<InvalidDataException>(()=>{});
            Check(File.ReadAllBytes(payload).SequenceEqual(Payload(9)),"damaged file overwritten");File.WriteAllBytes(payload,bytes);
            Check(Tree(c.RootPath).SequenceEqual(before) && c.ReadPayload(e).SequenceEqual(bytes),"failed reload mutated files");
            PinWrite(e,e,Payload(21));RunEntry? newHead=null;
            try{Fails<IOException>(()=>Publish(()=>newHead=Save(c,8,e)));}finally{SaveLibrary.FinishReload(false);}
            Check(pruneCalls==calls && c.Read(e.Id).Revision==newHead!.Revision && CountRevisions(c,e)==8,"stale publication");Verify(c,e);
            c.Prune(e);Check(CountRevisions(c,e)==8,"stale cleanup");
        });
        Test("PublishReload keeps unreadable history and survives cleanup error",c=>{
            var e=Save(c);var damaged=e;
            for(int i=2;i<=7;i++)e=Save(c,i,e);
            File.WriteAllText(FileAt(c,damaged,"summary.json"),"{");
            var migration=Path.Combine(c.RootPath,e.Id,"manifest.schema1.backup");File.WriteAllText(migration,"{");
            PinWrite(e,e,Payload(8));Publish();var current=c.Read(e.Id);
            Check(current.Revision!=e.Revision && CountRevisions(c,current)==8 && SaveLibrary.ActiveEntry?.Revision==current.Revision,"cleanup rolled back publish");
            File.Delete(migration);PinWrite(current,current,Payload(9));Publish();Verify(c,damaged);Verify(c,current);
            Check(c.ReadPayload(SaveLibrary.ActiveEntry!).SequenceEqual(Payload(9)),"could not retry");
        });
    }
}
