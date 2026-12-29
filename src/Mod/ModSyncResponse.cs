using System.Text.Json;
using Sts2LanCoop.Core;

namespace Sts2LanCoop.Mod;

// Remote errors are unverified text, not a local diagnosis. Never retain their text or an inner exception.
internal sealed class ModSyncRequestException(bool rejected):IOException(rejected
    ? "模组同步请求被拒绝：请与房主核对模组、共享设置及版本后手动重试；远端原因未经核实。"
    : "模组同步响应格式无效：请双方统一游戏与模组版本，重新检查后手动重试。") { }

internal static partial class ModSyncTransport
{
    internal sealed partial class Client
    {
        internal const string RemoteUnavailable="房主未提供可下载的模组包；请房主检查文件和共享设置，或手动安装同版模组。";
        internal const string InvalidProfile="模组清单格式无效：请双方统一游戏与模组版本，重新检查后手动重试。";
        internal static SyncProfile ReadProfileBody(byte[] buffer,SyncMessage info,string game)
        {
            if(ModSyncRules.Digest(buffer)!=info.Hash)throw new IOException("清单校验失败。");
            SyncProfile result;
            try { result=JsonSerializer.Deserialize<SyncProfile>(buffer)??throw new IOException("清单为空。"); }
            catch(JsonException) { throw new IOException(InvalidProfile); }
            // JSON nulls bypass C# non-nullable defaults. Reject before projection or dependency traversal.
            if(result.Mods==null || result.Mods.Any(m=>m==null || m.Dependencies==null || m.Files==null ||
                m.Dependencies.Any(d=>d==null || string.IsNullOrWhiteSpace(d.Id) || d.Minimum==null) ||
                m.Files.Any(f=>f==null || f.Name==null || f.Hash==null)))throw new IOException(InvalidProfile);
            // Host packaging errors may contain addresses/paths. Normalize at ingress, before
            // comparison, download refusal or mobile reports can retain the remote reason.
            result=result with{Mods=result.Mods.Select(m=>m with{
                Unavailable=string.IsNullOrEmpty(m.Unavailable)?"":RemoteUnavailable}).ToList()};
            if(!SupportedGameVersions.Contains(result.Game))throw new InvalidDataException(LobbyDiagnostics.Game(result.Game,game));
            ModSyncRules.Required(result);
            if(result.Revision!=info.Revision)throw new IOException("主机清单已变化。");
            return result;
        }
        internal static SyncMessage ReadResponse(byte[] packet)
        {
            try { return SyncTransferWire.Decode(packet); }
            // JsonException can include remote property names/values in its path or inner exception.
            // Wire size/version checks already use fixed local hints; preserve those.
            catch(JsonException) { throw new ModSyncRequestException(false); }
        }
        internal static void CheckResponse(SyncMessage response,SyncMessage request)
        {
            if(response.RequestId!=request.RequestId)throw new IOException("同步响应与请求编号不匹配。");
            if(response.Error.Length>0)throw new ModSyncRequestException(true);
            if(response.Operation=="pending")return;
            if(response.Operation!=request.Operation || request.Revision.Length>0&&response.Revision!=request.Revision ||
                request.Hash.Length>0&&response.Hash!=request.Hash)
                throw new IOException("同步响应的操作、清单或文件摘要不匹配。");
        }
    }
}
