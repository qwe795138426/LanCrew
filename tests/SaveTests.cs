using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using LanCrew;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static readonly SyncMod TestCore=new(){Id="LanCrew",Loaded=true,Fingerprint="core",Version=Plugin.Version};
    static void SaveTests()
    {
        InstallRestartHarness();
        MixedTests();
        Test("environment provenance, publication, expiry, retry and archive rollback",c=>{
            long clock=0;
            var cache=new SaveEnvironmentCache(()=>clock);
            var first=Save(c);
            var tree=Tree(c.RootPath);
            var gameplay=TestCore with { Id="Rules",Gameplay=true,Dependencies=[new("Base","")] };
            var dependency=TestCore with { Id="Base",Fingerprint="base" };
            var unknown=first with { ModEnvironment="",ModProfile=[] };
            void Reject(){
                Check(cache.Digest=="" && !ModSyncInventory.MatchesSave(unknown,cache.Digest),"empty snapshot accepted");
                Fails<IOException>(()=>c.Commit(cache.Stamp(first,first),Payload(2)));
                Check(tree.SequenceEqual(Tree(c.RootPath)),"rejected archive modified disk");
            }
            Reject(); var late=cache.Begin(); Reject();
            cache.Publish(cache.Begin(),[TestCore,gameplay,dependency with {Unavailable="failed"}]);
            cache.Publish(late,[TestCore]); Reject();
            cache.Publish(cache.Begin(),[TestCore]);var empty=cache.Digest;
            Check(empty==first.ModEnvironment && !ModSyncInventory.MatchesSave(unknown,empty),"unknown vs scanned empty");
            clock+=SaveEnvironmentCache.Lifetime+5000;
            Check(cache.Digest==empty && cache.PreviewScan==null,"five-minute expiry lost archive evidence");
            var oldScan=cache.Begin();var newScan=cache.Begin();
            Check(cache.Stamp(first,first).ModEnvironment==empty,"refresh removed last known evidence");
            cache.Publish(oldScan,[TestCore,gameplay,dependency]);Check(cache.Digest==empty,"late scan replaced evidence");
            cache.Publish(newScan,[TestCore]);
            cache.Publish(cache.Begin(),[TestCore]);
            cache.Publish(cache.Begin(),[TestCore with {Unavailable="scan failed"}]);Reject();
            cache.Publish(cache.Begin(),[TestCore,gameplay,dependency]);
            var withRules=cache.Stamp(first,null);
            Fails<IOException>(()=>cache.Stamp(first,first));
            Check(!ModSyncInventory.MatchesSave(withRules,empty),"missing gameplay");
            cache.Publish(cache.Begin(),[TestCore,gameplay,dependency with {Fingerprint="different"}]);
            Fails<IOException>(()=>cache.Stamp(first,withRules));
            Fails<InvalidDataException>(()=>cache.Publish(cache.Begin(),[TestCore,gameplay]));Reject();
            cache.Publish(cache.Begin(),[TestCore]);
            var saved=c.Commit(cache.Stamp(first,first),Payload(2));
            Check(c.Read(saved.Id).ModProfile.Single().Id=="LanCrew" && ModSyncInventory.MatchesSave(saved,empty),"retry archive");
            var legacy=JsonNode.Parse(File.ReadAllBytes(Manifest(c,saved)))!.AsObject();
            legacy["Schema"]=1;legacy.Remove("ModEnvironment");legacy.Remove("ModProfile");
            File.WriteAllText(Manifest(c,saved),legacy.ToJsonString());
            var old=c.Read(saved.Id);
            Check(ModSyncInventory.MatchesSave(old,empty) && !ModSyncInventory.MatchesSave(old,withRules.ModEnvironment) &&
                !ModSyncInventory.MatchesSave(old,"") && !ModSyncInventory.MatchesSave(unknown with {Schema=1},empty),"schema-1 evidence");
            c.Rename(old.Id,"legacy"); Check(c.Read(old.Id).PreProfile,"lost evidence");
            var next=c.Commit(cache.Stamp(old,old),Payload(3));
            Check(!c.Read(next.Id).PreProfile && File.Exists(Path.Combine(c.RootPath,next.Id,"manifest.schema1.backup")),"missing rollback");
        });
        Test("import unknown provenance, incompatible, missing and retry",root=>{
            var c=Scoped(root);var env=ModSyncInventory.Saves;
            File.WriteAllBytes(WorkingPath,Payload(1));
            Fails<IOException>(()=>Import());
            Check(c.List().Count==0 && File.ReadAllBytes(WorkingPath).SequenceEqual(Payload(1)),"adopted unknown working slot");
            var entry=Save(c); var before=Tree(c.RootPath);
            env.Publish(env.Begin(),[TestCore,TestCore with { Id="Rules",Gameplay=true }]);
            Fails<InvalidOperationException>(()=>Import());
            Check(Tree(c.RootPath).SequenceEqual(before),"mismatched import changed catalog");
            env.Publish(env.Begin(),[TestCore]);
            ManifestAs(c,entry with {ModEnvironment=""});Fails<InvalidOperationException>(()=>Import());
            ManifestAs(c,entry);Check(Import()?.Revision==entry.Revision,"retry failed");
        });
        ProvenanceTests();
        SoloEntryTests();
        OperationTests();
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),nameof(RunCatalog.ReadPayload)),transpiler:new HarmonyMethod(typeof(Tests),nameof(CountPayloadIo)));
        Hooks.Patch(AccessTools.Method(typeof(RunCatalog),nameof(RunCatalog.PayloadMatches)),postfix:new HarmonyMethod(typeof(Tests),nameof(CountRecheck)));
        Test("SL change, corruption, cancellation and stale publish",c=>{
            var e=Save(c); var point=VerifiedSave.Read(c,e,4,default).GetAwaiter().GetResult();
            var file=FileAt(c,e,"native-run.save");var before=File.GetLastWriteTimeUtc(file);
            File.WriteAllBytes(file,Payload(9));File.SetLastWriteTimeUtc(file,before);
            Fails<InvalidDataException>(()=>point.Recheck(default).GetAwaiter().GetResult());
            File.WriteAllBytes(file,Payload(1));
            Fails<IOException>(()=>point.RequireCurrent(c,e,5,default));
            using var stop=new CancellationTokenSource();
            readGate=new(false);reading=new(false);
            var pending=point.Recheck(stop.Token);
            try {Check(reading.Wait(5000),"worker not reached");stop.Cancel();}finally{readGate.Set();}
            Fails<OperationCanceledException>(()=>pending.GetAwaiter().GetResult());
            readGate=null;reading=null;
            point.Recheck(default).GetAwaiter().GetResult();
            File.SetLastWriteTimeUtc(file,DateTime.UtcNow.AddMinutes(-1));
            Fails<IOException>(()=>point.RequireCurrent(c,e,4,default));
            point.Recheck(default).GetAwaiter().GetResult();
            var staged=c.Stage(e,Payload(3)); var changed=Save(c,2,e);
            Fails<IOException>(()=>point.RequireCurrent(c,e,4,default));
            Fails<InvalidOperationException>(()=>point.Recheck(default).GetAwaiter().GetResult());
            c.Discard(staged);Check(c.Read(e.Id).Revision==changed.Revision,"stale publish");
        });
        // Native buffer reuse and lease authorization run in the isolated lease entry suite.
        HookSaveBoundaries();
        PublishTests();
        Test("EnsureSaved and CheckPoint reject stale work",c=>{
            ActiveEntry=Save(c);
            var point=SaveLibrary.EnsureSaved().GetAwaiter().GetResult();
            Check(point.Bytes.SequenceEqual(Payload(1)),"unexpected point");
            Check(point.Entry.Revision==ActiveEntry.Revision,"unexpected revision");
            ActiveEntry=Save(c,2,ActiveEntry);
            Fails<IOException>(()=>SaveLibrary.CheckPoint(point,default));
            using var stop=new CancellationTokenSource();stop.Cancel();
            Fails<OperationCanceledException>(()=>SaveLibrary.EnsureSaved(false,stop.Token).GetAwaiter().GetResult());
        });
        Test("real file SL reads",SaveIoBench);
        ReloadTests();
    }
    static void HookSaveBoundaries(){
        Hooks.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(SaveLibrary),"PublishReload")),transpiler:new HarmonyMethod(typeof(Tests),nameof(PublishBoundaries)));
        foreach(var method in new[]{ AccessTools.AsyncMoveNext(AccessTools.Method(typeof(SaveLibrary),"EnsureSaved")),
                                    AccessTools.Method(typeof(SaveLibrary),"CheckPoint") })
            Hooks.Patch(method,transpiler:new HarmonyMethod(typeof(Tests),nameof(SaveBoundaries)));
    }
    static IEnumerable<CodeInstruction> SaveBoundaries(IEnumerable<CodeInstruction> code)=>SavePaths(code,false);
    static IEnumerable<CodeInstruction> PublishBoundaries(IEnumerable<CodeInstruction> code)=>SavePaths(code,true);
    static IEnumerable<CodeInstruction> SavePaths(IEnumerable<CodeInstruction> code,bool publishing){
        int sites=0;
        foreach(var op in code){
            if(op.operand is MethodInfo m){
                if(m.DeclaringType==typeof(SaveLibrary) && (m.Name=="get_Catalog" || !publishing && m.Name=="get_ActiveEntry")){
                    op.operand=AccessTools.PropertyGetter(typeof(Tests),m.Name[4..]);sites++;
                } else if(m.DeclaringType==typeof(MegaCrit.Sts2.Core.Saves.SaveManager)){
                    if(m.Name=="get_Instance"){op.opcode=System.Reflection.Emit.OpCodes.Ldnull;op.operand=null;sites++;}
                    if(m.Name=="get_CurrentRunSaveTask"){
                        op.opcode=System.Reflection.Emit.OpCodes.Call;op.operand=AccessTools.Method(typeof(Tests),nameof(NoPendingSave));sites++;
                    }
                }
            }
            yield return op;
        }
        Check(sites==4,"unexpected save game boundaries");
    }
    static int mainThread,mainReads,reads,mainHashes,hashes;
    static ManualResetEventSlim? readGate,reading;
    // The streaming recheck now finishes both disk I/O and hashing before the cancellation gate.
    static void CountRecheck(){
        CountStreamVerification();
        reading?.Set();readGate?.Wait(5000);
    }
    static byte[] CountRead(string path){
        Interlocked.Increment(ref reads);if(Environment.CurrentManagedThreadId==mainThread)mainReads++;
        var bytes=File.ReadAllBytes(path);reading?.Set();readGate?.Wait(5000);return bytes;
    }
    static byte[] CountHash(byte[] bytes){
        Interlocked.Increment(ref hashes);if(Environment.CurrentManagedThreadId==mainThread)mainHashes++;
        return SHA256.HashData(bytes);
    }
    static IEnumerable<CodeInstruction> CountPayloadIo(IEnumerable<CodeInstruction> code){
        int sites=0;
        foreach(var op in code){
            if(op.operand is MethodInfo m && (m.DeclaringType==typeof(File) && m.Name=="ReadAllBytes" ||
                m.DeclaringType==typeof(SHA256) && m.Name=="HashData")){
                op.operand=AccessTools.Method(typeof(Tests),m.DeclaringType==typeof(File)?nameof(CountRead):nameof(CountHash));sites++;
            }
            yield return op;
        }
        Check(sites==2,"read/hash instrument sites");
    }
    // Only installed by --entry recheck-edges. Run the real Recheck worker and catalog checks;
    // make changes on its temporary file handle at the open / first-body-read boundaries.
    static class RecheckEdges
    {
        sealed class Gate(string path, int openAs, bool grow, bool corrupt, CancellationTokenSource? cancel)
        {
            internal long AtPath = -1, AtHandle = -1, ReadBytes;
            internal int BodyCalls;
            internal bool? Matches;

            internal FileStream Open(string checkedPath)
            {
                Check(checkedPath == path, "unexpected recheck path");
                var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                try {
                    AtPath = file.Length; // CurrentPayloadPath has already accepted this file.
                    if (AtPath != openAs) file.SetLength(openAs);
                    if (corrupt) { file.Position = file.Length - 1; file.WriteByte(0); file.Position = 0; }
                    AtHandle = file.Length;
                    return file;
                } catch { file.Dispose(); throw; }
            }
            internal void Read(Stream file, Span<byte> buffer)
            {
                if (++BodyCalls == 1) { // production has sampled Length, worker is not pre-cancelled
                    if (grow) file.SetLength(file.Length + 1);
                    cancel?.Cancel();
                }
                file.ReadExactly(buffer);
                ReadBytes += buffer.Length;
            }
        }
        static Gate? gate;
        static FileStream Open(string path) => gate!.Open(path);
        static void Read(Stream file, Span<byte> buffer) => gate!.Read(file, buffer);
        static void Result(bool __result) => gate!.Matches = __result;
        static IEnumerable<CodeInstruction> Boundaries(IEnumerable<CodeInstruction> code)
        {
            var open = AccessTools.Method(typeof(File), nameof(File.OpenRead));
            var read = AccessTools.Method(typeof(Stream), nameof(Stream.ReadExactly), [typeof(Span<byte>)]);
            int opens = 0, reads = 0;
            foreach (var op in code) {
                if (op.Calls(open)) { op.operand = AccessTools.Method(typeof(RecheckEdges), nameof(Open)); opens++; }
                else if (op.Calls(read)) {
                    op.opcode = System.Reflection.Emit.OpCodes.Call;
                    op.operand = AccessTools.Method(typeof(RecheckEdges), nameof(Read)); reads++;
                }
                yield return op;
            }
            Check(opens == 1 && reads == 1, "unexpected recheck I/O sites");
        }
        internal static void Run(RunCatalog c)
        {
            const int max = 16 * 1024 * 1024, prefix = 16385;
            const string size = "存档载荷大小异常。", digest = "存档校验失败，未加载或覆盖。请保留文件以便恢复。", changed = "保存点内容已改变，请重新确认。";
            int failures = 0;
            void Case(string name, int length, int openAs, Type? error, string? message = null,
                bool grow = false, bool cancel = false, bool corrupt = false)
            {
                var bytes = new byte[length]; bytes[^1] = 0x5a;
                var e = c.Commit(new RunEntry { Name = "gate", Owner = 1, PlayerCount = 2, Slots = [new(){NativeId=1},new(){NativeId=2}] }, bytes);
                var point = VerifiedSave.Read(c, e, 1, default).GetAwaiter().GetResult();
                var path = FileAt(c, e, "native-run.save");
                using var stop = new CancellationTokenSource();
                gate = new Gate(path, openAs, grow, corrupt, cancel ? stop : null);
                var work = point.Recheck(stop.Token);
                Exception? fault = null;
                try { work.GetAwaiter().GetResult(); } catch (Exception ex) { fault = ex; }
                var end = new FileInfo(path).Length;
                bool bounded = openAs is > 0 and <= max;
                bool? match = bounded && !corrupt ? !grow : null;
                bool outcome = error == typeof(OperationCanceledException)
                    ? fault is OperationCanceledException stopped && stopped.CancellationToken == stop.Token && work.IsCanceled
                    : fault?.GetType() == error && fault?.Message == message && !work.IsCanceled;
                bool ok = outcome && gate.AtPath == length && gate.AtHandle == openAs && end == openAs + (grow ? 1 : 0)
                    && stop.IsCancellationRequested == cancel && gate.Matches == match
                    && (bounded ? gate.BodyCalls > 0 && gate.ReadBytes == openAs : gate.BodyCalls == 0 && gate.ReadBytes == 0);
                Console.WriteLine($"EDGE {name}: path={gate.AtPath} handle={gate.AtHandle} end={end} bodyCalls={gate.BodyCalls} bodyBytes={gate.ReadBytes} matches={gate.Matches?.ToString() ?? "not-returned"} cancel={stop.IsCancellationRequested} task={work.Status} exception={fault?.GetType().FullName ?? "none"} message={fault?.Message ?? "-"} result={(ok ? "PASS" : "FAIL")}");
                if (!ok) failures++;
            }
            var target = AccessTools.Method(typeof(RunCatalog), nameof(RunCatalog.PayloadMatches));
            Hooks.Patch(target, transpiler: new HarmonyMethod(typeof(RecheckEdges), nameof(Boundaries)),
                postfix: new HarmonyMethod(typeof(RecheckEdges), nameof(Result)));
            try {
                Case("handle-max+1", 1, max + 1, typeof(InvalidDataException), size);
                Case("handle-empty", 1, 0, typeof(InvalidDataException), size);
                Case("handle-min", 1, 1, null);
                Case("handle-max", max, max, null);
                Case("valid-prefix-growth", prefix, prefix, typeof(IOException), changed, grow:true);
                Case("valid-prefix-growth-cancel", prefix, prefix, typeof(OperationCanceledException), grow:true, cancel:true);
                Case("bad-prefix-growth-cancel", prefix, prefix, typeof(InvalidDataException), digest, grow:true, cancel:true, corrupt:true);
                Case("bad-prefix-cancel", prefix, prefix, typeof(InvalidDataException), digest, cancel:true, corrupt:true);
                Check(failures == 0, $"{failures} recheck edge case(s) failed");
            } finally { gate = null; Hooks.Unpatch(target, HarmonyPatchType.All, Hooks.Id); }
        }
    }
    sealed class MainThreadPump : SynchronizationContext, IDisposable
    {
        readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback,object?)> queue=new();
        public override void Post(SendOrPostCallback callback,object? state)=>queue.Add((callback,state));
        public Action? Next(){
            if(!queue.TryTake(out var item,1))return null;
            return ()=>item.Item1(item.Item2);
        }
        public void Dispose()=>queue.Dispose();
    }
    static void SaveIoBench(RunCatalog c){
        mainThread=Environment.CurrentManagedThreadId;
        var data=new byte[4*1024*1024];new Random(77).NextBytes(data);
        var e=ActiveEntry=c.Commit(Save(c),data);
        using var pump=new MainThreadPump();
        var previous=SynchronizationContext.Current;
        VerifiedSave? point=null;
        void Stage(string name,int n,Func<Task> start,Action? complete=null){
            reads=hashes=mainReads=mainHashes=0;
            long ticks=0,bytes=0;
            var all=GC.GetTotalAllocatedBytes(true);var startAt=Stopwatch.GetTimestamp();
            for(int i=0;i<n;i++){
                var a=GC.GetAllocatedBytesForCurrentThread();var t=Stopwatch.GetTimestamp();
                SynchronizationContext.SetSynchronizationContext(pump);
                var work=start();ticks+=Stopwatch.GetTimestamp()-t;
                while(!work.IsCompleted && name is "new-confirm" or "new-publish"){
                    var continuation=pump.Next();
                    if(continuation==null)continue;
                    t=Stopwatch.GetTimestamp();continuation();ticks+=Stopwatch.GetTimestamp()-t;
                }
                work.GetAwaiter().GetResult();
                t=Stopwatch.GetTimestamp();complete?.Invoke();
                SynchronizationContext.SetSynchronizationContext(previous);
                ticks+=Stopwatch.GetTimestamp()-t;bytes+=GC.GetAllocatedBytesForCurrentThread()-a;
            }
            var elapsed=Stopwatch.GetElapsedTime(startAt).TotalMilliseconds/n;
            var total=(GC.GetTotalAllocatedBytes(true)-all)/n;
            if(n>1)Console.WriteLine($"SL-IO {name} n={n} mainMs={ticks*1000d/Stopwatch.Frequency/n:F4} mainB={bytes/n} reads={mainReads/n}/{reads/n} hashes={mainHashes/n}/{hashes/n} totalMs={elapsed:F4} allB={total}");
            Check(reads==hashes && mainReads==mainHashes && (!name.StartsWith("new") || mainReads==0),"main-thread IO "+name);
        }
        Task<VerifiedSave>? load=null;
        foreach(int n in new[]{1,12}){
            Stage("old-confirm",n,()=>{c.ReadPayload(e);c.ReadPayload(e);return Task.CompletedTask;});
            Stage("old-prepare",n,()=>{c.ReadPayload(e);return Task.Run(()=>c.ReadPayload(e));});
            Stage("old-commit",n,()=>{c.ReadPayload(e);return Task.CompletedTask;});
            Stage("new-confirm",n,()=>load=SaveLibrary.EnsureSaved(),()=>point=load!.Result);
            Stage("new-prepare",n,()=>{SaveLibrary.CheckPoint(point!,default);return Task.CompletedTask;});
            Stage("new-commit",n,()=>point!.Recheck(default),()=>SaveLibrary.CheckPoint(point!,default));
            Check(point!.Bytes.SequenceEqual(data),"wrong bytes");
        }
        RunEntry current=e;
        stageOnMain=pruneOnMain=0; // Exclude fixture commits and the deliberate stale Prune call.
        foreach(int n in new[]{1,12}){
            Stage("new-publish",n,()=>{
                PinWrite(current,current,data);
                return SaveLibrary.PublishReload(default,()=>Check(Environment.CurrentManagedThreadId==mainThread,"commit thread"));
            },()=>current=SaveLibrary.ActiveEntry!);
            Check(reads==n*2 && stageOnMain==0 && pruneOnMain==0,"expected two streaming readbacks per publish on worker");
            Check(c.ReadPayload(current).SequenceEqual(data) && CountRevisions(c,current)<=5,"post-load SL write");
        }
    }
}
