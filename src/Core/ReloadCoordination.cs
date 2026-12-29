namespace Sts2LanCoop.Core;

// Scoped to one room. A sequence is consumed even when busy or throttled, so
// replaying a rejected request after a timeout cannot make it executable.
internal sealed class ReloadRequests
{
    private readonly Dictionary<ulong,int> seen=[];
    private long next;
    internal bool Accept(ReloadFrame frame, ulong sender, string session, ulong epoch, long now, bool admitted)
    {
        if(!admitted || sender<=1 || frame.Operation!="ask" || frame.Version!=3 || frame.Session!=session ||
           !Guid.TryParseExact(session,"N",out _) || frame.Epoch!=epoch || frame.Index<=seen.GetValueOrDefault(sender) ||
           frame.Request.Length!=0 || frame.Ending.Length!=0 || frame.Data.Length!=0 || frame.Slots.Length!=0 ||
           frame.RunId.Length!=0 || frame.Digest.Length!=0 || frame.Length!=0 || frame.Revision.Length!=0 || frame.Detail is not ("" or "desync") ||
           seen.Count>=3 && !seen.ContainsKey(sender))return false;
        seen[sender]=frame.Index;
        if(now<next)return false;
        next=now+5000;
        return true;
    }
}

// Progress never contributes a reply, changes the deadline or releases a barrier.
internal static class ReloadProgress
{
    private static readonly string[] Phases=["available","ready","checked","armed","built","loaded","state","verified","finished"];
    private static readonly string[] Labels=["检查全员前台与存档","校验保存点","提交前全员复核","清理旧场景","初始化对局","载入场景","读取各端实际状态","比对全员关键状态","确认完成"];
    internal static string? Text(string phase, HashSet<ulong> expected, ulong[] waiting, Func<ulong,string> name)
    {
        var index=Array.IndexOf(Phases,phase);
        if(index<0 || waiting.Length>expected.Count || waiting.Distinct().Count()!=waiting.Length || !expected.IsSupersetOf(waiting))return null;
        var line=$"快速 SL · {index+1}/{Phases.Length} {Labels[index]} · 已就绪 {expected.Count-waiting.Length}/{expected.Count}";
        return waiting.Length==0 ? line : line+"\n等待："+string.Join("、",waiting.Select(name));
    }
}
