using HarmonyLib;
using Sts2LanCoop.Core;
using System.Reflection;
using MegaCrit.Sts2.Core.Multiplayer.Game;

static partial class Tests
{
    static T Field<T>(string name)=>(T)AccessTools.Field(PluginType,name).GetValue(null)!;
    static void SetField(string name,object? value)=>AccessTools.Field(PluginType,name).SetValue(null,value);
    static object RestartMode(string name)=>Enum.Parse(AccessTools.Inner(PluginType,"Restart"),name);
    static Task Decide(string mode="None")=>Invoke<Task>("Decide",mode!="None",RestartMode(mode),null);
    static void WaitDialog(Func<bool> ready)=>Check(SpinWait.SpinUntil(ready,5000),"decision timed out");
    static void FirstHostReloadTests(){
        Test("first host SL direct in each room; desync still prompts",c=>{
            SetField("options",Invoke<object>("ParseOptions","{}"));ActiveEntry=Save(c);starts=confirms=0;
            for(int i=0;i<2;i++){Invoke("NewSession");Decide().GetAwaiter().GetResult();}
            Check(starts==2&&confirms==0,"unexpected first prompt");
            Trusted=false;answer=Task.FromResult(false);
            try{Decide().GetAwaiter().GetResult();Check(starts==2&&confirms==1,"desync bypass");}
            finally{Trusted=true;answer=null;}
        });
    }
    static void OperationTests(){
        void Prompt(bool value)=>SetField("options",Invoke<object>("ParseOptions",value?"{\"ConfirmEvery\":true}":"{}"));
        FirstHostReloadTests();
        Test("optional revision-bound confirmation",c=>{
            Prompt(true);
            ActiveEntry=Save(c);Invoke("NewSession");starts=confirms=0;
            var dialog=new TaskCompletionSource<bool>();answer=dialog.Task;
            var pending=Decide(); WaitDialog(()=>confirms==1);
            ActiveEntry=Save(c,2,ActiveEntry);dialog.SetResult(true);pending.GetAwaiter().GetResult();
            Check(starts==0 && confirms==1,"changed revision started or prompted twice");
            answer=null;Decide().GetAwaiter().GetResult();Check(starts==1 && confirms==2,"fresh confirmation lost");
        });
        Test("duplicate reload, cancel, timeout, failure and retry",c=>{
            ActiveEntry=Save(c);Invoke("NewSession");starts=confirms=0;
            Prompt(true);var dialog=new TaskCompletionSource<bool>();answer=dialog.Task;
            var pending=Decide();for(int i=0;i<100;i++)Decide().GetAwaiter().GetResult();
            WaitDialog(()=>confirms==1);Check(confirms==1&&starts==0,"overlapping prompts");dialog.SetResult(false);pending.GetAwaiter().GetResult();
            Check(starts==0&&Field<object?>("decision")==null,"cancel leaked state");
            Prompt(false);answer=null;var gate=new TaskCompletionSource();reload=gate.Task;
            pending=Decide();for(int i=0;i<100;i++)Decide().GetAwaiter().GetResult();
            WaitDialog(()=>starts==1);Check(starts==1&&confirms==1,"repeated StartHost");Completed++;gate.SetResult();pending.GetAwaiter().GetResult();
            reload=null;for(int i=0;i<50;i++)Decide().GetAwaiter().GetResult();
            Check(starts==51&&confirms==1,"successful series");
            reload=Task.CompletedTask;Decide().GetAwaiter().GetResult();
            Check(Field<object?>("decision")==null,"failed reload blocked retry");
            reload=Task.FromException(new IOException("模拟重载失败"));Decide().GetAwaiter().GetResult();
            Check(confirms==1&&notice!.Contains("模拟重载失败"),"failure swallowed");
            reload=null;Decide().GetAwaiter().GetResult();Check(confirms==1,"failed attempt not retryable");
            timeout=true;Decide("Same").GetAwaiter().GetResult();timeout=false;
            Check(notice!.Contains("超时")&&Field<object?>("decision")==null,"timeout leaked");
            Check(!Invoke<bool>("TimedOut",1L,15000L)&&Invoke<bool>("TimedOut",1L,15001L),"timeout boundary");
            Decide().GetAwaiter().GetResult();Check(confirms==2,"timeout retry");
            Trusted=false;var before=starts;Decide("Random").GetAwaiter().GetResult();
            Check(starts==before&&notice!.Contains("失步"),"untrusted restart");Trusted=true;
            SetField("options",Invoke<object>("ParseOptions","{\"ConfirmEvery\":true}"));
            Decide().GetAwaiter().GetResult();Decide().GetAwaiter().GetResult();Check(confirms==4,"per-operation confirmation");
            SetField("options",Invoke<object>("ParseOptions","{}"));Invoke("NewSession");
        });
        RecoveryPreferenceTests();
        Test("host subscription lifetime and stale approval",c=>{
            ActiveEntry=Save(c);var saved=Field<object>("watched");var host=DispatchProxy.Create<INetHostGameService,InertHost>();
            for(int i=0;i<500;i++)Invoke("Watch",host);
            Check(((InertHost)host).Subscriptions==1,"duplicate network listener");
            Prompt(true);var reply=new TaskCompletionSource<bool>();answer=reply.Task;starts=0;Invoke("NewSession");var pending=Decide();
            Invoke("Unwatch");Invoke("NewSession");SetField("watched",saved);reply.SetResult(true);pending.GetAwaiter().GetResult();answer=null;
            Prompt(false);Check(((InertHost)host).Subscriptions==0&&starts==0,"stale subscription/confirmation");
        });
    }
}
