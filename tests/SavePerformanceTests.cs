using System.Text;
using Sts2LanCoop.Core;

static partial class Tests
{
    static void SavePerformanceTests()
    {
        Test("preview description allocations and identical output", c=>{
            var bytes=Payload(1);
            var entry=Save(c) with {Slots=[.. Enumerable.Range(1,3).Select(id=>new SlotSummary {
                NativeId=(ulong)id, Character="IRONCLAD", CharacterTitle="铁甲战士" })]};
            var expected=new SavePreview("铁甲战士 / 铁甲战士 / 铁甲战士","TESTSEED",null,null);
            void Describe() => Check(SaveBrowse.Describe(entry,bytes)==expected,"preview changed");
            const int warm=1000, iterations=12000;
            for(int i=0;i<warm;i++) Describe();
            long start=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<iterations;i++) Describe();
            long allocated=GC.GetAllocatedBytesForCurrentThread()-start;
            Console.WriteLine($"Describe payload={bytes.Length} warm={warm} iterations={iterations} allocated={allocated} bytes/call={allocated/(double)iterations:F2} output={expected}");
        });
        Test("preview sanitization and character validation remain per call", c=>{
            var e=Save(c);
            var bytes=Payload(1);
            string title=new string('a',119)+"\nBC";
            e.Slots[0]=e.Slots[0] with {Character="CHARACTER.IRONCLAD",CharacterTitle=title};
            e.Slots[1]=e.Slots[1] with {CharacterTitle=new string('b',121)};
            var p=SaveBrowse.Describe(e,bytes);
            Check(p.Characters==new string('a',119)+"B / "+new string('b',120)+" / 未知","title bounds or controls");
            byte[] Replace(string text)=>Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("CHARACTER.IRONCLAD",text));
            Fails<InvalidDataException>(()=>SaveBrowse.Describe(e,Replace(" ")));
            Fails<InvalidDataException>(()=>SaveBrowse.Describe(e,Replace("CHARACTER.OTHER")));
            Check(SaveBrowse.Describe(e,Replace("CHARACTER.IRONCL\\u0041D"))==p,"escaped character id");
        });
    }
}
