using HarmonyLib;
using Sts2LanCoop.Core;
using System.Reflection.Emit;

static partial class Tests
{
    static Action? beforeCatalogMove;
    static void CatalogMoveBarrier()=>Interlocked.Exchange(ref beforeCatalogMove,null)?.Invoke();
    static IEnumerable<CodeInstruction> CatalogMoveHook(IEnumerable<CodeInstruction> code)
    {
        var move=AccessTools.Method(typeof(File),nameof(File.Move),[typeof(string),typeof(string),typeof(bool)]);
        foreach(var instruction in code){
            if(instruction.Calls(move))yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(Tests),nameof(CatalogMoveBarrier)));
            yield return instruction;
        }
    }
    static void CatalogConcurrencyTests()
    {
        var method=AccessTools.Method(typeof(RunCatalog),"AtomicManifest");
        var patch=AccessTools.Method(typeof(Tests),nameof(CatalogMoveHook));
        Hooks.Patch(method,transpiler:new HarmonyMethod(patch));
        try {
            Test("CommitFrom excludes a second catalog between final check and Move",c=>{
                var e=Save(c);var peer=new RunCatalog(Path.Combine(c.RootPath,"."));
                bool blocked=false;
                beforeCatalogMove=()=>{
                    var competing=Task.Run(()=>{
                        try { peer.Rename(e.Id,"peer");return false; }
                        catch(IOException){return true;}
                    });
                    Check(competing.Wait(5000),"catalog writer queued");blocked=competing.Result;
                };
                var next=c.CommitFrom(e,Payload(2),e);
                Check(blocked,"peer rename succeeded inside commit and was lost: "+c.Read(e.Id).Name);
                Check(c.ReadPayload(next).SequenceEqual(Payload(2)),"bad committed payload");
                var renamed=peer.Rename(e.Id,"retry");
                Fails<IOException>(()=>c.RestoreReloadRevision(next,e));
                Check(c.Read(e.Id).Name==renamed.Name,"rollback overwrote peer");
            });
            Test("rollback excludes nested writes, retirement and pruning its old target",c=>{
                var original=Save(c);var current=original;
                for(int i=2;i<=6;i++)current=c.Commit(current,Payload(i));
                var peer=new RunCatalog(c.RootPath);
                Directory.SetLastWriteTimeUtc(Path.Combine(RevisionRoot(c,original),original.Revision),DateTime.UnixEpoch);
                bool reached=false;
                beforeCatalogMove=()=>{
                    Fails<IOException>(()=>peer.Rename(current.Id,"nested"));
                    var competing=Task.Run(()=>{
                        Fails<IOException>(()=>peer.Retire(current.Id,current.Revision,"racing"));
                        peer.Prune(current);
                        Fails<IOException>(()=>peer.Rename(current.Id,"still held"));
                    });
                    Check(competing.Wait(5000),"rollback contender queued");reached=true;
                };
                c.RestoreReloadRevision(current,original);
                Check(reached && c.ReadPayload(original).SequenceEqual(Payload(1)),"rollback target pruned");
                var renamed=peer.Rename(original.Id,"after rollback");
                c.Prune(original);
                Check(CountRevisions(c,original)==6,"stale same-revision cleanup ran");
                c.Prune(renamed);
                Check(CountRevisions(c,original)<6 && c.ReadPayload(renamed).SequenceEqual(Payload(1)),"cleanup did not retry safely");
            });
        } finally { beforeCatalogMove=null;Hooks.Unpatch(method,patch); }
        Test("Prune preserves every revision of a run retired by a sibling's source",c=>{
            var peer=new RunCatalog(c.RootPath);
            foreach(bool retire in new[]{false,true}){
                var x=Save(c);
                for(int i=2;i<=6;i++)x=c.Commit(x,Payload(i)); // Six payloads, same act and floor.
                var snapshot=c.Read(x.Id);var dir=Path.Combine(c.RootPath,x.Id);
                var before=Tree(dir);Check(CountRevisions(c,x)==6,"fixture revisions");
                if(retire){
                    var y=Save(peer);
                    Check(y.Id!=x.Id && y.SourceKey==snapshot.SourceKey,"not sibling runs");
                    peer.Retire(y.Id,y.Revision,"ended");
                    Check(!Directory.Exists(Path.Combine(c.RootPath,y.Id)) && !c.IsRetired(x.Id,"") &&
                        c.IsRetired(x.Id,snapshot.SourceKey) && before.SequenceEqual(Tree(dir)),"Retire did not target only Y");
                }
                c.Prune(snapshot);
                var after=Tree(dir);int n=CountRevisions(c,x);
                Console.WriteLine($"PRUNE siblingRetired={retire} X={x.Id} head={snapshot.Revision} revisions=6->{n} removed=[{string.Join(';',before.Except(after))}] added=[{string.Join(';',after.Except(before))}]");
                Check(c.Read(x.Id).Revision==snapshot.Revision && c.ReadPayload(snapshot).SequenceEqual(Payload(6)),"current payload lost");
                if(retire)Check(n==6 && before.SequenceEqual(after),"Prune deleted history after same-source retirement");
                else Check(n is >=3 and <6,"live Prune control did not clean up");
            }
        });
        Test("stale metadata, source retirement and failed publish keep current head",c=>{
            var e=Save(c);var peer=new RunCatalog(c.RootPath);
            var staged=c.Stage(e,Payload(2));
            ManifestAs(c,e with {Floor=99});
            try { Fails<IOException>(()=>c.Publish(staged,e)); } finally { c.Discard(staged); }
            Check(c.Read(e.Id).Floor==99 && CountRevisions(c,e)==1,"stale metadata overwritten");
            var current=c.Read(e.Id);
            var other=Save(c);staged=c.Stage(current,Payload(2));
            peer.Retire(other.Id,other.Revision,"done");
            try { Fails<InvalidOperationException>(()=>c.Publish(staged,current)); } finally { c.Discard(staged); }
            Check(c.ReadPayload(current).SequenceEqual(Payload(1)) && CountRevisions(c,current)==1,"late publish after retirement");
        });
    }
}
