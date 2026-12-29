using System.Text.Json;
namespace LanCrew;
public static partial class Plugin {
    // JSON metadata only. Never strip bytes covered by a payload hash.
    internal static byte[] ReadSyncJson(string path) {
        var data=File.ReadAllBytes(path);
        return data.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? data[3..] : data;
    }
    internal static Exception? PanelError(Exception? error,Action<string> show) {
        if(error is not (JsonException or IOException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException))return error;
        Console.Error.WriteLine("[LanCrew] Sync history: "+error);
        Guard(()=>show("无法读取上次同步或工坊记录，已保留原文件。请先检查记录再同步或还原。"));
        return null;
    }
}
