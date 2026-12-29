using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sts2LanCoop.Core;

namespace LanCrew;
public static partial class Plugin
{
    // Keep the native run bytes and multiplayer identity unchanged. Namespace only the catalog key.
    const string Prefix="crew:";
    internal static string Source(RunEntry e)=>e.SourceKey.StartsWith(Prefix+e.Id+":",StringComparison.Ordinal)?e.SourceKey[(Prefix.Length+33)..]:e.SourceKey;
    enum Outcome { Open, Victory, Defeat, Manual, Abandoned }
    sealed record EndingNote(string Id,string Revision,ulong Owner,string Source,string Hash,Outcome State)
    {
        // Persisted with the value, so a crash before/after publication cannot confuse
        // a later independent Manual/Open operation with this batch's write.
        public string? Batch { get; init; }
    }
    static bool ValidNote(RunEntry e,EndingNote note)=>Enum.IsDefined(note.State) &&
        (note.Batch==null || Guid.TryParseExact(note.Batch,"N",out _)) && note==Note(e,note.State) with {Batch=note.Batch};
    static EndingNote Note(RunEntry e,Outcome state)=>new(e.Id,e.Revision,e.Owner,e.SourceKey,e.PayloadHash,state);
    static string NotePath(RunCatalog c,RunEntry e)=>Path.Combine(Plain(Path.Combine(c.RootPath,e.Id)),"crew-ending.json");
    static string Plain(string path) {
        if(File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))throw new IOException("不读取链接存档。");
        return path;
    }
    static string Root(RunCatalog c,RunEntry e) => Plain(Path.Combine(Plain(Path.Combine(c.RootPath,e.Id)),"revisions"));
    // Mirror the pinned core's Inspect, isolating null fields only at the individual manifest read.
    // Directory enumeration and retirement errors must still fail the operation.
    internal static IReadOnlyList<CatalogItem> InspectCatalog(RunCatalog c)=>InspectCatalogCore(c,false);
    static IReadOnlyList<CatalogItem> InspectBrowseCatalog(RunCatalog c)=>InspectCatalogCore(c,true);
    static IReadOnlyList<CatalogItem> InspectCatalogCore(RunCatalog c,bool browsing){
        var root=c.RootPath;
        try{Plain(root);}
        catch(Exception ex) when(ex is DirectoryNotFoundException or FileNotFoundException){return Array.Empty<CatalogItem>();}
        var items=new CatalogScan();
        foreach(var path in Directory.EnumerateDirectories(root)){
            var id=Path.GetFileName(path);
            if(id.Length!=32 || !id.All(char.IsAsciiHexDigit))continue;
            if(!browsing && c.IsRetired(id,""))continue;
            RunEntry entry;
            try{
                entry=c.Read(id);
                if(entry.SourceKey==null || entry.Name==null || entry.GameVersion==null ||
                   entry.Slots.Any(s=>s.Deck==null || s.Relics==null || s.Potions==null || s.Titles==null))
                    throw new InvalidDataException("存档索引字段无效，原件保留。");
            }catch(Exception ex) when(ex is IOException or InvalidDataException or JsonException or InvalidOperationException
                                         or ArgumentNullException or NullReferenceException or UnauthorizedAccessException){
                items.Add(new(id,null,ex.Message));
                continue;
            }
            items.Add(new(id,entry,null));
        }
        return items;
    }
    static bool FinalHistory(RunCatalog c,RunEntry e,string directory,out Outcome result){
        result=Outcome.Open;
        if(e.Kind!=RunKind.Lan || e.Act is <1 or >3 || Source(e).Length!=64 || e.PlayerCount is <2 or >4)return false;
        var payload=Plain(Path.Combine(Plain(Path.Combine(Root(c,e),e.Revision)),"native-run.save"));
        if(new FileInfo(payload).Length is <=0 or >16777216)return false;
        using var save=JsonDocument.Parse(c.ReadPayload(e));
        var r=save.RootElement;
        long start=r.GetProperty("start_time").GetInt64();
        if(start<=0 || r.GetProperty("current_act_index").GetInt32()!=e.Act-1)return false;
        long winTime=r.TryGetProperty("win_time",out var time)?time.GetInt64():0;
        long savedTime=r.GetProperty("run_time").GetInt64();
        if(savedTime<0 || winTime<0 || (winTime>0 && (e.Act!=3 || savedTime!=winTime)))return false;
        var path=Path.Combine(Plain(directory),start.ToString(System.Globalization.CultureInfo.InvariantCulture)+".run");
        if(!File.Exists(path)||new FileInfo(Plain(path)).Length is <=0 or >16777216)return false;
        using var history=JsonDocument.Parse(ReadSyncJson(path));
        var h=history.RootElement;
        bool abandoned=h.GetProperty("was_abandoned").GetBoolean();
        long duration=h.GetProperty("run_time").GetInt64();
        if(h.GetProperty("win").GetBoolean()==abandoned ||
            (abandoned ? winTime!=0 || duration<savedTime : winTime<=0 || duration!=winTime) ||
            h.GetProperty("start_time").GetInt64()!=start ||
            h.GetProperty("build_id").GetString()!=e.GameVersion || h.GetProperty("ascension").GetInt32()!=r.GetProperty("ascension").GetInt32())return false;
        static bool Standard(JsonElement data)=>data.GetProperty("game_mode").GetString()=="standard" &&
            data.GetProperty("platform_type").GetString()=="none" && !data.GetProperty("is_custom_game").GetBoolean();
        if(!Standard(r)||!Standard(h))return false;
        var seed=r.GetProperty("rng").GetProperty("seed").GetString();
        if(string.IsNullOrWhiteSpace(seed)||h.GetProperty("seed").GetString()!=seed)return false;
        var players=r.GetProperty("players").EnumerateArray().Select(p=>(Id:p.GetProperty("net_id").GetUInt64(),Character:p.GetProperty("character_id").GetString())).OrderBy(p=>p.Id).ToArray();
        var recorded=h.GetProperty("players").EnumerateArray().Select(p=>(Id:p.GetProperty("id").GetUInt64(),Character:p.GetProperty("character").GetString())).OrderBy(p=>p.Id);
        if(players.Length!=e.PlayerCount || players.Any(p=>string.IsNullOrEmpty(p.Character)) || !players.SequenceEqual(recorded) ||
            !players.Select(p=>p.Id).SequenceEqual(e.Slots.Select(s=>s.NativeId).Order()))return false;
        // Same input as the pinned RunStorage.Key. Do not initialize game models on the scan thread.
        var key=$"{start}|{seed}|Standard|None|"+string.Join(";",players.Select(p=>$"{p.Id}:{p.Character}"));
        if(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))!=Source(e))return false;
        var acts=r.GetProperty("acts");var played=h.GetProperty("acts");
        var map=r.GetProperty("map_point_history");var actual=h.GetProperty("map_point_history");
        if(acts.GetArrayLength()!=3||played.GetArrayLength()!=3||map.GetArrayLength()!=e.Act||actual.GetArrayLength()!=e.Act)return false;
        for(int a=0;a<3;a++){
            if(string.IsNullOrEmpty(played[a].GetString())||acts[a].GetProperty("id").GetString()!=played[a].GetString())return false;
            if(a>=e.Act)continue;
            int n=map[a].GetArrayLength();
            // EnterMapPointInternal saves before appending the new room. Permit exactly that one extra point.
            int extra=actual[a].GetArrayLength()-n;
            if(n==0 || (extra!=0 && !(abandoned && a==e.Act-1 && extra==1)))return false;
            if(abandoned && a==e.Act-1){
                var end=actual[a][n+extra-1];
                if(string.IsNullOrEmpty(end.GetProperty("map_point_type").GetString()) || end.GetProperty("rooms").GetArrayLength()==0)return false;
            }
            for(int i=0;i<n;i++){
                var saved=map[a][i];var final=actual[a][i];
                if(abandoned || a!=2 || i!=n-1){if(!JsonElement.DeepEquals(saved,final))return false;continue;}
                // OnEnded updates player stats after the last save. The completed boss room must still match exactly.
                var room=r.GetProperty("pre_finished_room");var rooms=saved.GetProperty("rooms");
                if(!room.GetProperty("is_pre_finished").GetBoolean() || room.GetProperty("room_type").GetString()!="boss" ||
                   saved.GetProperty("map_point_type").GetString()!="boss" || final.GetProperty("map_point_type").GetString()!="boss" ||
                   rooms.GetArrayLength()==0 || !JsonElement.DeepEquals(rooms,final.GetProperty("rooms")) ||
                   string.IsNullOrEmpty(room.GetProperty("encounter_id").GetString()) ||
                   rooms[rooms.GetArrayLength()-1].GetProperty("room_type").GetString()!="boss" ||
                   rooms[rooms.GetArrayLength()-1].GetProperty("model_id").GetString()!=room.GetProperty("encounter_id").GetString())return false;
            }
        }
        result=abandoned?Outcome.Abandoned:Outcome.Victory;
        return true;
    }
    sealed class CatalogScan:List<CatalogItem>{
        // Resolve each damaged sibling at most once per scan, never across revisions.
        HashSet<string>? uncertain;
        public bool HasConflict(RunCatalog c,RunEntry e){
            uncertain??=this.Where(i=>i.Entry==null).Select(i=>DamagedSource(c,i.Id)).OfType<string>().ToHashSet();
            return uncertain.Contains(e.SourceKey);
        }
    }
    // A damaged sibling may still identify the same run. Use its key only to veto inference.
    static string? DamagedSource(RunCatalog c,string id){
        try{
            var path=Plain(Path.Combine(Plain(Path.Combine(c.RootPath,id)),"manifest.json"));
            if(new FileInfo(path).Length>4194304)return null;
            using var document=JsonDocument.Parse(ReadSyncJson(path));
            if(document.RootElement.ValueKind!=JsonValueKind.Object ||
               !document.RootElement.TryGetProperty("SourceKey",out var key) || key.ValueKind!=JsonValueKind.String)return null;
            var source=key.GetString()!;var prefix=Prefix+id+":";
            return source.StartsWith(prefix,StringComparison.Ordinal)?source[prefix.Length..]:source;
        }catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException){return null;}
    }
    static Outcome StatusOf(RunCatalog c,RunEntry e,string? directory,IReadOnlyList<CatalogItem> items){
        try {
            var path=NotePath(c,e);
            if(File.Exists(path)){
                if(new FileInfo(Plain(path)).Length>4096)return Outcome.Open;
                var note=JsonSerializer.Deserialize<EndingNote>(ReadSyncJson(path));
                if(note!=null && ValidNote(e,note))return note.State;
            }
            // A history file contains no Crew branch ID. Never infer the winner of a fork from the seed.
            if(directory!=null && !e.SourceKey.StartsWith(Prefix,StringComparison.Ordinal) &&
               FinalHistory(c,e,directory,out var outcome) && !Ambiguous(c,e,items))return outcome;
        }catch(Exception){ /* Missing, malformed, in flight or incompatible evidence stays recoverable. */ }
        return Outcome.Open;
    }
    static bool Ambiguous(RunCatalog c,RunEntry e,IReadOnlyList<CatalogItem> items)=>
        items.Any(i=>i.Entry is {} other && other.Id!=e.Id && Source(other)==Source(e)) ||
        items is CatalogScan scan && scan.HasConflict(c,e);

    // Cached rows are not launch authority: recheck current bytes, identity and
    // result evidence at the action boundary (including a late history/marker).
    internal static void RequireOpen(RunCatalog c,RunEntry e){
        if(c.RootPath!=Catalog.RootPath || e.Owner!=Settings.PlayerId || !RunCatalog.SameRevision(c.Read(e.Id),e))
            throw new IOException("存档或身份已变化，请刷新后再试。");
        _=SaveBrowse.Preview(c,e);
        if(StatusOf(c,e,HistoryDirectory(c),InspectCatalog(c))!=Outcome.Open)
            throw new IOException("本局已有结束记录，请刷新后到「已结束」核对；需要续玩时先明确恢复到最近对局。");
    }
    // The browser filters ended runs. Working-slot dedup must still see them.
    internal static IReadOnlyList<CatalogItem> BrowserEntries(RunCatalog c)=>BrowserScan(c)();
    // Capture game-thread profile context before dispatching file-only work.
    internal static Func<IReadOnlyList<CatalogItem>> BrowserScan(RunCatalog c){
        var managed=c.RootPath==Catalog.RootPath;
        var directory=managed?HistoryDirectory(c):null;var owner=Settings.PlayerId;
        return ()=>{
            var items=InspectBrowseCatalog(c);
            return managed?items.Where(i=>i.Entry is not {} e || e.Owner!=owner || StatusOf(c,e,directory,items)==Outcome.Open).ToArray():items;
        };
    }
}
