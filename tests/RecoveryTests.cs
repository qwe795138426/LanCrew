using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;
using Sts2LanCoop.Core;
using Sts2LanCoop.Mod;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

static partial class Tests
{
    static void AdmissionIdentities(bool resume)
    {
        const ulong owner=8999,guest=7777;
        var now=DateTimeOffset.UtcNow;
        var seats=new SlotReservations(()=>now);
        var people=new Dictionary<ulong,ulong>();
        var info=new AdmissionMessage{Session=Guid.NewGuid().ToString("N"),Resume=resume,Count=resume?3:4,NativeMessages=["A"],
            Revision=resume?Guid.NewGuid().ToString("N"):"",Slots=resume?[new(){NativeId=1},new(){NativeId=222},new(){NativeId=333}]:[]};
        AdmissionMessage Reserve(ulong person,ulong role)=>AdmissionTransport.Reserve(new AdmissionMessage{Session=info.Session,
            Operation="reserve",Revision=info.Revision,Name="test",Person=person,Slot=role,NativeMessages=["A"]},info,
            people.Keys.Append(1UL).ToArray(),people,seats,owner);
        var slot=resume?222UL:guest;
        Fails<InvalidOperationException>(()=>Reserve(owner,slot));
        if(resume){Fails<InvalidDataException>(()=>Reserve(guest,1));Fails<InvalidDataException>(()=>Reserve(guest,999));}
        Check(!seats.ReservedSlots.Any(),"rejection leaked seat");
        var first=Reserve(guest,slot);
        Fails<InvalidOperationException>(()=>Reserve(guest,333));
        Check(first.Slot==slot && seats.ReservedSlots.SequenceEqual([slot]),"duplicate reservation");
        people[slot]=seats.Consume(first.Token,slot).Person;
        Fails<InvalidOperationException>(()=>Reserve(guest,333));
        if(resume)Fails<InvalidOperationException>(()=>Reserve(8888,slot));
        Check(!seats.ReservedSlots.Any(),"rejected online duplicate leaked seat");
        people.Remove(slot);
        var second=Reserve(guest,slot);
        Check(second.Token!=first.Token && seats.Consume(second.Token,slot).Person==guest,"guest could not rejoin");
        var expired=Reserve(guest,slot);now=now.AddSeconds(30);
        Fails<InvalidOperationException>(()=>seats.Consume(expired.Token,slot));
        Check(!seats.ReservedSlots.Any(),"expired seat retained");
        var other=Reserve(8888,slot);
        Check(other.Slot==(resume?slot:8888UL) && seats.Consume(other.Token,other.Slot).Person==8888,"legal takeover");
        Console.WriteLine($"PASS admission owner collision, duplicate, expiry and rejoin, resume={resume}");
    }
    static void RecoveryTests()
    {
        NativeRecovery();
        foreach(var resume in new[]{false,true}) AdmissionIdentities(resume);
        var assembly=typeof(RunManager).Assembly;
        var field=AccessTools.Field(typeof(JoinResult),"rejoinResponse");
        using var file=File.OpenRead(assembly.Location);
        using var pe=new PEReader(file);
        var metadata=pe.GetMetadataReader();
        var token=BitConverter.GetBytes(field.MetadataToken);
        int stores=0,reads=0;
        foreach(var handle in metadata.MethodDefinitions)
        {
            var method=metadata.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress==0)continue;
            var il=pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes()!;
            for(int i=0;i<il.Length-4;i++)
            {
                if (il[i] is not (0x7b or 0x7c or 0x7d) || !il.AsSpan(i+1,4).SequenceEqual(token))continue;
                if(il[i]==0x7d)stores++;else reads++;
                Console.WriteLine($"JoinResult.rejoinResponse opcode={il[i]:X} {assembly.ManifestModule.ResolveMethod(MetadataTokens.GetToken(handle))!.DeclaringType}.{metadata.GetString(method.Name)}");
            }
        }
        Check(stores>0,"game did not return rejoin data");
        Check(AccessTools.Method(typeof(RunLobby),"HandleClientRejoinRequestMessage")!=null &&
            AccessTools.Method(typeof(RunManager),"GetRejoinMessage")!=null &&
            AccessTools.Method(typeof(RunManager),"SetUpSavedMultiplayer").GetParameters()[1].ParameterType==typeof(LoadRunLobby),"native interfaces");
        Console.WriteLine($"PASS game rejoin response stores={stores} field reads={reads}");
        foreach(var reason in new[]{NetError.Timeout,NetError.NoInternet,NetError.UnknownNetworkError,NetError.Quit,NetError.HostAbandoned,NetError.StateDivergence,NetError.Kicked,NetError.QuitGameOver})
        {
            Check(!RoomDeparture.Unexpected(new(reason,true)),"self disconnect");
            Check(RoomDeparture.Unexpected(new(reason,false))==(reason is NetError.Timeout or NetError.NoInternet or NetError.UnknownNetworkError),"disconnect classification");
        }
        Test("role preselection: same adventure takeover, native owner role, reserved/occupied, stale room, identity and scope",_=>{
            var ep=new Endpoint("crew.invalid",1234);var next=Guid.NewGuid().ToString("N");
            var previous=new JoinedSeat(ep,Guid.NewGuid().ToString("N"),Guid.NewGuid().ToString("N"),2,8002,"local");
            var room=new AdmissionMessage{Adventure=previous.Adventure,Resume=true,Session=next,Revision=Guid.NewGuid().ToString("N"),Count=3,
                Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=8002}],Occupied=["1"]};
            ulong? Pick(AdmissionMessage r,JoinedSeat? p)=>SavedRoleChoice.Prefer(r,ep,8002,"local",p);
            Check(Pick(room,previous)==2 && Pick(room,null)==8002 && Pick(room with{Occupied=["2"]},previous)==null,"wrong role hint");
            foreach(var stale in new[]{previous with{Adventure=next},previous with{Person=8888},previous with{Scope="other"},previous with{Endpoint=new("other.invalid",1234)}})
                Check(Pick(room,stale)==8002,"cross-room or illegal hint");
            Check(Pick(room,previous with{Slot=1})==null && Pick(room,previous with{Slot=99})==null,"substituted for unavailable original");
            Check(Pick(room with{Occupied=["1","2","8002"]},previous)==null && Pick(room with{Running=true},previous)==null,"preselected locked role");
            foreach(var roster in new ulong[][]{[1],[1,1],[2,3],[0,1,2],[1,2,3,4,5]})Fails<InvalidDataException>(()=>SavedLobby.Roster(roster));
            foreach(var changed in new[]{room with{Session=previous.Session},room with{Revision="bad"},room with{Adventure=next},room with{EnvironmentHash="changed"},
                room with{Checkpoint="changed"},room with{Slots=[new(){NativeId=1},new(){NativeId=2},new(){NativeId=99}]}})
                Check(!SavedRoleChoice.SameAdventure(room,changed),"confirmed stale role selection");
        });
        Test("ending duplicate callback per revision",c=>{
            var e=Save(c);
            bool Claim(RunEntry item)=>Invoke<bool>("ClaimEndingNotice",item,"uncertain");
            Check(Claim(e)&&!Claim(e)&&Claim(Save(c,2,e)),"duplicate or stale notice");
        });
    }
}
