using System.Security.Cryptography;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Transport;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// This coordinator owns only our LAN session. It never reconnects or assigns character slots.
internal static class QuickReload
{
    [Flags] private enum OpeningDiagnostics { None=0, Opening=1, Choice=2, Actions=4, Transition=8, PreverifyChange=16 }
    internal readonly record struct OpeningSample(string State, OpeningEvidence Evidence);
    private sealed class Attempt(ReloadFrame description, INetGameService service)
    {
        public readonly ReloadFrame Description = description;
        public readonly INetGameService Service = service;
        public readonly HashSet<ulong> Expected = description.Slots.ToHashSet();
        public readonly Dictionary<string, HashSet<ulong>> Replies = [];
        public readonly HashSet<string> Signals = [];
        public readonly CancellationTokenSource Stop = new();
        public readonly TransferPacer Pacer=new();
        public long TransferStart,NextReceiveReport;
        public bool Receiving, Verifying;
        // Started, reported, reviewed and frozen are distinct authorities. A new start
        // revokes the previous candidate even when its digest happens to be identical.
        public int Inspection, ReportedInspection, ReviewStarted, ReviewedInspection, FrozenInspection;
        public bool StateDirty;
        public bool VerificationStarted=>FrozenInspection!=0;
        public OpeningEvidence Evidence;
        public OpeningSample Frozen;
        public ulong NextOpeningCapture;
        public ulong OpeningDeadline, NextDiagnostic;
        public int DiagnosticCount;
        public string FailureKind="guard";
        public string FinalCheck="none"; // Fixed labels only, never player/exception data.
        public OpeningDiagnostics Observed;
        public string Round=>Inspection.ToString(System.Globalization.CultureInfo.InvariantCulture);
        public readonly Dictionary<ulong,string> Trust = [];
        public readonly Dictionary<ulong,string> States = [];
        public ulong[] People = [];
        public string ActualState = "";
        public bool LocalTrusted = RunStateTrust.Trusted;
        public readonly long TrustGeneration=RunStateTrust.DivergenceGeneration;
        public string Awaiting="available";
        public ulong Deadline = Time.GetTicksMsec() + 30000;
        public ReloadDownload? Download;
        public SerializableRun? Save;
        public byte[]? Bytes;
        public RunEntry? Entry, Published, RecoveryCopy;
        public bool Committed;
        public bool DropOldTraffic;
        public bool Recovering;
        public TaskCompletionSource<bool>? ExitRequest;
        public ulong RecoveryDeadline;
        public readonly HashSet<ulong> AbortReceipts=[];
        public bool ExitDisconnectRequested;
        public string Stage = "preflight";
        public ulong StageStarted = Time.GetTicksMsec();
        public void Ack(string stage, ulong id)
        {
            if (!Replies.TryGetValue(stage, out var ids)) Replies[stage] = ids = [];
            ids.Add(id);
        }
    }
    private static Attempt? _attempt, _lastCommitted;
    private static int _attemptNumber, _seenAttempt;
    private static bool _retryBlocked;
    private static Action? _retry;
    internal static bool CanRetry => _retry != null && !Busy;
    internal static void Retry() { var retry=_retry; _retry=null; retry?.Invoke(); }
    private static ReloadRequests requests=new();
    private static int requestNumber;
    private static bool _starting;
    private static CancellationTokenSource? _preparing;
    private static bool _pumping;
    private static readonly List<Task> StartupTasks = [];
    public static void TrackStartup(Task task) { if (LanSession.Active && !task.IsCompleted) StartupTasks.Add(task); }
    private static CancellationTokenSource _gameWaits = new();
    private static readonly AsyncLocal<CancellationToken> LoadingToken = new();
    public static void CheckLoadCancellation() => LoadingToken.Value.ThrowIfCancellationRequested();
    public static CancellationToken GameWaitToken => _gameWaits.Token;
    internal static bool InputIsolated => _attempt is { Committed:true };
    internal static bool OpeningOwned => _attempt is { Committed:true, Recovering:false };
    public static bool Busy => _attempt != null || _starting;
    public static ulong Epoch { get; private set; }
    public static bool SuppressCleanupDisconnect { get; private set; }
    public static INetGameService? PreservedService => _attempt?.Service;
    public static bool DropOldTraffic => _attempt?.DropOldTraffic == true;
    public static string? LastFailure { get; private set; }
    internal static string TransferStatus {get;private set;}="";
    private static int _generation;
    internal static int RoomGeneration => _generation;
    public static int Completed { get; private set; }
    public static void Reset()
    {
        requests=new();requestNumber=0;_attemptNumber=_seenAttempt=0;_retry=null;_retryBlocked=false;_lastCommitted=null;
        SaveLibrary.Ahead.Clear(); ReloadChoices.Reset();
        _generation++; TransferStatus=""; StartupTasks.Clear();
        // Detach all old owners before cancellation can synchronously enter a new room.
        var preparing=_preparing;var retired=_attempt;var waits=_gameWaits;
        _preparing=null;_attempt=null;_gameWaits=new();_starting=false;Epoch=0;
        SaveLibrary.FinishReload(false);
        LastFailure = null; Completed = 0; SuppressCleanupDisconnect = false; ReloadUi.Reset();
        LanCrew.Plugin.CancelPreview();
        if(preparing!=null)CancelForRecovery(preparing);
        if(retired!=null)CancelForRecovery(retired.Stop);
        retired?.ExitRequest?.TrySetResult(false);
        CancelForRecovery(waits);waits.Dispose();
    }
    public static string? BlockReason(bool ignoreBusy = false, string ending = "")
    {
        if (RunEndFlow.Pending && !RunEndFlow.CanRetry(ending)) return "本局已失败，请等待主机选择保留、读档重试或删除。";
        if (ending.Length > 0 && !RunEndFlow.CanRetry(ending)) return "失败处理已过期，请重新组队续玩。";
        if (LanCapability.QuickReloadBlockReason is { } blocked) return blocked;
        if (!LanSession.Active || !RunManager.Instance.IsInProgress) return "请先进入LAN多人对局。";
        if (!LanMobileLifecycle.Foreground) return "请将游戏切回前台后再快速SL。";
        if (_retryBlocked) return "未收到全员撤销回执，请保留存档后重新组队。";
        if (Busy && !ignoreBusy) return "快速SL正在进行。";
        if (SaveLibrary.Writing || SaveManager.Instance.CurrentRunSaveTask is { IsCompleted: false }) return "原版正在保存，请稍候再SL。";
        if (StartupTasks.Any(t=>!t.IsCompleted)) return "原版正在完成对局入场，请稍候再SL。";
        if (NGame.Instance?.Transition.InTransition != false || RunManager.Instance.IsCleaningUp) return "正在切换场景，请稍候。";
        if (AccessTools.Field(typeof(CombatStateSynchronizer), "_syncCompletionSource").GetValue(RunManager.Instance.CombatStateSynchronizer) is
            TaskCompletionSource pending && !pending.Task.IsCompleted) return "正在同步对局状态，请稍候再SL。";
        if (AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "QuickSL"))
            return "检测到外部QuickSL，请关闭其中一套重载功能并重启；本版内置SL需要禁用外部QuickSL。";
        return null;
    }
    public static void Request()
    {
        var blocked = BlockReason();
        if (blocked != null) { ReloadUi.Blocked(blocked); return; }
        if (LanSession.HostedService != null) _ = LanCrew.Plugin.RequestReload();
        else
        {
            Send(RunManager.Instance.NetService, 1, new() { Operation = "ask", Session = AdmissionTransport.Session, Epoch=Epoch,
                Index=checked(++requestNumber), Detail=RunStateTrust.Trusted?"":"desync" });
            LanCrew.Plugin.HudToast("已向主机申请全员快速SL。角色和昵称保持不变。");
        }
    }
    private static ulong[] RunIds() => RunManager.Instance.DebugOnlyGetState()!.Players.Select(p => p.NetId).Order().ToArray();
    private static void CheckHostPlayers(Attempt? attempt = null)
    {
        var service = attempt?.Service as NetHostGameService ?? LanSession.HostedService ?? throw new InvalidOperationException("主机连接不存在。");
        var expected = attempt?.Expected ?? RunIds().ToHashSet();
        if (expected.Count is < 2 or > 4 || !expected.SetEquals(service.NetHost!.ConnectedPeerIds.Append(1UL)) ||
            (RunManager.Instance.RunLobby != null && !expected.SetEquals(GameBuild.Connected(RunManager.Instance.RunLobby))))
            throw new InvalidOperationException("人数未到齐：必须原开局人数全部在线，不能缺人快速SL。");
        var people=AdmissionTransport.ReloadPeople(expected);
        if(attempt is {People.Length:>0} && !people.SequenceEqual(attempt.People))
        {
            attempt.FailureKind="identity";
            throw new IOException("准备期间玩家身份已变化，请重新组队。");
        }
        if (AdmissionTransport.ReloadBlockReason(expected) is { } blocked) throw new InvalidOperationException(blocked);
        if (attempt?.Description.Ending.Length > 0)
            RunEndFlow.RequireTeam(attempt.Description.Ending, attempt.Entry!, RunStorage.Key(attempt.Save!), attempt.Committed);
    }
    internal static void RequireEndingWrite(RunEntry pin, string source)
    {
        if (_attempt is not { Committed:true, Recovering:false } attempt || attempt.Description.Ending.Length == 0 ||
            attempt.Entry == null || !RunCatalog.SameRevision(pin, attempt.Entry) || attempt.Save == null ||
            RunStorage.Key(attempt.Save) != source || !attempt.Replies.TryGetValue("armed",out var ready) || !ready.SetEquals(attempt.Expected))
            throw new IOException("全员重试尚未就绪，未写入工作档。");
        RequireLive(attempt);
        CheckHostPlayers(attempt);
    }
    public static Task RetryEnding(string ending, VerifiedSave point, bool allowDiverged=false) => StartApproved(ending,point,allowDiverged:allowDiverged);
    internal static async Task StartApproved(string ending, VerifiedSave point, Action? checkPeer=null, bool allowDiverged=false)
    {
        Attempt? attempt = null;
        if (Busy) return;
        var generation=_generation;
        var session=AdmissionTransport.Session;
        var host=LanSession.HostedService;
        var trusted=RunStateTrust.Trusted;
        bool Current()=>generation==_generation && session==AdmissionTransport.Session && host!=null && host==LanSession.HostedService && LanSession.Active;
        using var preparing = _preparing = new CancellationTokenSource();
        _starting = true; LastFailure = null; _retry=null;
        try
        {
            if (BlockReason(ignoreBusy: true, ending: ending) is { } initialBlock) throw new InvalidOperationException(initialBlock);
            checkPeer?.Invoke();
            CheckHostPlayers(); ReloadUi.Progress("检查当前保存点……", cancel: null);
            // 手机主机与客机一样，先确认存档目录可写，再进入会清理当前场景的流程。
            LanMobileLifecycle.ProbeSaveAccess();
            SaveLibrary.CheckPoint(point,preparing.Token,ending.Length>0);
            if(!Current())return;
            var entry = point.Entry;
            var bytes = point.Bytes;
            if(bytes.Length is <=0 or >ReloadWire.MaximumSaveBytes)
                throw new InvalidDataException("保存点有变化或大小无效，请重新发起 SL。");
            var ids = RunIds();
            if (!ids.SequenceEqual(entry.Slots.Select(s => s.NativeId).Order())) throw new InvalidOperationException("当前角色与保存点不一致。");
            var description = new ReloadFrame { Operation = "probe", Session = AdmissionTransport.Session, Request = Guid.NewGuid().ToString("N"),
                Safety=1, AllowDiverged=allowDiverged, Index=checked(++_attemptNumber),
                Epoch = checked(Epoch + 1), RunId = entry.Id, Revision = entry.Revision, Digest = entry.PayloadHash, // The verified read checked this hash off the game thread.
                Length = bytes.Length, Slots = ids, Ending = ending };
            var candidate = new Attempt(description, LanSession.HostedService!) { Bytes = bytes, Entry = entry, Save = Decode(bytes, ids), People=AdmissionTransport.ReloadPeople(ids) };
            SaveLibrary.RequireSource(entry, candidate.Save);
            if (ending.Length > 0)
            {
                CheckHostPlayers(candidate);
                RequireRetrySlot();
            }
            _attempt = attempt = candidate; _starting = false;
            ReloadUi.Progress($"{entry.Name} · 准备数据 1/{ids.Length}", Cancel);
            Broadcast(attempt, description);
            AcceptStatus(attempt,1,"available",LocalStatus(attempt));
            await Everyone(attempt, "available");
            attempt.TransferStart=System.Environment.TickCount64;
            attempt.Awaiting="";
            attempt.Deadline=Time.GetTicksMsec()+TransferPacer.Window(bytes.Length);
            Broadcast(attempt, description with { Operation = "begin" });
            int index=0, count=(bytes.Length+ReloadWire.ChunkSize-1)/ReloadWire.ChunkSize;
            long nextReport=0;
            while(index<count)
            {
                RequireLive(attempt);
                CheckHostPlayers(attempt);
                var limit=attempt.Pacer.Next(LanCrew.Plugin.Slowest(attempt.Expected),attempt.Expected.Count-1);
                var start=System.Diagnostics.Stopwatch.GetTimestamp();
                for(int sent=0;sent<limit && index<count;sent++,index++)
                {
                    if(sent!=0 && System.Diagnostics.Stopwatch.GetTimestamp()-start>=ReceiveBudget.Ticks)break;
                    int offset=index*ReloadWire.ChunkSize;
                    BroadcastBytes(attempt,ReloadWire.EncodeChunk(description,index,bytes.AsSpan(offset,Math.Min(bytes.Length-offset,ReloadWire.ChunkSize))));
                }
                var now=System.Environment.TickCount64;
                if(index==count || now>=nextReport){
                    TransferStatus=$"SL 已发送 {index*100/count}% · 上限 {limit} 块/帧 · {now-attempt.TransferStart} ms";
                    ReloadUi.Progress(TransferStatus,Cancel);nextReport=now+200;
                }
                if(index<count)await Frame();
            }
            RequireLive(attempt);
            attempt.Awaiting="ready";
            Broadcast(attempt, description with { Operation = "prepare" }); attempt.Ack("ready", 1);
            await Everyone(attempt, "ready");
            TransferStatus=$"SL 发送至全员就绪 {System.Environment.TickCount64-attempt.TransferStart} ms";
            ReloadUi.Progress("全员就绪 · 正在复核保存点和队伍……",Cancel);
            await point.Recheck(attempt.Stop.Token);
            RequireLive(attempt); CheckHostPlayers(attempt);
            if (!Current() || trusted!=RunStateTrust.Trusted || !RunIds().SequenceEqual(ids)) throw new IOException("房间、同步状态或角色已变化，已取消快速 SL。");
            SaveLibrary.CheckPoint(point,attempt.Stop.Token,ending.Length>0);
            if (BlockReason(ignoreBusy: true, ending: ending) is { } blocked) throw new InvalidOperationException(blocked);
            if (SaveLibrary.ActiveEntry?.Revision != entry.Revision) throw new InvalidOperationException("准备期间原版更新了保存点，请重新发起SL。");
            if (ending.Length > 0) RequireRetrySlot();
            checkPeer?.Invoke();
            attempt.Awaiting="checked";
            Broadcast(attempt,description with {Operation="check"});
            AcceptStatus(attempt,1,"checked",LocalStatus(attempt));
            await Everyone(attempt,"checked");
            RequireLive(attempt);CheckHostPlayers(attempt);LocalStatus(attempt);
            SaveLibrary.CheckPoint(point,attempt.Stop.Token,ending.Length>0);
            checkPeer?.Invoke();
            // Persist an independently resumable copy before destroying the old scene.
            // A normal save after publication may advance/prune the original catalog branch.
            attempt.RecoveryCopy=await Task.Run(()=>LanCrew.Plugin.PreserveReloadPoint(point.Catalog,entry),attempt.Stop.Token);
            RequireLive(attempt);CheckHostPlayers(attempt);LocalStatus(attempt);
            SaveLibrary.CheckPoint(point,attempt.Stop.Token,ending.Length>0);
            checkPeer?.Invoke();
            SaveLibrary.HoldForReload(entry);
            attempt.Awaiting="armed";
            // The first commit send may succeed even if a later send throws. Never roll this back as pre-commit.
            attempt.Committed=true;attempt.DropOldTraffic=true;Epoch=attempt.Description.Epoch;
            Broadcast(attempt, description with { Operation = "commit" }); Commit(attempt);
            await Everyone(attempt, "armed"); Phase(attempt, "setup");
            await Everyone(attempt, "built"); Phase(attempt, "load");
            await Everyone(attempt, "loaded");
            // Re-collect only unverified candidates. Neither publication nor an acknowledged digest
            // can be retried/replaced. All rounds share one deadline inherited from the load stage.
            while(true){
                RequireLive(attempt);
                BeginInspection(attempt,checked(attempt.Inspection+1));
                attempt.Awaiting="state";
                Broadcast(attempt,description with {Operation="inspect",Detail=attempt.Round});
                await InspectState(attempt,attempt.Inspection);
                await Everyone(attempt,"state");
                // Every original member, including the host, must repeat the FULL
                // stable projection before we classify equality or divergence. A cheap
                // witness cannot detect RNG-only progress or same-size pile changes.
                attempt.Awaiting="reviewed";
                Broadcast(attempt,description with {Operation="review",Detail=attempt.Round});
                await ReviewState(attempt,attempt.Inspection);
                await Everyone(attempt,"reviewed");
                if(attempt.StateDirty){
                    Diagnostic(attempt,"preverify-change");continue;
                }
                if(attempt.States.Values.Distinct(StringComparer.Ordinal).Count()!=1){
                    attempt.FailureKind="cross-endpoint";
                    throw new IOException("全员实际状态不一致，已停止重载并保留恢复点。");
                }
                break;
            }
            attempt.Awaiting="verified";
            if(!VerifyState(attempt,attempt.ActualState))throw new IOException("本轮缺少完整候选复核。");
            Broadcast(attempt,description with {Operation="verify",State=attempt.Frozen.State,Detail=attempt.Round});
            await Everyone(attempt,"verified");
            attempt.FinalCheck="native-save";
            if (SaveManager.Instance.CurrentRunSaveTask is { } pending) await pending.WaitAsync(attempt.Stop.Token);
            RequireLive(attempt);
            if (SaveLibrary.LastError != null) throw new IOException("SL重载后的保存失败。", SaveLibrary.LastError);
            CheckHostPlayers(attempt);
            ReloadUi.Progress("全员载入 · 正在核验并归档……",null);
            RequireVerifiedState(attempt);
            attempt.FinalCheck="publish";
            await SaveLibrary.PublishReload(attempt.Stop.Token,()=>
            {
                RequireVerifiedState(attempt);
                if (ending.Length > 0) RequireRetrySlot();
            }, published=>attempt.Published=published);
            attempt.FinalCheck="post-publish";
            RequireLive(attempt);
            RequireVerifiedState(attempt);
            attempt.FinalCheck="receipts";
            attempt.Awaiting="finished";
            Broadcast(attempt, description with { Operation = "release",State=attempt.Frozen.State,Detail=attempt.Round }); attempt.Ack("finished", 1);
            await Everyone(attempt, "finished");
            RequireVerifiedState(attempt);
            Broadcast(attempt,description with {Operation="complete",State=attempt.Frozen.State,Detail=attempt.Round}); Succeed(attempt);
        }
        catch (Exception ex)
        {
            if (attempt != null)
            {
                var diagnostic=SaveLibrary.PublicationRefusal(ex);
                if(diagnostic is {} fault && attempt.FailureKind=="guard")
                    attempt.FailureKind=$"archive-{fault.Stage}-{fault.Reason}";
                // Never echo an OS, provider or mod exception from publication to peers or UI.
                var notice=diagnostic is {} d && attempt.FailureKind.StartsWith("archive-",StringComparison.Ordinal) ?
                    $"SL 归档未完成（{d.Stage}/{d.Reason}），请核对保存点。" : ex.Message;
                await Fail(attempt, notice, true, ex is TimeoutException);
            }
            else if(Current()) { LastFailure = ex.Message; ReloadUi.Notice(ex.Message); }
        }
        finally { if(generation==_generation && _preparing==preparing){_starting = false;_preparing=null;} }
    }
    private static void RequireRetrySlot()
    {
        if (RunStorage.Slot is not {} slot || slot.WorkingPath != SaveLibrary.WorkingPath || !slot.Exists || slot.HasConflict())
            throw new IOException("多人工作槽发生变化，请保留存档后返回大厅处理冲突。");
    }
    private static void RequireLive(Attempt attempt)
    {
        attempt.Stop.Token.ThrowIfCancellationRequested();
        if(attempt.TrustGeneration!=RunStateTrust.DivergenceGeneration){attempt.FailureKind="native-desync";throw new IOException("SL 期间出现新的失步，已保留恢复点。");}
        if(_attempt!=attempt || !LanSession.Active || attempt.Description.Session!=AdmissionTransport.Session || !attempt.Service.IsConnected)
            {attempt.FailureKind="connection";throw new OperationCanceledException("SL 连接已更换。");}
        if(Time.GetTicksMsec()>attempt.Deadline || attempt.OpeningDeadline!=0 && !attempt.VerificationStarted && Time.GetTicksMsec()>attempt.OpeningDeadline){
            attempt.FailureKind="timeout";throw new TimeoutException("SL 阶段等待超时，已保留恢复点。");
        }
    }
    private static async Task PrepareClient(Attempt attempt)
    {
        try
        {
            var bytes=await attempt.Download!.VerifyAsync(attempt.Stop.Token);
            RequireLive(attempt);
            attempt.Download=null;
            if(BlockReason(ignoreBusy:true,ending:attempt.Description.Ending) is {} blocked)throw new InvalidOperationException(blocked);
            attempt.Save=Decode(bytes,attempt.Expected);
            TransferStatus=$"SL 接收至校验就绪 {System.Environment.TickCount64-attempt.TransferStart} ms";
            ReloadUi.Progress("本机校验通过 · 等待房主复核保存点……",Cancel);
            Reply(attempt,"ready");
        }
        catch(Exception ex){await Fail(attempt,ex.Message,false,ex is TimeoutException);}
    }
    private static string LocalStatus(Attempt attempt)
    {
        if(BlockReason(ignoreBusy:true,ending:attempt.Description.Ending) is {} blocked)throw new IOException(blocked);
        if(!RunIds().SequenceEqual(attempt.Expected.Order()) || RunStateTrust.Trusted!=attempt.LocalTrusted || attempt.TrustGeneration!=RunStateTrust.DivergenceGeneration)
            throw new IOException("准备期间角色或同步状态已变化。");
        return RunStateTrust.Trusted?"trusted":"desync";
    }
    private static void AcceptStatus(Attempt attempt,ulong sender,string phase,string status)
    {
        if(status is not ("trusted" or "desync"))throw new InvalidDataException("队友缺少本机状态检查结果，请统一构建。");
        if(status=="desync" && !attempt.Description.AllowDiverged){RunStateTrust.Mark();throw new IOException("队友已失步，请重新发起并确认可信保存点。");}
        if(attempt.Trust.TryGetValue(sender,out var previous) && previous!=status)throw new IOException("队友同步状态在准备期间发生变化。");
        attempt.Trust[sender]=status;attempt.Ack(phase,sender);
    }
    private static bool CurrentInspection(Attempt attempt,int round)=>_attempt==attempt && !attempt.Stop.IsCancellationRequested &&
        !attempt.Recovering && !attempt.VerificationStarted && (round==0 || round==attempt.Inspection);
    private static void BeginInspection(Attempt attempt,int round)
    {
        attempt.Inspection=round;attempt.ReportedInspection=attempt.ReviewStarted=attempt.ReviewedInspection=0;
        attempt.ActualState="";attempt.Evidence=default;attempt.StateDirty=false;
        attempt.States.Clear();attempt.Replies.Remove("state");attempt.Replies.Remove("reviewed");
    }
    private static async Task InspectState(Attempt attempt,int round)
    {
        try {
            if(!attempt.Committed || !attempt.Signals.Contains("locally-loaded") || attempt.VerificationStarted)throw new IOException("本机尚未加载完成或已开始核验。");
            var candidate=await WaitForOpening(attempt,round);
            // The await may return after another round (or a freeze/cancel). Never
            // mutate shared witnesses or issue a receipt before this ownership fence.
            if(!CurrentInspection(attempt,round) || candidate is not {} sample)return;
            RequireLive(attempt);
            attempt.ActualState=sample.State;attempt.Evidence=sample.Evidence;
            attempt.States[LanSession.LocalId]=sample.State;
            attempt.ReportedInspection=round;
            Reply(attempt,"state");
        }catch(Exception ex){if(CurrentInspection(attempt,round))await Fail(attempt,ex.Message,attempt.Service is NetHostGameService,ex is TimeoutException);}
    }
    private static async Task ReviewState(Attempt attempt,int round)
    {
        if(!CurrentInspection(attempt,round) || attempt.ReportedInspection!=round || attempt.ReviewStarted==round)return;
        attempt.ReviewStarted=round;
        try {
            var candidate=await WaitForOpening(attempt,round);
            if(!CurrentInspection(attempt,round) || candidate is not {} sample)return;
            RequireLive(attempt);
            if(attempt.StateDirty || sample.State!=attempt.ActualState || sample.Evidence!=attempt.Evidence){
                attempt.StateDirty=true;Diagnostic(attempt,"preverify-change");
                if(attempt.Service is NetHostGameService)attempt.Ack("reviewed",1);
                else Send(attempt.Service,1,attempt.Description with {Operation="reviewed",Detail="wait:"+attempt.Round});
                return;
            }
            attempt.ReviewedInspection=round;Reply(attempt,"reviewed");
        }catch(Exception ex){if(CurrentInspection(attempt,round))await Fail(attempt,ex.Message,attempt.Service is NetHostGameService,ex is TimeoutException);}
    }
    private static bool VerifyState(Attempt attempt,string expected)
    {
        RequireLive(attempt);
        // Ignore early/duplicate verify: no reusable previous-round authorization and
        // no deadline refresh. Only the first valid receipt consumes this candidate.
        if(attempt.VerificationStarted || attempt.ReportedInspection!=attempt.Inspection ||
            attempt.ReviewedInspection!=attempt.Inspection || attempt.Inspection==0)return false;
        if(attempt.Service is NetHostGameService &&
            (!attempt.Replies.TryGetValue("reviewed",out var reviewed) || !reviewed.SetEquals(attempt.Expected) ||
             !attempt.Expected.SetEquals(attempt.States.Keys)))return false;
        var evidence=ReloadOpening.Read();
        if(attempt.StateDirty || !evidence.Ready || attempt.Evidence!=evidence ||
            attempt.ActualState.Length!=64 || expected!=attempt.ActualState || ReloadStateCheck.Capture(attempt.Expected)!=expected){
            attempt.FailureKind="verification-change";
            throw new IOException("重载后的实际状态核对失败，已保留恢复点。");
        }
        attempt.Frozen=new(attempt.ActualState,attempt.Evidence);attempt.FrozenInspection=attempt.Inspection;
        attempt.Deadline=Time.GetTicksMsec()+30000;
        attempt.Signals.Add("state-verified");Reply(attempt,"verified");return true;
    }
    private static void ObserveCandidate(Attempt attempt)
    {
        if(attempt.ReportedInspection!=attempt.Inspection || attempt.ActualState.Length==0 || attempt.StateDirty || attempt.VerificationStarted || attempt.Recovering)return;
        if(ReloadOpening.Read()==attempt.Evidence)return;
        attempt.StateDirty=true;Diagnostic(attempt,"preverify-change");
        if(attempt.Service is NetClientGameService)
            Send(attempt.Service,1,attempt.Description with {Operation="state",Detail="wait:"+attempt.Round});
    }
    private static bool SameDescription(ReloadFrame a,ReloadFrame b)=>a.Safety==1 && a.Index==b.Index && a.RunId==b.RunId &&
        a.Revision==b.Revision && a.Digest==b.Digest && a.Length==b.Length && a.Ending==b.Ending &&
        a.AllowDiverged==b.AllowDiverged && a.Slots.SequenceEqual(b.Slots);
    private static SerializableRun Decode(byte[] bytes, IEnumerable<ulong> expected)
    {
        var save = SaveLibrary.Decode(bytes, attachExtensions: true);
        if (save.GameMode != GameMode.Standard || !expected.Order().SequenceEqual(save.Players.Select(p => p.NetId).Order()) ||
            !save.Players.Any(p => p.NetId == LanSession.LocalId)) throw new InvalidDataException("SL存档角色集合不匹配。");
        return RunManager.CanonicalizeSave(save, LanSession.LocalId);
    }
    // End drops the binding without Reset. Only the exact uncommitted owner can
    // be retired here; a replacement or a committed world owns its own cleanup.
    private static bool CancelPreflight(Attempt pending)
    {
        pending.Recovering=true;
        CancelForRecovery(pending.Stop);
        if(_attempt!=pending || pending.Committed)return false;
        pending.Download=null;
        if(LanSession.Active)return true;
        _attempt=null;
        ReloadUi.Hide();
        return false;
    }
    public static void Receive(INetGameService service, ulong sender, ReloadFrame frame)
    {
        if (!LanSession.Active || frame.Session != AdmissionTransport.Session) return;
        var host = service is NetHostGameService;
        if ((host && (!ReferenceEquals(service,LanSession.HostedService) || LanSession.HostedService?.NetHost?.ConnectedPeerIds.Contains(sender)!=true)) ||
            (!host && (sender!=1 || service is not NetClientGameService || !ReferenceEquals(service,LanSession.ClientService)))) return;
        try
        {
            if (RoomDeparture.Receive(service,sender,frame) || RunEndFlow.Receive(service, sender, frame)) return;
            if (host && frame.Operation == "ask")
            {
                var grant=AdmissionTransport.ReloadGuest(sender);
                if(!requests.Accept(frame,sender,AdmissionTransport.Session,Epoch,System.Environment.TickCount64,grant!=null))return;
                if(Busy || LanCrew.Plugin.Deciding)return;
                if(BlockReason() is {} blocked) { Send(service,sender,frame with { Operation="notice", Detail=blocked });return; }
                var ids=RunIds();
                if(!ids.Contains(sender))return;
                var people=AdmissionTransport.ReloadPeople(ids);
                void RequirePeer()
                {
                    if(!LanSession.Active || !ReferenceEquals(service,LanSession.HostedService) || !service.IsConnected ||
                       !ReferenceEquals(service,RunManager.Instance.NetService) || frame.Session!=AdmissionTransport.Session || frame.Epoch!=Epoch ||
                       !ReferenceEquals(grant,AdmissionTransport.ReloadGuest(sender)) || !ids.SequenceEqual(RunIds()) ||
                       !people.SequenceEqual(AdmissionTransport.ReloadPeople(ids)))
                        throw new IOException("队友或房间发生变化，请重新申请快速 SL。");
                    CheckHostPlayers();
                }
                RequirePeer();
                void Decline()=>Send(service,sender,frame with {Operation="notice", Detail="房主拒绝了本次快速 SL 申请。"});
                _=LanCrew.Plugin.RequestPeerReload(new(grant!.Name,RequirePeer,Decline,frame.Detail=="desync"));
                return;
            }
            if (!host && frame.Operation=="notice") {
                if (!Busy && frame.Epoch==Epoch && frame.Index==requestNumber) {
                    if(frame.Detail=="房主拒绝了本次快速 SL 申请。")LanCrew.Plugin.HudToast(frame.Detail);
                    else ReloadUi.Blocked(frame.Detail);
                }
                return;
            }
            if(!host && frame.Operation=="rollback")
            {
                if(frame.Safety!=1 || frame.Index<=0 || !Guid.TryParseExact(frame.Request,"N",out _) || frame.Epoch!=Epoch+1)return;
                if(_attempt is {} retired){
                    if(retired.Committed || retired.Description.Request!=frame.Request || !ReferenceEquals(retired.Service,service) ||
                        !SameDescription(frame,retired.Description))return;
                    if(!CancelPreflight(retired) || frame.Session!=AdmissionTransport.Session)return;
                    _attempt=null;
                    service.SetGameLoading(false);
                    ReloadUi.Notice("房主已撤销本次 SL，当前对局保持运行。");
                }
                // A lost receipt may cause a duplicate. Acknowledge an idle seat
                // without resetting unrelated loading state or reopening a notice.
                _seenAttempt=Math.Max(_seenAttempt,frame.Index);
                Send(service,1,frame with {Operation="rolled-back"});return;
            }
            if (!host && frame.Operation == "probe")
            {
                if (_attempt!=null || frame.Index<=_seenAttempt)return;
                if(frame.Safety!=1)throw new InvalidDataException("队友未支持全员状态核对，请统一构建。");
                if(!Guid.TryParseExact(frame.Request,"N",out _)) throw new InvalidDataException("SL 请求编号无效。");
                var blocked = BlockReason(ending: frame.Ending);
                if (blocked != null) throw new InvalidOperationException(blocked);
                if (frame.Epoch != Epoch + 1 || frame.Slots.Distinct().Count()!=frame.Slots.Length || !RunIds().SequenceEqual(frame.Slots.Order())) throw new InvalidDataException("SL人数或加载代次不一致。");
                LanMobileLifecycle.ProbeSaveAccess();
                _seenAttempt=frame.Index;
                _attempt = new(frame, service) { Download = new(frame.Length, frame.Digest) };
                LastFailure = null; ReloadUi.Progress("等待全员前台与存档检查……", Cancel);
                LocalStatus(_attempt);Reply(_attempt, "available"); return;
            }
            // A final failure still owns this epoch, even if the next preflight has started.
            // Only a completed commit can be revived; cancelled requests never enter this path.
            if(frame.Operation=="failed" && _lastCommitted is {} completed &&
                completed.Description.Request==frame.Request && completed.Description.Epoch==frame.Epoch && Epoch==frame.Epoch &&
                ReferenceEquals(completed.Service,service) && completed.Expected.Contains(sender))
            {
                if(!SameDescription(frame,completed.Description) || _attempt is {Committed:true})return;
                var pending=_attempt;
                var generation=_generation;
                // Cancellation runs extension callbacks synchronously. Never let a throwing
                // callback strand preflight, or a replacement room inherit this failure.
                bool StillOwnsFailure()=>generation==_generation && _lastCommitted==completed &&
                    _attempt==pending && pending?.Committed!=true && Epoch==frame.Epoch &&
                    LanSession.Active && frame.Session==AdmissionTransport.Session &&
                    (host?ReferenceEquals(service,LanSession.HostedService):ReferenceEquals(service,LanSession.ClientService));
                if(_preparing is {} prep){
                    CancelForRecovery(prep);
                    if(!StillOwnsFailure()){
                        if(!LanSession.Active && generation==_generation && pending is {Committed:false} && _attempt==pending)
                            CancelPreflight(pending);
                        return;
                    }
                }
                _retry=null;
                if(pending!=null && (!CancelPreflight(pending) || !StillOwnsFailure()))return;
                _lastCommitted=null;_attempt=completed;
                if(host && pending!=null){
                    try{Broadcast(pending,pending.Description with {Operation="rollback"});}
                    catch(Exception ex){GD.PushWarning("[LanCrew] 后续预检撤销未送达："+ex.GetType().Name);}
                }
            }
            var attempt = _attempt;
            if (attempt == null || attempt.Description.Request != frame.Request || attempt.Description.Epoch != frame.Epoch || !ReferenceEquals(attempt.Service,service)) return;
            if(!attempt.Expected.Contains(sender))return;
            if(frame.Operation=="failed-ack"){
                if(host && attempt.Recovering && attempt.Committed && SameDescription(frame,attempt.Description))attempt.AbortReceipts.Add(sender);
                return;
            }
            if(!host && attempt.Committed && frame.Operation=="failed" && SameDescription(frame,attempt.Description)){
                // Receipt only, not a claim that cleanup or recovery has finished.
                try { Send(service,1,attempt.Description with{Operation="failed-ack"}); }
                catch(Exception ex){GD.PushWarning("[LanCrew] SL abort receipt unavailable: "+ex.GetType().Name);}
            }
            if(attempt.Recovering){
                if(host && !attempt.Committed && frame.Operation=="rolled-back" && SameDescription(frame,attempt.Description))attempt.Ack("rolled-back",sender);
                return;
            }
            if(frame.Operation is not ("chunk" or "progress") && !SameDescription(frame,attempt.Description))throw new InvalidDataException("SL 控制包与本次保存点不一致。");
            if (frame.Operation == "failed") { _ = Fail(attempt, "队友未完成 SL，请检查全员状态后重试。", host, frame.State=="timeout"); return; }
            if (host)
            {
                // A light invalidation can arrive while the full review is pending.
                // It never fills a missing review receipt or extends the opening window.
                if(frame.Operation=="state" && frame.Detail=="wait:"+attempt.Round && frame.State.Length==0 && !attempt.VerificationStarted){
                    attempt.StateDirty=true;Diagnostic(attempt,"preverify-change");return;
                }
                if (frame.Operation==attempt.Awaiting){
                    if(frame.Operation is "available" or "checked")AcceptStatus(attempt,sender,frame.Operation,frame.Detail);
                    else if(frame.Operation is "state" or "reviewed"){
                        if(frame.Operation=="reviewed" && frame.Detail=="wait:"+attempt.Round && frame.State.Length==0 && !attempt.VerificationStarted){
                            attempt.StateDirty=true;attempt.Ack("reviewed",sender);Diagnostic(attempt,"preverify-change");return;
                        }
                        if(frame.Detail!=attempt.Round || attempt.VerificationStarted)return;
                        if(frame.State.Length!=64 || !frame.State.All(char.IsAsciiHexDigit))throw new InvalidDataException("队友实际状态报告无效。");
                        if(frame.Operation=="reviewed"){
                            if(!attempt.States.TryGetValue(sender,out var original))throw new InvalidDataException("本轮缺少队友状态候选。");
                            if(original!=frame.State){attempt.StateDirty=true;Diagnostic(attempt,"preverify-change");}
                        }else if(attempt.States.TryGetValue(sender,out var previous) && previous!=frame.State){
                            attempt.StateDirty=true;Diagnostic(attempt,"preverify-change");
                        }else attempt.States[sender]=frame.State;
                        attempt.Ack(frame.Operation,sender);
                    }else if(frame.Operation is "verified" or "finished"){
                        if(frame.Detail!=attempt.Round)return;
                        if(!attempt.VerificationStarted || frame.State!=attempt.Frozen.State || frame.State.Length!=64)throw new IOException("队友实际状态核对未通过。");
                        attempt.Ack(frame.Operation,sender);
                    }else attempt.Ack(frame.Operation, sender);
                }
                return;
            }
            switch (frame.Operation)
            {
                case "progress":
                    if(ReloadProgress.Text(frame.Detail,attempt.Expected,frame.Slots,PlayerName) is {} text)
                        ReloadUi.Progress(text,attempt.Committed?null:Cancel);
                    break;
                case "begin":
                    RequireLive(attempt); // Check the previous window before a transition can renew it.
                    if(attempt.Receiving || attempt.Verifying)throw new InvalidDataException("重复开始 SL 传输。");
                    attempt.TransferStart=System.Environment.TickCount64;
                    attempt.Receiving=true;attempt.Deadline=Time.GetTicksMsec()+TransferPacer.Window(attempt.Description.Length);
                    ReloadUi.Progress("接收主机保存点……", Cancel); break;
                case "chunk":
                    if(!attempt.Receiving)throw new InvalidDataException("SL 分块顺序无效。");
                    attempt.Download!.Add(frame.Index, frame.Data);
                    long receivedAt=System.Environment.TickCount64;
                    if(receivedAt>=attempt.NextReceiveReport || attempt.Download.Percent==100){
                        TransferStatus=$"SL 已接收 {attempt.Download.Percent}% · {receivedAt-attempt.TransferStart} ms";
                        ReloadUi.Progress(TransferStatus,Cancel);attempt.NextReceiveReport=receivedAt+200;
                    }
                    break;
                case "prepare":
                    RequireLive(attempt);
                    if(!attempt.Receiving)throw new InvalidDataException("SL 尚未开始传输。");
                    attempt.Receiving=false;attempt.Verifying=true;attempt.Deadline=Time.GetTicksMsec()+30000;
                    ReloadUi.Progress("正在校验接收的保存点……",Cancel);
                    _=PrepareClient(attempt); break;
                case "check":
                    if(attempt.Save==null || attempt.Committed)throw new IOException("尚未完成保存点检查。");
                    LocalStatus(attempt);attempt.Signals.Add("checked");Reply(attempt,"checked");break;
                case "commit":
                    // Receiving commit is irrevocable even if the final local check fails.
                    attempt.Committed=true;
                    RequireLive(attempt);
                    if(!attempt.Signals.Contains("checked"))throw new IOException("未收到全员提交前复核。");
                    LocalStatus(attempt);
                    if (attempt.Save == null || attempt.Signals.Contains("committed")) throw new InvalidOperationException("SL执行顺序无效。");
                    Commit(attempt); break;
                case "setup": case "load":
                    RequireLive(attempt);
                    if(!attempt.Committed || (frame.Operation=="load" && !attempt.Signals.Contains("setup")))throw new InvalidDataException("SL 屏障顺序无效。");
                    if(attempt.Signals.Add(frame.Operation))attempt.Deadline = Time.GetTicksMsec() + 30000; break;
                case "inspect":
                    RequireLive(attempt);
                    if(!int.TryParse(frame.Detail,out var round) || round<=attempt.Inspection || round>1000)break;
                    if(attempt.VerificationStarted)throw new IOException("已核验的状态不能重新采集。");
                    BeginInspection(attempt,round);_ = InspectState(attempt,round);break;
                case "review":
                    RequireLive(attempt);
                    if(frame.Detail==attempt.Round)_ = ReviewState(attempt,attempt.Inspection);break;
                case "verify":
                    RequireLive(attempt);
                    if(frame.Detail!=attempt.Round || attempt.Inspection==0)throw new IOException("核验轮次无效。");
                    VerifyState(attempt,frame.State);break;
                case "release":
                    RequireVerifiedState(attempt);
                    if(frame.Detail!=attempt.Round || frame.State!=attempt.Frozen.State)throw new IOException("尚未完成跨端状态核对。");
                    attempt.Signals.Add("released");Reply(attempt,"finished");break;
                case "complete":
                    if(!attempt.Signals.Contains("released") || frame.Detail!=attempt.Round || frame.State!=attempt.Frozen.State)throw new IOException("全员完成屏障无效。");
                    Succeed(attempt);break;
            }
        }
        catch (Exception ex)
        {
            if (_attempt is { } attempt) _ = Fail(attempt, ex.Message, host, ex is TimeoutException);
            else if (!host)
                Send(service, 1, frame with { Operation = "failed", Data = [], Detail = "SL 准备未完成。", State=ex is TimeoutException?"timeout":"" });
        }
    }
    private static void Commit(Attempt attempt)
    {
        RecordStage(attempt, "commit"); ReloadChoices.Reset();
        attempt.Signals.Add("committed");attempt.Committed = true; attempt.DropOldTraffic = true; Epoch = attempt.Description.Epoch;
        attempt.Deadline = Time.GetTicksMsec() + 30000;
        ReloadUi.Progress("全员重新载入……角色保持不变", null);
        _ = ReloadLocally(attempt);
    }
    private static void ClearScene(RunManager manager, INetGameService service)
    {
        manager.ActionExecutor.Cancel(); manager.ActionQueueSet.Reset();
        service.SetGameLoading(true); service.SetBufferMessages(true);
        foreach (var property in new[] { "CombatStateSynchronizer", "EventSynchronizer", "OneOffSynchronizer", "InputSynchronizer" })
            (AccessTools.Property(typeof(RunManager), property)?.GetValue(manager) as IDisposable)?.Dispose();
        SuppressCleanupDisconnect = true;
        try { manager.CleanUp(); } finally { SuppressCleanupDisconnect = false; }
    }
    private static void BindScene(LoadRunLobby lobby)
    {
        NGame.Instance!.RemoteCursorContainer.Initialize(lobby.InputSynchronizer,GameBuild.Connected(lobby));
        NGame.Instance.ReactionContainer.InitializeNetworking(lobby.NetService);
    }
    private static Task LoadScene(RunState state, SerializableRun save) => NGame.Instance!.LoadRun(state, save.PreFinishedRoom);
    private static async Task ReloadLocally(Attempt attempt)
    {
        LoadRunLobby? lobby = null;
        try
        {
            var manager = RunManager.Instance;
            var oldWaits = _gameWaits; _gameWaits = new();
            try { oldWaits.Cancel(); } finally { oldWaits.Dispose(); }
            // A wait continuation can disconnect, fail the attempt or replace the room.
            // Check before touching the shared action queue, not just after CleanUp.
            if(_attempt!=attempt || attempt.Recovering)return;
            RequireLive(attempt);
            ClearScene(manager, attempt.Service);
            attempt.Stop.Token.ThrowIfCancellationRequested();
            var state = RunState.FromSerializable(attempt.Save!);
            lobby = new LoadRunLobby(attempt.Service, GameBuild.ReloadListener(reason=>{if(_attempt==attempt)_=Fail(attempt,reason,attempt.Service is NetHostGameService);}), attempt.Save!);
            GameBuild.AddReloadPlayers(lobby,attempt.Expected);
            BindScene(lobby);
            Reply(attempt, "armed"); await Signal(attempt, "setup");
            attempt.DropOldTraffic = false;
            LoadingToken.Value = attempt.Stop.Token;
            var retrying = attempt.Service is NetHostGameService && attempt.Description.Ending.Length > 0;
            var previous = lobby.Run.NumReloads;
            if (retrying)
            {
                RequireEndingWrite(attempt.Entry!, RunStorage.Key(lobby.Run));
                RequireRetrySlot();
            }
            await manager.SetUpSavedMultiplayer(state, lobby);
            attempt.Stop.Token.ThrowIfCancellationRequested();
            if (retrying)
            {
                SaveLibrary.RequireReloadCount(lobby.Run, previous);
                RequireRetrySlot();
            }
            Reply(attempt, "built"); await Signal(attempt, "load");
            await LoadScene(state, attempt.Save!);
            attempt.Stop.Token.ThrowIfCancellationRequested();
            lobby.CleanUp(false); lobby = null;
            // LoadRun returns while combat setup, opening draws and powers can still
            // change the world. Neither side may advertise loaded during those hooks.
            if(await WaitForOpening(attempt,0) is null)return;
            RequireLive(attempt);
            if (!attempt.Expected.SetEquals(state.Players.Select(p => p.NetId))) throw new InvalidDataException("SL后角色不一致。");
            attempt.Signals.Add("locally-loaded"); Reply(attempt, "loaded");
            if(attempt.Service is NetClientGameService)ReloadUi.Progress("本机载入完成 · 等待全员及房主归档……",null);
        }
        catch (Exception ex) { await Fail(attempt, ex.Message, attempt.Service is NetHostGameService, ex is TimeoutException); }
        finally { LoadingToken.Value = default; lobby?.CleanUp(false); }
    }
    private static async Task<OpeningSample?> WaitForOpening(Attempt attempt,int round)
    {
        if(!CurrentInspection(attempt,round))return null;
        RequireLive(attempt);
        if(attempt.OpeningDeadline==0)attempt.OpeningDeadline=attempt.Deadline;
        Diagnostic(attempt,"opening-wait");
        ReloadUi.Progress("等待开场稳定；如有原生选择，请先完成选择……",null);
        OpeningEvidence previous=default;int stable=0;ulong since=0;
        string? candidate=null;
        while(true){
            await Frame();
            if(!CurrentInspection(attempt,round))return null;
            RequireLive(attempt);
            var now=Time.GetTicksMsec();var evidence=ReloadOpening.Read();
            if(!evidence.Ready || evidence!=previous){
                if(candidate!=null)Diagnostic(attempt,"preverify-change");
                stable=0;since=now;candidate=null;previous=evidence;
                Diagnostic(attempt,evidence.Kind switch {
                    OpeningKind.Choice=>"opening-choice",OpeningKind.Actions=>"opening-actions",
                    OpeningKind.Transition=>"opening-transition",_=>"opening-phase"});
                continue;
            }
            // Both elapsed quiet evidence AND distinct frames; not a blind sleep, not a single PlayPhase.
            if(++stable<6 || now-since<150 || now<attempt.NextOpeningCapture)continue;
            attempt.NextOpeningCapture=now+250; // <=4 opening captures/sec across all rounds/reviews
            var actual=ReloadStateCheck.Capture(attempt.Expected);
            if(!CurrentInspection(attempt,round))return null;
            RequireLive(attempt);
            if(ReloadOpening.Read()!=evidence){stable=0;since=now;candidate=null;continue;}
            if(candidate==actual)return new(actual,evidence);
            if(candidate!=null){Diagnostic(attempt,"preverify-change");stable=0;since=now;}
            candidate=actual;
        }
    }
    private static void Reply(Attempt attempt, string phase)
    {
        // Native divergence can leave the captured world unchanged. Never acknowledge
        // readiness or success on the strength of the state digest alone.
        RequireLive(attempt);
        RecordStage(attempt, phase);
        if (attempt.Service is NetHostGameService) attempt.Ack(phase, 1);
        else Send(attempt.Service, 1, attempt.Description with { Operation = phase, Data = [], State=attempt.VerificationStarted?attempt.Frozen.State:attempt.ActualState, Detail=phase is "available" or "checked" ? LocalStatus(attempt) : phase is "state" or "reviewed" or "verified" or "finished" ? attempt.Round : "" });
    }
    private static void Phase(Attempt attempt, string phase)
    {
        RecordStage(attempt, phase);
        attempt.Awaiting=phase=="setup"?"built":"loaded";
        attempt.Signals.Add(phase); attempt.Deadline = Time.GetTicksMsec() + 30000;
        if(phase=="load")attempt.OpeningDeadline=attempt.Deadline;
        Broadcast(attempt, attempt.Description with { Operation = phase });
    }
    private static async Task Signal(Attempt attempt, string phase)
    {
        while (!attempt.Signals.Contains(phase)) { RequireLive(attempt); await Frame(); }
        RequireLive(attempt);
    }
    private static string PlayerName(ulong id)=>AdmissionTransport.Name(id) ?? (id==1?"房主":id.ToString());
    private static async Task Everyone(Attempt attempt, string phase)
    {
        if(attempt.OpeningDeadline==0 && !attempt.VerificationStarted)attempt.Deadline = Time.GetTicksMsec() + 30000;
        // Full review is a sub-barrier of state inspection; reuse the existing UI
        // progress vocabulary rather than passing an unknown/null label to Godot.
        var progressPhase=phase=="reviewed"?"state":phase;
        long refresh=0;int reported=-1;
        while (!attempt.Replies.TryGetValue(phase, out var ids) || !attempt.Expected.SetEquals(ids))
        {
            RequireLive(attempt);ObserveCandidate(attempt);
            if(System.Environment.TickCount64<refresh){await Frame();continue;}
            refresh=System.Environment.TickCount64+150;
            CheckHostPlayers(attempt);
            if(reported!=(ids?.Count??0))
            {
                reported=ids?.Count??0;
                var waiting=attempt.Expected.Except(ids??[]).Order().ToArray();
                ReloadUi.Progress(ReloadProgress.Text(progressPhase,attempt.Expected,waiting,PlayerName)!,attempt.Committed?null:Cancel);
                if(phase!="finished")Broadcast(attempt,attempt.Description with {Operation="progress",Detail=progressPhase,Slots=waiting});
            }
            await Frame();
        }
        RequireLive(attempt);
    }
    private static void Broadcast(Attempt attempt, ReloadFrame frame) => BroadcastBytes(attempt,ReloadWire.Encode(frame));
    private static void BroadcastBytes(Attempt attempt,byte[] bytes)
    {
        var transport=((NetHostGameService)attempt.Service).NetHost!;
        foreach(var id in attempt.Expected)if(id!=1)transport.SendMessageToClient(id,bytes,bytes.Length,NetTransferMode.Reliable);
    }
    internal static void Send(INetGameService service, ulong target, ReloadFrame frame)
    {
        var bytes = ReloadWire.Encode(frame);
        if (service is NetHostGameService host) host.NetHost!.SendMessageToClient(target, bytes, bytes.Length, NetTransferMode.Reliable);
        else if (service is NetClientGameService client) client.NetClient!.SendMessageToHost(bytes, bytes.Length, NetTransferMode.Reliable);
    }
    public static void Cancel()
    {
        if (_attempt is { Committed: false } attempt) _ = Fail(attempt, "快速SL已取消。", attempt.Service is NetHostGameService);
        else if(_starting) _preparing?.Cancel();
        else if(_attempt==null) LanCrew.Plugin.CancelPreview();
    }
    public static void OnBackgrounded()
    {
        if (_attempt is { } attempt) _ = Fail(attempt, "有玩家将游戏切至后台，本次SL停止。", attempt.Service is NetHostGameService);
    }
    private static async Task<bool> Rollback(Attempt attempt)
    {
        attempt.Ack("rolled-back",1);
        var deadline=Time.GetTicksMsec()+5000;
        try {
            var undo=attempt.Description with {Operation="rollback"};
            var received=attempt.Replies["rolled-back"];
            bool Current()=>_attempt==attempt && !attempt.Committed && LanSession.Active &&
                ReferenceEquals(attempt.Service,LanSession.HostedService) && attempt.Service.IsConnected &&
                attempt.Description.Session==AdmissionTransport.Session && attempt.Description.Epoch==Epoch+1;
            if(!Current())return false;
            // Preserve the original five-second deadline. A send exception is not
            // proof that later seats were notified; retry only unconfirmed seats.
            try { Broadcast(attempt,undo); }
            catch(Exception ex){GD.PushWarning("[LanCrew] SL rollback broadcast: "+ex.GetType().Name);}
            var next=deadline-4500;int retries=0;
            while(Current() && Time.GetTicksMsec()<=deadline){
                CheckHostPlayers(attempt);
                if(received.SetEquals(attempt.Expected))return true;
                if(retries<3 && Time.GetTicksMsec()>=next){
                    next=Time.GetTicksMsec()+1000;retries++;
                    foreach(var peer in attempt.Expected){
                        if(peer==1 || received.Contains(peer))continue;
                        if(!Current())return false;
                        try { Send(attempt.Service,peer,undo); }
                        catch(Exception ex){GD.PushWarning("[LanCrew] SL rollback retry: "+ex.GetType().Name);}
                    }
                    if(Current() && received.SetEquals(attempt.Expected))return true;
                }
                await Frame();
            }
        }catch(Exception ex){GD.PushWarning("[LanCrew] SL 撤销未确认："+ex.GetType().Name);}
        return false;
    }
    private static void NotifyFailure(Attempt attempt, ReloadFrame failed, bool broadcast)
    {
        // Notification is advisory, never a prerequisite for local recovery or exit.
        // One broken send must not suppress notifications to the remaining peers either.
        foreach(var id in broadcast?attempt.Expected.Where(id=>id!=1):[1UL])
            try { if(!attempt.AbortReceipts.Contains(id) && attempt.Service.IsConnected)Send(attempt.Service,id,failed); }
            catch(Exception ex){GD.PushWarning("[LanCrew] SL 失败通知未送达："+ex.GetType().Name);}
    }
    private static async Task DrainAbort(Attempt attempt,ReloadFrame failed)
    {
        // Keep the native owner loop alive. No second pump or indefinite wait for ACKs.
        bool Live()=>_attempt==attempt && attempt.Committed && attempt.Recovering && LanSession.Active &&
            ReferenceEquals(attempt.Service,LanSession.HostedService) && attempt.Description.Session==AdmissionTransport.Session &&
            Epoch==attempt.Description.Epoch && attempt.Service.IsConnected;
        bool Missing()=>attempt.Expected.Any(id=>id!=1 && !attempt.AbortReceipts.Contains(id));
        for(int i=0;i<4 && Live() && Missing();i++){
            await Task.Delay(400);
            if(!Live() || !Missing())return;
            if(i<3)NotifyFailure(attempt,failed,true);
        }
        if(Live() && Missing())GD.PushWarning("[LanCrew] SL abort receipt deadline; local exit continues");
    }
    private static bool SceneCleared()=>RunManager.Instance.DebugOnlyGetState()==null && !RunManager.Instance.IsCleaningUp;
    // A menu task and scene cleanup are independent. Only cleanup authorizes release;
    // only a settled task permits a new explicit exit. Neither event authorizes SL.
    private static async Task WaitForSafeExit(Attempt attempt, bool startExit)
    {
        while(_attempt==attempt){
            if(startExit){
                attempt.RecoveryDeadline=Time.GetTicksMsec()+30000;
                ReloadUi.Progress("正在返回主菜单，当前对局已隔离……",null);
                var wake=attempt.ExitRequest=new(TaskCreationOptions.RunContinuationsAsynchronously);
                try {
                    var native=NGame.Instance!.ReturnToMainMenu();
                    while(await Task.WhenAny(native,wake.Task)!=native){
                        if(_attempt!=attempt || SceneCleared()){
                            // Observe late faults without retaining the owner or touching Godot.
                            _=native.ContinueWith(static t=>{_=t.Exception;},CancellationToken.None,
                                TaskContinuationOptions.OnlyOnFaulted,TaskScheduler.Default);
                            return;
                        }
                        // Cleanup was transient. Keep watching the same native operation.
                        wake=attempt.ExitRequest=new(TaskCreationOptions.RunContinuationsAsynchronously);
                    }
                    await native;
                }catch(Exception ex){GD.PushError("[LanCrew] recovery category=exit stage=menu type="+ex.GetType().Name);}
            }
            if(_attempt!=attempt || SceneCleared())return;
            attempt.RecoveryDeadline=0;
            var request=attempt.ExitRequest=new(TaskCreationOptions.RunContinuationsAsynchronously);
            ReloadUi.ExitRequired(()=>{
                if(_attempt==attempt && attempt.ExitRequest==request && !RunManager.Instance.IsCleaningUp)
                    request.TrySetResult(true);
            });
            // Tick and Reset can wake the prompt but cannot authorize a new exit.
            var manual=await request.Task;
            if(_attempt!=attempt || SceneCleared())return;
            startExit=manual && !RunManager.Instance.IsCleaningUp;
        }
    }
    internal static void CancelForRecovery(CancellationTokenSource source)
    {
        // Cancellation has taken effect even if a native/extension callback threw.
        try { source.Cancel(); }
        catch(AggregateException){Console.Error.WriteLine("[LanCrew] SL recovery category=cancel stage=callback");}
    }
    private static async Task Fail(Attempt attempt, string reason, bool broadcast, bool timedOut=false)
    {
        if (_attempt != attempt || attempt.Recovering) return;
        attempt.Recovering = true;
        if(attempt.Committed)attempt.RecoveryDeadline=Time.GetTicksMsec()+30000;
        // Revoke the choice exception synchronously, before cancellation callbacks or
        // any awaited restore/exit. Committed input isolation lasts through safe exit.
        ReloadChoices.Reset();ReloadUi.ChoiceAccess(false);
        LastFailure = reason; CancelForRecovery(attempt.Stop);
        if(_attempt!=attempt)return;
        attempt.Download=null;
        TransferStatus=attempt.TransferStart>0?$"SL 中断 · 已用 {System.Environment.TickCount64-attempt.TransferStart} ms":"SL 准备中断";
        if (attempt.Committed) {
            RunStateTrust.FailReload(attempt.FailureKind is "cross-endpoint" or "native-desync");
            if(_attempt!=attempt)return; // Diverged may synchronously replace the room.
            var old = _gameWaits; _gameWaits = new(); CancelForRecovery(old); old.Dispose();
            if(_attempt!=attempt)return;
        }
        if(timedOut)attempt.FailureKind="timeout";
        GD.PushError("[LanCrew] SL stopped category="+attempt.FailureKind+" stage="+attempt.Stage+" observed="+attempt.Observed+
            " check="+attempt.FinalCheck+" published="+(attempt.Published!=null)+" committed="+attempt.Committed);
        bool rolledBack=false;
        LanCrew.Plugin.ReloadRecoveryTicket? recovery=null;
        try{if(attempt.Committed)recovery=LanCrew.Plugin.PinReloadRecovery(attempt.Service,attempt.RecoveryCopy);}
        catch(Exception ex){GD.PushWarning("[LanCrew] SL recovery capability unavailable: "+ex.GetType().Name);}
        try
        {
            var failed = attempt.Description with { Operation = "failed", Detail = "SL 未完成，已停止本次重载。", Data = [],State=timedOut?"timeout":"" };
            if (attempt.Committed || !broadcast) NotifyFailure(attempt,failed,broadcast);
            if (attempt.Committed)
            {
                // A slow native restore must not delay retries or hold other peers hostage.
                var drain=broadcast && attempt.Service is NetHostGameService?DrainAbort(attempt,failed):Task.CompletedTask;
                // A frozen failure keeps its validated archive. Never issue a second native
                // write after ending-retry cancellation, loss of quorum or a slot conflict.
                try
                {
                    if (attempt.Service is NetHostGameService && attempt.Bytes != null && attempt.Description.Ending.Length == 0)
                        await SaveLibrary.RestoreReloadPoint(attempt.Bytes,attempt.Entry,attempt.Published);
                }
                catch(Exception ex){GD.PushError("[LanCrew] SL restore refused: "+ex.GetType().Name);}
                try { await drain; }
                catch(Exception ex){GD.PushWarning("[LanCrew] SL abort drain unavailable: "+ex.GetType().Name);}
                // A refused/conflicting write must not strand the destroyed world in-game.
                if(_attempt!=attempt)return;
                SaveLibrary.FinishReload(false);
                attempt.DropOldTraffic = false;
                // The old world has already been destroyed. Recover through the validated save, never continue short-handed.
                await WaitForSafeExit(attempt,true);
                if (_attempt != attempt) return; // A replacement room may already own the working slot.
                attempt.ExitRequest=null;
                attempt.RecoveryDeadline=Time.GetTicksMsec()+30000;
                // CleanUp returns early when no RunState was rebuilt yet; close the preserved session explicitly.
                try { if (attempt.Service.IsConnected) attempt.Service.Disconnect(NetError.Quit, now: true); }
                catch(Exception ex){GD.PushWarning("[LanCrew] recovery category=exit stage=disconnect type="+ex.GetType().Name);}
                // ReturnToMainMenu can finish a turn before the Disconnected handler
                // retires this host. Wait only for that owner, never drive ENet here.
                // No new approval: End must still return the lease and seal its own room.
                if(recovery!=null && _attempt==attempt && LanSession.Active && SceneCleared())
                {
                    for(int frame=0; frame<4 && _attempt==attempt && LanSession.Active &&
                        ReferenceEquals(attempt.Service,LanSession.HostedService) &&
                        recovery.HostRoom==AdmissionTransport.Session && SceneCleared(); frame++)
                        await Frame();
                }
            }
            else
            {
                if (attempt.Service is NetHostGameService){
                    rolledBack=await Rollback(attempt);
                    if(_attempt!=attempt)return;
                    _retryBlocked=!rolledBack;SaveLibrary.FinishReload(false);
                }
                attempt.Service.SetGameLoading(false);
            }
        }
        catch (Exception ex)
        {
            if(_attempt!=attempt)return;
            GD.PushError("[LanCrew] SL exit/restore stopped: " + ex.GetType().Name); SaveLibrary.FinishReload(false);
            try { if (attempt.Committed && attempt.Service.IsConnected) attempt.Service.Disconnect(NetError.Quit, now: true); }
            catch(Exception disconnect){GD.PushWarning("[LanCrew] recovery category=exit stage=disconnect type="+disconnect.GetType().Name);}
        }
        finally
        {
            if (_attempt==attempt && attempt.Committed) {
                if(!SceneCleared())await WaitForSafeExit(attempt,false);
                if(_attempt==attempt){
                    attempt.ExitRequest=null;
                    attempt.RecoveryDeadline=Time.GetTicksMsec()+30000;
                    try { await RunStorage.ReleaseLanSlot(); }
                    catch(Exception ex){GD.PushWarning("[LanCrew] SL slot release refused: "+ex.GetType().Name);}
                    if(_attempt==attempt && !SceneCleared())await WaitForSafeExit(attempt,false);
                }
            }
            if (_attempt == attempt) {
                if(recovery!=null && ModSyncInventory.LastEnvironment.Length==0){
                    try { await ModSyncInventory.EnsureReady().WaitAsync(TimeSpan.FromSeconds(8)); }
                    catch(Exception ex){GD.PushWarning("[LanCrew] recovery environment unavailable: "+ex.GetType().Name);}
                }
            }
            if (_attempt == attempt) {
                _attempt = null; ReloadChoices.Reset();
                var message=reason+(attempt.Committed?(attempt.RecoveryCopy!=null?
                    " 已停止本次重载。存档管理 → 备份库/收藏 → SL 恢复点，可恢复副本后重新组队。":" 已停止本次重载，请从存档重新组队。"):
                    _retryBlocked?" 未确认全员撤销，请保留存档后重新组队。":" 当前对局保持运行。");
                if(rolledBack && timedOut && attempt.Description.Ending.Length==0){
                    var generation=_generation;
                    _retry=()=>{
                        if(generation!=_generation || attempt.Description.Session!=AdmissionTransport.Session ||
                            !ReferenceEquals(attempt.Service,LanSession.HostedService) || Epoch+1!=attempt.Description.Epoch ||
                            SaveLibrary.ActiveEntry?.Revision!=attempt.Entry?.Revision)return;
                        try{CheckHostPlayers(attempt);Request();}catch(Exception ex){ReloadUi.Notice(ex.Message);}
                    };
                    var retry=_retry;
                    ReloadUi.RetryNotice(message+" 全员已撤销，可重新检查后重试。",()=>{if(ReferenceEquals(_retry,retry))Retry();});
                }else if(recovery!=null){
                    try {
                        LanCrew.Plugin.SealReloadRecovery(recovery);
                        ReloadUi.RecoveryNotice(message+" 可选择普通续玩恢复；不会自动建房或重连。",()=>_=LanCrew.Plugin.RecoverReload(recovery));
                    }catch(Exception ex){GD.PushWarning("[LanCrew] SL recovery entry unavailable: "+ex.GetType().Name);ReloadUi.Notice(message);}
                }else ReloadUi.Notice(message);
                if (attempt.Committed && attempt.Description.Session==AdmissionTransport.Session) RunEndFlow.ReloadFailed(attempt.Description.Ending);
            }
        }
    }
    private static void RequireVerifiedState(Attempt attempt)
    {
        RequireLive(attempt);
        var step=attempt.FinalCheck;
        attempt.FinalCheck="roster";
        if(attempt.Service is NetHostGameService)CheckHostPlayers(attempt);
        attempt.FinalCheck="local-proof";
        if(!attempt.Signals.Contains("state-verified") || attempt.Frozen.State?.Length!=64 ||
            attempt.FrozenInspection!=attempt.Inspection || attempt.ReportedInspection!=attempt.FrozenInspection || attempt.ReviewedInspection!=attempt.FrozenInspection)
            throw new IOException("SL 完成前缺少本机核验记录，已保留恢复点。");
        attempt.FinalCheck="all-reports";
        if(attempt.Service is NetHostGameService && !attempt.Expected.SetEquals(attempt.States.Keys))
            throw new IOException("SL 完成前全员状态报告不齐，已保留恢复点。");
        attempt.FinalCheck="opening";
        var opening=ReloadOpening.Read();
        if(!opening.Ready || opening!=attempt.Frozen.Evidence){
            attempt.FailureKind="postverify-change";throw new IOException("核验后阶段已变化，已保留恢复点。");
        }
        attempt.FinalCheck="capture";
        var actual=ReloadStateCheck.Capture(attempt.Expected);
        if(attempt.TrustGeneration!=RunStateTrust.DivergenceGeneration){
            attempt.FailureKind="native-desync";
            throw new IOException("SL 完成核验期间检测到新的失步，已保留恢复点。");
        }
        if(actual!=attempt.Frozen.State){
            attempt.FailureKind="postverify-change";throw new IOException("SL 最终回执期间本机状态已变化，已保留恢复点。");
        }
        // ToSave and combat serialization may call into extensions. No authority
        // observed before that call can cover a replaced peer or a retired room.
        attempt.FinalCheck="snapshot-owner";
        RequireLive(attempt);
        if(attempt.Service is NetHostGameService)CheckHostPlayers(attempt);
        attempt.FinalCheck=step;
    }
    private static void Succeed(Attempt attempt)
    {
        if (_attempt != attempt || attempt.Recovering) return;
        RequireVerifiedState(attempt);
        _lastCommitted=attempt;
        RecordStage(attempt, "completed");
        RunStateTrust.Recovered();ReloadChoices.Reset();
        attempt.Service.SetGameLoading(false); _attempt = null; Completed++; ReloadUi.Hide();
        RunEndFlow.Reloaded(attempt.Description.Ending);
        GD.Print("[LanCrew] SL completed observed="+attempt.Observed);
    }
    public static void Tick()
    {
        if(_attempt is {Committed:true,Recovering:true} recovery){
            // No network pump, gameplay hotkeys or automatic retry against a failed world.
            // Never bypass a pending restore/slot drain, even after the warning.
            if(recovery.ExitRequest is {} exit && SceneCleared()){exit.TrySetResult(false);return;}
            if(recovery.RecoveryDeadline!=0 && Time.GetTicksMsec()>=recovery.RecoveryDeadline){
                recovery.RecoveryDeadline=0;
                if(recovery.Service is NetClientGameService){
                    var request=recovery.ExitRequest;
                    ReloadUi.ExitTimeout(()=>{
                        if(_attempt!=recovery || request!=recovery.ExitRequest || !recovery.Recovering)return;
                        if(SceneCleared()){
                            if(request!=null)request.TrySetResult(false);
                            else ReloadUi.Hide(); // already in the menu; slot drain remains protected
                            return;
                        }
                        // Never run a second native exit against an in-flight one.
                        if(!recovery.ExitDisconnectRequested && ReferenceEquals(recovery.Service,LanSession.ClientService) &&
                           recovery.Description.Session==AdmissionTransport.Session && recovery.Service.IsConnected){
                            recovery.ExitDisconnectRequested=true;
                            try{recovery.Service.Disconnect(NetError.Quit,now:true);}
                            catch(Exception ex){recovery.ExitDisconnectRequested=false;GD.PushWarning("[LanCrew] SL exit disconnect: "+ex.GetType().Name);}
                        }
                        if(_attempt!=recovery || request!=recovery.ExitRequest)return;
                        if(SceneCleared()){request?.TrySetResult(false);return;}
                        // Never kill a process or abort a write. Offer a user-confirmed
                        // normal game exit only if the original menu task is still hung.
                        ReloadUi.OfferClose(()=>_attempt==recovery && request!=null && request==recovery.ExitRequest &&
                            !request.Task.IsCompleted && !SceneCleared() && !LanSession.Active && !RunStorage.Solo &&
                            !SaveLibrary.Writing && SaveManager.Instance.CurrentRunSaveTask is not {IsCompleted:false} && RunStorage.Slot==null);
                    });
                    return;
                }
                ReloadUi.Progress(recovery.ExitRequest!=null ?
                    "返回主菜单超时，当前对局仍在隔离中。清理完成后会自动结束；若一直无响应，请关闭游戏后从存档管理核对 SL 恢复点。" :
                    "等待存档处理超时，当前对局已隔离。请等待写入完成，不要覆盖工作档；重启后可从存档管理核对 SL 恢复点。",null);
            }
            return;
        }
        RunEndFlow.Tick();
        StartupTasks.RemoveAll(t=>t.IsCompleted);
        ReloadUi.CheckHotkey();
        if(!Busy && !LanCrew.Plugin.Deciding)SaveLibrary.WarmIdle();
        var attempt = _attempt;
        if (attempt == null) return;
        if (!attempt.Recovering && (!LanSession.Active || attempt.Description.Session!=AdmissionTransport.Session || !attempt.Service.IsConnected || Time.GetTicksMsec() > attempt.Deadline))
        { _ = Fail(attempt, "连接中断或等待全员加载超时。", attempt.Service is NetHostGameService, Time.GetTicksMsec()>attempt.Deadline); return; }
        try{ObserveCandidate(attempt);}
        catch(Exception ex){_=Fail(attempt,ex.Message,attempt.Service is NetHostGameService);return;}
        if (!_pumping)
        {
            _pumping = true;
            try { attempt.Service.Update(); }
            catch (Exception ex) { _ = Fail(attempt, ex.Message, attempt.Service is NetHostGameService, ex is TimeoutException); }
            finally { _pumping = false; }
        }
    }
    private static void Diagnostic(Attempt attempt,string category)
    {
        attempt.Observed|=category switch {
            "opening-wait" or "opening-phase"=>OpeningDiagnostics.Opening,"opening-choice"=>OpeningDiagnostics.Choice,
            "opening-actions"=>OpeningDiagnostics.Actions,"opening-transition"=>OpeningDiagnostics.Transition,
            "preverify-change"=>OpeningDiagnostics.PreverifyChange,_=>OpeningDiagnostics.None};
        var now=Time.GetTicksMsec();
        if(attempt.DiagnosticCount>=24 || now<attempt.NextDiagnostic)return;
        attempt.DiagnosticCount++;attempt.NextDiagnostic=now+1000;
        GD.Print("[LanCrew] SL wait category="+category+" stage="+attempt.Stage+" observed="+attempt.Observed);
    }
    private static void RecordStage(Attempt attempt, string stage)
    {
        var now = Time.GetTicksMsec();
        if(attempt.Stage==stage)return;
        attempt.Stage = stage; attempt.StageStarted = now;
        Diagnostic(attempt,"phase");
    }
    private static async Task Frame()
    {
        var tree = (SceneTree)Engine.GetMainLoop(); await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
    }
}
