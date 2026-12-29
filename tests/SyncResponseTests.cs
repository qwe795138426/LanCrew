using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;

static partial class Tests
{
    static void SyncResponseBoundaryTests()
    {
        Test("net sync info/profile/chunk remote Error (including pending) becomes fixed advice without original/inner exception",_=>{
            foreach(var operation in new[]{"info","profile","chunk"})foreach(var kind in new[]{"reject","pending-error"}){
                var request=new SyncMessage{RequestId=7,Operation=operation,Revision="revision",Hash=new('A',64)};
                var packet=SyncResponseFixtures.Packet(request,kind);
                Check(System.Text.Encoding.UTF8.GetString(packet).Contains(SyncResponseFixtures.Marker),"marked sync reply missing synthetic addresses");
                try{
                    ModSyncTransport.Client.CheckResponse(ModSyncTransport.Client.ReadResponse(packet),request);
                    throw new Exception("remote sync Error accepted");
                }catch(ModSyncRequestException error){
                    SafeSyncException(error);
                    Check(error.Message==new ModSyncRequestException(true).Message && error.Message.Contains("手动重试") && error.Message.Contains("未经核实"),"sync rejection classification/advice missing");
                }
            }
        });
        Test("net sync malformed Error JSON/path is sanitized; fixed local wire/version checks retained",_=>{
            var request=new SyncMessage{RequestId=7,Operation="info"};
            foreach(var kind in new[]{"json-type","json-path"}){
                var packet=SyncResponseFixtures.Packet(request,kind);
                try{ModSyncTransport.Client.ReadResponse(packet);throw new Exception("malformed sync response accepted");}
                catch(ModSyncRequestException error){
                    SafeSyncException(error);Check(error.Message==new ModSyncRequestException(false).Message,"wrong malformed sync classification");
                }
            }
            try{ModSyncTransport.Client.ReadResponse(SyncResponseFixtures.Packet(request,"header"));throw new Exception("invalid sync version accepted");}
            catch(InvalidDataException error){SafeSyncException(error);Check(error.Message=="模组传输协议不同或报文过大，请双方统一安装同版 LAN Crew。","local wire hint lost");}
        });
        Test("net sync local request/operation/revision/hash checks and successful/pending responses unchanged",_=>{
            foreach(var operation in new[]{"info","profile","chunk"}){
                var request=new SyncMessage{RequestId=7,Operation=operation,Revision="revision",Hash=new('A',64)};
                foreach(var response in new[]{request,request with{Operation="pending",Revision="",Hash=""}})
                    ModSyncTransport.Client.CheckResponse(ModSyncTransport.Client.ReadResponse(SyncTransferWire.Encode(response)),request);
                foreach(var response in new[]{request with{RequestId=8,Error=SyncResponseFixtures.Marker},request with{Operation="other"},request with{Revision="changed"},request with{Hash=new('B',64)}}){
                    try{ModSyncTransport.Client.CheckResponse(response,request);throw new Exception("local sync mismatch accepted");}
                    catch(IOException error){
                        SafeSyncException(error);
                        Check(error.GetType()==typeof(IOException) && error.Message==(response.RequestId!=request.RequestId
                            ? "同步响应与请求编号不匹配。" : "同步响应的操作、清单或文件摘要不匹配。"),"local sync validation hint changed");
                    }
                }
            }
        });
        Test("net profile body ingress removes remote Unavailable before comparison/report; normal compare and local reasons unchanged",_=>{
            var body=SyncResponseFixtures.ProfileBody("unavailable");var original=SyncResponseFixtures.Profile();
            var info=new SyncMessage{Hash=ModSyncRules.Digest(body),Revision=original.Revision};
            var host=ModSyncTransport.Client.ReadProfileBody(body,info,original.Game);
            Check(host.Mods[0].Unavailable=="" && host.Mods[1].Unavailable==ModSyncTransport.Client.RemoteUnavailable,"remote reason was not normalized on ingress");
            Check(!SyncResponseFixtures.PrivateText(System.Text.Json.JsonSerializer.Serialize(host)),"received profile retains remote reason");
            var local=new List<SyncMod>{host.Mods[0]};
            var comparison=ModSyncRules.Compare(host,local,host.Game);
            Check(comparison.Changes.Count==1 && comparison.Changes[0].Action=="add" && comparison.Changes[0].Target==host.Mods[1],"normal missing-mod comparison changed");
            Check(!SyncResponseFixtures.PrivateText(System.Text.Json.JsonSerializer.Serialize(comparison)),"comparison/report retains remote reason");
            const string localReason="本机模组文件无法读取，请检查权限。";
            local.Add(host.Mods[1] with{Unavailable=localReason,Fingerprint="different"});
            var replace=ModSyncRules.Compare(host,local,host.Game);
            Check(replace.Changes.Single().Action=="replace" && replace.Changes[0].Local!.Unavailable==localReason,"local validation reason changed");
            local[1]=host.Mods[1] with{Unavailable=""};
            Check(ModSyncRules.Compare(host,local,host.Game).Matches,"matching mods were rejected because host cannot package them");
            Check(original.Mods[1].Unavailable==SyncResponseFixtures.Marker,"fixture did not contain original host error");
        });
        Test("net malformed profile JSON after successful info becomes local format advice without inner exception; digest/revision/schema hints retained",_=>{
            foreach(var kind in new[]{"body-json-path","body-json-type"}){
                var body=SyncResponseFixtures.ProfileBody(kind);
                try{ModSyncTransport.Client.ReadProfileBody(body,new(){Hash=ModSyncRules.Digest(body)},"v0.115.0");throw new Exception("invalid profile body accepted");}
                catch(IOException error){SafeSyncException(error);Check(error.Message==ModSyncTransport.Client.InvalidProfile,"wrong profile format advice");}
            }
            foreach(var mods in new[]{"null","[null]","[{\"Dependencies\":[null]}]","[{\"Files\":[null]}]"}){
                var body=System.Text.Encoding.UTF8.GetBytes("{\"Mods\":"+mods+"}");
                try{ModSyncTransport.Client.ReadProfileBody(body,new(){Hash=ModSyncRules.Digest(body)},"v0.115.0");throw new Exception("null list or element accepted");}
                catch(IOException error){SafeSyncException(error);Check(error.Message==ModSyncTransport.Client.InvalidProfile,"null list format advice");}
            }
            Console.WriteLine("PASS profile null lists/elements rejected before projection with fixed local advice");
            var normal=SyncResponseFixtures.ProfileBody("unavailable");
            foreach(var (body,info,expected) in new[]{
                (normal,new SyncMessage{Hash="incorrect"},"清单校验失败。"),
                (normal,new SyncMessage{Hash=ModSyncRules.Digest(normal),Revision="changed"},"主机清单已变化。"),
                ("null"u8.ToArray(),new SyncMessage{Hash=ModSyncRules.Digest("null"u8.ToArray())},"清单为空。")}){
                try{ModSyncTransport.Client.ReadProfileBody(body,info,"v0.115.0");throw new Exception("invalid local profile condition accepted");}
                catch(IOException error){SafeSyncException(error);Check(error.Message==expected,"local profile validation hint lost");}
            }
            var unsupported=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(SyncResponseFixtures.Profile() with{Schema=2});
            try{ModSyncTransport.Client.ReadProfileBody(unsupported,new(){Hash=ModSyncRules.Digest(unsupported)},"v0.115.0");throw new Exception("unsupported schema accepted");}
            catch(InvalidDataException error){SafeSyncException(error);Check(error.Message=="主机模组清单格式、游戏或平台不受支持。","local schema hint changed");}
        });
    }
    static void SafeSyncException(Exception error)=>Check(error.InnerException==null && error.Data.Count==0 && !SyncResponseFixtures.PrivateText(error.ToString()),"sync boundary retained remote address/text/inner exception");
}
