using System.Globalization;
using System.Text.Json;

namespace Sts2LanCoop.Core;

// Metadata filtering is independent of payload reads. Only the visible page is hydrated.
internal sealed record SaveFilter(DateOnly? From = null, DateOnly? To = null, string Character = "", int? MinFloor = null, int? MaxFloor = null)
{
    internal static SaveFilter Parse(string from, string to, string character, string min, string max)
    {
        static DateOnly? Date(string text) => string.IsNullOrWhiteSpace(text) ? null :
            DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)
                ? value : throw new InvalidDataException("日期请填写 yyyy-MM-dd，或留空。");
        static int? Floor(string text) => string.IsNullOrWhiteSpace(text) ? null :
            int.TryParse(text.Trim(), out var value) && value >= 0 ? value : throw new InvalidDataException("楼层请填写非负整数，或留空。");
        var filter = new SaveFilter(Date(from), Date(to), character.Trim(), Floor(min), Floor(max));
        if (filter.From > filter.To || filter.MinFloor > filter.MaxFloor) throw new InvalidDataException("筛选起点不能晚于终点。");
        return filter;
    }
    internal bool Matches(RunEntry entry)
    {
        var day = DateOnly.FromDateTime(entry.SavedAt.LocalDateTime);
        return !(From is {} from && day < from || To is {} to && day > to ||
            MinFloor is {} min && entry.Floor < min || MaxFloor is {} max && entry.Floor > max) &&
            (Character.Length == 0 || entry.Slots.Any(s => (s.CharacterTitle ?? "").Contains(Character, StringComparison.OrdinalIgnoreCase) ||
                (s.Character ?? "").Contains(Character, StringComparison.OrdinalIgnoreCase)));
    }
}

internal sealed record SavePage<T>(T[] Items, int Index, int Total)
{
    internal int Pages => Math.Max(1, (Total + SaveBrowse.PageSize - 1) / SaveBrowse.PageSize);
}
internal sealed record SavePreview(string Characters, string Seed, int? Ascension, long? Seconds)
{
    internal string Text => $"角色：{Characters}\n种子：{Seed} · 进阶：{Ascension?.ToString() ?? "未知"} · 时长：" +
        (Seconds is {} seconds ? $"{seconds / 3600:D2}:{seconds / 60 % 60:D2}:{seconds % 60:D2}" : "未知");
}
internal static class SaveBrowse
{
    internal const int PageSize = 12;
    internal static SavePage<T> Page<T>(IEnumerable<T> source, int index)
    {
        var all = source.ToArray();
        index = Math.Clamp(index, 0, Math.Max(0, (all.Length - 1) / PageSize));
        return new(all.Skip(index * PageSize).Take(PageSize).ToArray(), index, all.Length);
    }
    internal static SavePreview Preview(RunCatalog catalog, RunEntry entry) => Describe(entry,ReadCheckedPayload(catalog,entry));
    // Recovery, content dedup and rotation use the same path/hash and content gates as the UI.
    internal static byte[] ReadCheckedPayload(RunCatalog catalog, RunEntry entry)
    {
        if(!RunCatalog.SameRevision(catalog.Read(entry.Id),entry))throw new IOException("存档已变化，请刷新。");
        var path=Path.Combine(catalog.RootPath,entry.Id,"revisions",entry.Revision,"native-run.save");
        for(var part=new FileInfo(path).FullName;;part=Path.GetDirectoryName(part)!){
            if(File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))throw new IOException("存档路径包含链接，已停止读取。");
            if(part==catalog.RootPath)break;
        }
        return catalog.ReadPayload(entry);
    }
    internal static SavePreview Describe(RunEntry entry, byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("players",out var players) ||
            players.ValueKind!=JsonValueKind.Array || players.GetArrayLength()!=entry.PlayerCount)
            throw new InvalidDataException("存档缺少必需角色数据或人数不符，原件保留。");
        var ids=new HashSet<ulong>();
        foreach(var player in players.EnumerateArray()){
            if(player.ValueKind!=JsonValueKind.Object || !player.TryGetProperty("net_id",out var native) ||
                native.ValueKind!=JsonValueKind.Number || !native.TryGetUInt64(out var id) || !ids.Add(id) ||
                entry.Slots.SingleOrDefault(s=>s.NativeId==id) is not {} slot ||
                !player.TryGetProperty("character_id",out var character) || character.ValueKind!=JsonValueKind.String ||
                character.GetString() is not {} key || string.IsNullOrWhiteSpace(key))
                throw new InvalidDataException("存档必需角色数据无效或与清单槽位不符，原件保留。");
            // Native ModelId is CATEGORY.ENTRY; older summaries may store either form.
            if(!string.IsNullOrEmpty(slot.Character) && slot.Character!="未知角色" &&
                slot.Character!=key && !key.AsSpan(key.LastIndexOf('.')+1).SequenceEqual(slot.Character))
                throw new InvalidDataException("存档角色与清单不符，原件保留。");
        }
        string seed = "未知";
        if (root.TryGetProperty("rng", out var rng) && rng.ValueKind == JsonValueKind.Object &&
            rng.TryGetProperty("seed", out var value) && value.ValueKind == JsonValueKind.String)
            seed = Clean(value.GetString());
        int? ascension = root.TryGetProperty("ascension", out var asc) && asc.TryGetInt32(out var level) && level >= 0 ? level : null;
        long? duration = root.TryGetProperty("run_time", out var time) && time.TryGetInt64(out var seconds) && seconds >= 0 ? seconds : null;
        var characters = string.Join(" / ", entry.Slots.Select(s => Clean(string.IsNullOrWhiteSpace(s.CharacterTitle) ? s.Character : s.CharacterTitle)));
        return new(characters, seed, ascension, duration);
    }
    private static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "未知";
        // Most titles and seeds are already displayable. Only rebuild when filtering is needed.
        int length = Math.Min(120, text.Length);
        for (int i = 0; i < length; i++)
            if (char.IsControl(text[i]))
                return new string(text.Where(c => !char.IsControl(c)).Take(120).ToArray());
        return text[..length];
    }
    internal const string RepairGuide = "原件未改动，也不会自动删除。\n1. 先退出游戏，并分别备份存档库、working 保护记录、游戏主档与 .backup；不要混用不同时间的主档和备份。\n2. 在「备份库 / 收藏」选择已验证备份，点「恢复副本」；仅创建独立对局，不覆盖损坏项。楼层可用时也可新建回溯副本。\n3. 缺索引或备份也损坏时，保留整个目录及日志，请人工核对；不要给未知载荷补写摘要或身份。\n4. 云端版本冲突时先分别备份两端；不要强制上传、下载或删除。工作槽冲突只走「处理工作档冲突」的备份恢复流程。";
}
