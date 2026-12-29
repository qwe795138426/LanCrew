using Sts2LanCoop.Core;

static partial class Tests
{
    enum Damage { None, Wrong, Missing, Malformed, BadBytes }
    static RunEntry Candidate(RunCatalog c,RunEntry parent,bool latest,Damage damage){
        var v=Vault(c);
        Backup(c,parent);
        var e=v.Read(parent.Revision);
        if(!latest){
            // The target now has an older timestamp than an unrelated, healthy automatic copy.
            ManifestAs(v,e with {SavedAt=DateTimeOffset.UnixEpoch});
            Backup(c,Save(c,10));
            Check(v.List().First().Id!=e.Id,"expected revision path");
        }
        var current=v.Read(e.Id);
        switch(damage){
            case Damage.Wrong: ManifestAs(v,WrongGuest(current));break;
            case Damage.Missing: ManifestAs(v,current with {PlayerCount=2,Slots=current.Slots.Take(2).ToList()});break;
            case Damage.Malformed: File.WriteAllText(Manifest(v,e),"{");break;
            case Damage.BadBytes: File.WriteAllText(FileAt(v,e,"native-run.save"),"bad");break;
        }
        return current;
    }
    static void BackupTests(){
        foreach(bool latest in new[]{true,false}){
            string path=latest?"latest":"revision";
            foreach(var damage in Enum.GetValues<Damage>()){
                Test($"{path} / {damage}",c=>{
                    var parent=Save(c);var v=Vault(c);
                    var old=Candidate(c,parent,latest,damage);
                    var oldBytes=File.ReadAllBytes(Manifest(v,old));
                    var before=v.Inspect().Count;
                    TryRestart(c,parent,Fault.None,"Same");
                    var rebuilt=damage!=Damage.None;
                    Check(writes==(rebuilt?1:0)&&v.Inspect().Count==before+writes,"unexpected backup count");
                    Check(oldBytes.SequenceEqual(File.ReadAllBytes(Manifest(v,old))),"old record changed");
                    if(damage is Damage.None or Damage.Wrong or Damage.Missing)
                        Check(validations.Count(e=>e.Id==old.Id)==1,"missing candidate validation");
                    var result=v.Inspect().Select(i=>i.Entry).OfType<RunEntry>()
                        .Single(e=>e.PayloadHash==parent.PayloadHash&&(!rebuilt||e.Id!=old.Id));
                    Check(validations.Any(e=>e.Id==result.Id&&e.Revision==result.Revision),"copy not verified");
                    Check(v.ReadPayload(result).SequenceEqual(c.ReadPayload(parent)),"copy bytes");
                    Check(result.Slots.Select(s=>s.NativeId).SequenceEqual(new ulong[]{1,2,3}),"guest loss");
                    if(!rebuilt)return;
                    // An intervening checkpoint must not cause another repair of the same record.
                    ManifestAs(v,result with {SavedAt=DateTimeOffset.UnixEpoch.AddMinutes(1)});
                    Backup(c,Save(c,11));
                    TryRestart(c,parent,Fault.None,"Random");
                    Check(writes==0&&validations.Any(e=>e.Id==result.Id),"repair not reused");
                });
            }
            foreach(var failure in new[]{Fault.BlockWrite,Fault.CorruptNew})
            foreach(var mode in new[]{"Same","Random"}){
                Test($"{path} / {mode} / {failure}",c=>{
                    var parent=Save(c);var v=Vault(c);
                    var old=Candidate(c,parent,latest,Damage.Wrong);
                    TryRestart(c,parent,failure,mode);
                    Check(validations.Any(e=>e.Id==old.Id),"bad candidate not checked");
                    Check(v.Read(old.Id).Revision==old.Revision,"bad candidate overwritten");
                    if(failure==Fault.CorruptNew)
                        Check(validations.Any(e=>e.Id!=old.Id&&e.Id!=parent.Id&&e.Slots.Last().NativeId==999),"new manifest not revalidated");
                });
            }
        }
        Test("invalid parent blocks copy", c=>{
            var parent=Save(c);
            Fails<IOException>(()=>Backup(c,parent with {SourceKey="other"}));
            Fails<IOException>(()=>Backup(c,WrongGuest(parent)));
            Check(Vault(c).Inspect().Count==0,"invalid parent copied");
        });
        Test("owner, version, environment and source identity",c=>{
            var parent=Save(c);var v=Vault(c);
            Backup(c,parent);var old=v.Read(parent.Revision);
            foreach(var changed in new[]{old with {Owner=888},old with {GameVersion="other"},
                    old with {ModEnvironment="other"},old with {SourceKey="crew:"+old.Id+":other"}}){
                ManifestAs(v,changed);Backup(c,parent);
                var replacement=v.List().Single(e=>e.Id!=old.Id);
                Check(replacement.Owner==parent.Owner&&replacement.SourceKey.EndsWith(parent.SourceKey),"identity mismatch");
                v.Retire(replacement.Id,replacement.Revision,"test");
            }
        });
        Test("5 valid copies plus favorite, foreign owner and damaged records", c=>{
            var v=Vault(c);
            var favorite=Save(c);Backup(c,favorite);Invoke("Toggle",v,v.Read(favorite.Revision));
            var foreign=Save(c,2);Backup(c,foreign);var other=v.Read(foreign.Revision);
            ManifestAs(v,other with {Owner=999});
            var damaged=Save(c,3);Backup(c,damaged);
            ManifestAs(v,WrongGuest(v.Read(damaged.Revision)) with {SavedAt=DateTimeOffset.UnixEpoch});
            var ids=new List<string>();
            for(int floor=4;floor<=10;floor++){
                var p=Save(c,floor);Backup(c,p);ids.Add(p.Revision);
                ManifestAs(v,v.Read(p.Revision) with {SavedAt=DateTimeOffset.UtcNow.AddDays(floor)});
            }
            Check(v.List().Count==8,"rotation count");
            Check(v.List().Select(e=>e.Id).ToHashSet().SetEquals(ids.TakeLast(5).Append(favorite.Revision).Append(other.Id).Append(damaged.Revision)),"rotation set");
            Check(c.List().Count==10,"original removed");
            Check(Invoke<bool>("Favorite",v,v.Read(favorite.Revision)),"favorite removed");
            Fails<IOException>(()=>Invoke("DeleteBackup",c,v.Read(favorite.Revision),42UL));
        });
    }
}
