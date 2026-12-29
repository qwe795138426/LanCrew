using HarmonyLib;
using Sts2LanCoop.Core;

static partial class Tests
{
    sealed class Choice { public bool Leaving; }
    static object Record(string type,params object?[] args)=>Activator.CreateInstance(AccessTools.Inner(PluginType,type),args)!;
    static RunEntry? RecoveryFor(RunEntry e){
        bool active=Active;
        try{
            Active=false;
            return Invoke<RunEntry?>("RecoveryTarget",Catalog,Record("ExitMarker",Session,MarkerPath,e.Id,null));
        }finally{Active=active;}
    }
    static void LifecycleTests(){
        Test("same-run rebuild, lobby crash, failed restart and late callback",root=>{
            var e=Save(Scoped(root));File.WriteAllText(MarkerPath,e.Id);
            object Ticket()=>Record("ExitMarker",Session,MarkerPath,e.Id,null);
            void Finish(object ticket,string mode)=>Invoke("FinishRebuild",ticket,Enum.Parse(AccessTools.Inner(PluginType,"Restart"),mode));
            var previous=Ticket();Finish(previous,"Same");Check(RecoveryFor(e)?.Id==e.Id,"failed host removed marker");
            Invoke("NewSession");Finish(previous,"None");Check(RecoveryFor(e)?.Id==e.Id,"rebuild lobby crash");
            Invoke("NewSession");Finish(previous,"Random");Check(RecoveryFor(e)?.Id==e.Id,"old restart callback");
            previous=Ticket();Invoke("NewSession");Finish(previous,"Same");Check(!File.Exists(MarkerPath),"fresh start kept unrelated marker");
        });
        Test("defeat keep, retry, leave failure, stale session",root=>{
            var c=Scoped(root);var e=Save(c);var choice=new Choice();Active=false;
            object Ticket()=>Record("DefeatTicket",Session,c,e,choice);
            void Finish(object ticket,Task? task=null)=>Invoke<Task>("FinishDefeat",task??Task.CompletedTask,ticket).GetAwaiter().GetResult();
            try{
                Finish(Ticket());Check(State(e)=="Open","retry is not final");
                Pending=true;choice.Leaving=true;Finish(Ticket());Check(State(e)=="Open","failure still pending");
                Pending=false;Fails<IOException>(()=>Finish(Ticket(),Task.FromException(new IOException())));
                Check(State(e)=="Open","failed exit archived");
                var old=Ticket();Invoke("NewSession");Finish(old);Check(State(e)=="Open","stale exit archived");
                Finish(Ticket());Check(State(e)=="Defeat"&&Recent().Length==0,"keep defeat");
                Change(e,"Open");Check(Recent().Single().Id==e.Id,"defeat not recoverable");
            }finally{Active=true;Pending=false;}
        });
        Test("save exit waits for write, failures preserve marker, same-ID session guard",root=>{
            var e=Save(Scoped(root));var marker=MarkerPath;File.WriteAllText(marker,e.Id);
            Task Exit(Task? exit=null,Task? pending=null)=>Invoke<Task>("CompleteExit",exit??Task.CompletedTask,Record("ExitMarker",Session,marker,e.Id,pending));
            bool Present()=>File.Exists(marker)&&File.ReadAllText(marker)==e.Id;
            Exit().GetAwaiter().GetResult();Check(Present(),"still active");
            Active=false;
            try{
                Fails<IOException>(()=>Exit(Task.FromException(new IOException())).GetAwaiter().GetResult());
                Fails<IOException>(()=>Exit(null,Task.FromException(new IOException())).GetAwaiter().GetResult());
                Check(Present(),"failed save or exit removed marker");
                var old=new TaskCompletionSource();var delayed=Exit(old.Task);Invoke("NewSession");old.SetResult();delayed.GetAwaiter().GetResult();
                Check(Present(),"late callback removed marker for same ID");
                var write=new TaskCompletionSource();var complete=Exit(null,write.Task);Check(!complete.IsCompleted&&Present(),"pending save lost marker");
                write.SetResult();complete.GetAwaiter().GetResult();
                Check(!File.Exists(marker)&&Recent().Single().Id==e.Id,"normal save-exit should be resumable");
            }finally{Active=true;}
        });
        Test("disconnect backup follows pending save but ignores stale revision callback",root=>{
            var c=Scoped(root);var e=ActiveEntry=Save(c);var v=Vault(c);File.WriteAllText(MarkerPath,e.Id);
            long connection=(long)AccessTools.Field(PluginType,"connection").GetValue(null)!;
            Task OnLost(Task? waiting)=>Invoke<Task>("Checkpoint",connection,ActiveEntry,waiting);
            var write=new TaskCompletionSource();var checkpoint=OnLost(write.Task);
            Check(v.List().Single().PayloadHash==e.PayloadHash,"initial checkpoint missing");
            ActiveEntry=Save(c,2,e);write.SetResult();checkpoint.GetAwaiter().GetResult();
            Check(v.List().Count==2&&v.List().Any(copy=>copy.PayloadHash==ActiveEntry.PayloadHash),"new checkpoint missing");
            write=new TaskCompletionSource();checkpoint=OnLost(write.Task);Invoke("NewSession");ActiveEntry=Save(c,3,e);
            write.SetResult();checkpoint.GetAwaiter().GetResult();
            Check(v.List().Count==2&&File.ReadAllText(MarkerPath)==e.Id,"stale save crossed sessions");
            Check(!Invoke<bool>("Archived",c,ActiveEntry),"crash archived");
        });
    }
}
