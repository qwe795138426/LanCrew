using Sts2LanCoop.Core;

static partial class Tests
{
    static void BackupPreviewTests(){
        Test("review13: same hash/slots but wrong manifest character is neither reused nor rotated; five recoverable autos",c=>{
            var parent=BrowseSave(c);Backup(c,parent);var v=Vault(c);var damaged=v.List().Single();
            ManifestAs(v,damaged with {SavedAt=DateTimeOffset.UnixEpoch,Slots=damaged.Slots.Select(s=>s.NativeId==1?s with {Character="SILENT"}:s).ToList()});
            damaged=v.Read(damaged.Id);
            Check(damaged.PayloadHash==parent.PayloadHash&&damaged.Slots.Select(s=>s.NativeId).SequenceEqual(parent.Slots.Select(s=>s.NativeId)),"fixture changed hash/slots");
            Check(v.ReadPayload(damaged).AsSpan().SequenceEqual(c.ReadPayload(parent)),"fixture changed bytes");
            var folder=Path.Combine(v.RootPath,damaged.Id);var original=ByteTree(folder);var before=ByteTree(c.RootPath);
            Fails<InvalidDataException>(()=>SaveBrowse.Preview(v,damaged));
            Fails<InvalidDataException>(()=>Restore(c,damaged));ExactTree(c.RootPath,before,"broken restore wrote files");
            Backup(c,parent);
            var replacement=v.List().Single(e=>e.Id!=damaged.Id);
            Check(replacement.PayloadHash==parent.PayloadHash&&replacement.Id!=damaged.Id,"unrecoverable copy reused");
            _=SaveBrowse.Preview(v,replacement);
            var restored=Restore(c,replacement);_=SaveBrowse.Preview(c,restored);
            Check(c.ReadPayload(restored).AsSpan().SequenceEqual(c.ReadPayload(parent)),"replacement restore mismatch");
            Fails<InvalidDataException>(()=>Invoke("DeleteBackup",c,damaged,42UL));
            for(int floor=2;floor<=9;floor++){
                Backup(c,BrowseSave(c,floor));
                var good=v.List().Where(e=>e.Id!=damaged.Id&&Invoke<bool>("Automatic",v,e)).ToArray();
                Check(good.Length==Math.Min(5,floor),"rotation counted a preview-invalid copy");
                foreach(var copy in good)_=SaveBrowse.Preview(v,copy);
                ExactTree(folder,original,"rotation modified bad original");
            }
            var healthy=v.List().Where(e=>e.Id!=damaged.Id).ToArray();Check(healthy.Length==5,"not five healthy automatic copies");
            foreach(var copy in healthy){
                var recovered=Restore(c,copy);_=SaveBrowse.Preview(c,recovered);
                Check(c.ReadPayload(recovered).AsSpan().SequenceEqual(v.ReadPayload(copy)),"rotated copy cannot restore");
            }
            ExactTree(folder,original,"backup/restore changed damaged material");
            Check(!File.Exists(Path.Combine(v.RootPath,"retired",damaged.Id+".json")),"bad copy retired");
            Console.WriteLine("BACKUP same_payload=true same_slot_ids=true wrong_manifest_character=repair-only reused=false rotated=false healthy_autos=5 restored_preview=5/5 damaged_files=byte-equal");
        });
    }
}
