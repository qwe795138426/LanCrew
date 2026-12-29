using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Modding;
using Sts2LanCoop.Core;
namespace Sts2LanCoop.Mod;

internal static class ModSyncInventory
{
    public static string Storage => LanCapability.Android
        ? Godot.ProjectSettings.GlobalizePath("user://sts2_lan_coop/modsync") : Path.Combine(GameRoot,".sts2-lan-modsync");
    public static string GameRoot => LanCapability.Windows || LanCapability.Linux ? Path.GetDirectoryName(System.Environment.ProcessPath)!
        : throw new InvalidOperationException("Android同步使用独立缓存，不使用PC游戏目录或PowerShell应用器。");
    public static string Cache => Path.Combine(Storage,"cache");
    public static string MobileImports => Path.Combine(Storage,"import");
    private static readonly Dictionary<string,string> Startup = new(StringComparer.OrdinalIgnoreCase);
    internal static readonly SaveEnvironmentCache Saves = new(()=>System.Environment.TickCount64);
    private static Task<List<SyncMod>>? _latest;
    public static string LastEnvironment => Saves.Digest;
    public static void CaptureStartup()
    {
        if (Saves.PreviewScan.HasValue || _latest is { IsCompleted:false }) return;
        _ = Read().ContinueWith(static t=>{ _=t.Exception; },TaskContinuationOptions.OnlyOnFaulted);
    }
    internal static Task EnsureReady()=>Ready(false);
    internal static Task EnsureFresh()=>Ready(true);
    private static async Task Ready(bool preview)
    {
        if (preview ? Saves.PreviewScan.HasValue : LastEnvironment.Length!=0) return;
        CaptureStartup();
        try { await _latest!; }
        catch(Exception ex) { throw new IOException("模组检查失败，原档已保留。请检查文件后重试。",ex); }
        RequireReady();
        if(preview && !Saves.PreviewScan.HasValue)throw new IOException("模组检查已更新，请重新检查后再继续。");
    }
    internal static void RequireReady()
    {
        if (LastEnvironment.Length!=0) return;
        CaptureStartup();
        throw new IOException("模组清单尚未就绪或检查失败。已保留原档，请等待检查完成后重试。");
    }
    public static Task<List<SyncMod>> Read(SyncProfile? mobileHost = null) => _latest=Scan(Saves.Begin(), mobileHost);
    private static async Task<List<SyncMod>> Scan(long scan, SyncProfile? mobileHost)
    {
        try { return await ScanChecked(scan,mobileHost); }
        catch { Saves.RejectUnpublished(scan);throw; }
    }
    private static async Task<List<SyncMod>> ScanChecked(long scan,SyncProfile? mobileHost)
    {
        var mobileRequired=mobileHost!=null ? ModSyncRules.Required(mobileHost) : null;
        if (ModManager.Mods.Any(m=>m.state==ModLoadState.Loaded && string.IsNullOrWhiteSpace(m.manifest?.id)))
            throw new InvalidDataException("已加载模组缺少有效清单，无法核验存档环境。");
        var mods = ModManager.Mods.Where(m=>m.manifest?.id!=null).Select(m=>new
        {
            Assemblies=GameBuild.Assemblies(m).ToArray(), Data=new SyncMod
            {
                Id=m.manifest!.id!, Name=m.manifest.name??m.manifest.id!,Version=m.manifest.version??"",
                Gameplay=m.manifest.affectsGameplay, Loaded=m.state==ModLoadState.Loaded, Source=(int)m.modSource,
                Directory=Path.GetFullPath(m.path), Dependencies=(m.manifest.dependencies??[])
                    .Select(d=>new SyncDependency(d.id,d.minVersion?.ToString()??"")).ToList()
            }
        }).ToArray();
        var inventory=await Task.Run(()=>mods.Select(m=>
        {
            var data=m.Data;
            try
            {
                var runtimeFiles=LanCapability.Android ? MobileModFiles.RuntimeFiles(data.Directory,data.Id) : null;
                var target=LanCapability.Android && mobileRequired?.Contains(data.Id)==true ? mobileHost!.Mods.Single(h=>h.Id.Equals(data.Id,StringComparison.OrdinalIgnoreCase)) : null;
                var inspection=target!=null ? MobileModFiles.Inspect(target,data.Directory,Cache) : default;
                var files=LanCapability.Android ? inspection.Files??runtimeFiles! : ModSyncFiles.Scan(data.Directory);
                if(data.Id==ModSyncRules.CoreId) files=files.Where(f=>f.Name==data.Id+".dll"||f.Name==data.Id+".json").ToList();
                foreach(var assembly in m.Assemblies.Where(a=>!a.IsDynamic))
                {
                    using var stream=File.OpenRead(assembly.Location);using var pe=new PEReader(stream);var reader=pe.GetMetadataReader();
                    if(reader.GetGuid(reader.GetModuleDefinition().Mvid)!=assembly.ManifestModule.ModuleVersionId)
                        throw new IOException("已加载 DLL 与磁盘版本不同，请重启游戏。");
                }
                var fingerprint=ModSyncRules.Fingerprint(files);
                var startupFingerprint=runtimeFiles!=null ? ModSyncRules.Fingerprint(runtimeFiles) : fingerprint;
                lock(Startup)
                {
                    var key=data.Directory+"|"+data.Id;
                    if(data.Loaded && Startup.TryGetValue(key,out var before) && before!=startupFingerprint)throw new IOException("游戏启动后文件发生变化，请重启。");
                    if(data.Loaded)Startup.TryAdd(key,startupFingerprint);
                }
                var parts=data.Directory.Replace('\\','/').Split('/');ulong workshop=0;
                for(var i=0;i<parts.Length-1;i++)if(parts[i]=="2868840")ulong.TryParse(parts[i+1],out workshop);
                return data with {Files=files,Fingerprint=fingerprint,Workshop=workshop,FileNotes=inspection.Notes??[],RuntimeFingerprint=startupFingerprint};
            }
            catch(Exception ex){return data with {Unavailable=ex.Message};}
        }).ToList());
        // Only runtime files, never a normalized remote manifest, identify saves.
        Saves.Publish(scan,LanCapability.Android ? inventory.Select(m=>m with{Fingerprint=m.RuntimeFingerprint}) : inventory);
        return inventory;
    }
    public static string EnvironmentHash(IEnumerable<SyncMod> mods,bool includeCore=false)
    {
        var profile=new SyncProfile{Mods=mods.Where(m=>m.Loaded).ToList()};var required=ModSyncRules.Required(profile);
        return ModSyncRules.Digest(JsonSerializer.SerializeToUtf8Bytes(profile.Mods.Where(m=>required.Contains(m.Id)&&(includeCore||m.Id!=ModSyncRules.CoreId))
            .OrderBy(m=>m.Id,StringComparer.Ordinal).Select(m=>new{m.Id,m.Version,m.Fingerprint})));
    }
    // Supported releases exclude the non-gameplay core itself. Verify the original
    // profile digest before mapping the exact predecessors. Keep all gameplay
    // mods, transitive dependencies and their versions and hashes intact.
    internal static bool MatchesSave(RunEntry entry) => MatchesSave(entry, LastEnvironment);
    internal static bool MatchesSave(RunEntry entry, string current)
    {
        if (entry.Schema is not (1 or 2) || entry.Schema==1 && entry.Kind!=RunKind.Lan ||
            entry.ModProfile==null || entry.ModEnvironment==null || current is not { Length:64 } || !current.All(char.IsAsciiHexDigit)) return false;
        if (entry.ModEnvironment.Length == 0) return entry.PreProfile && entry.Schema==1 && entry.Kind==RunKind.Lan &&
            entry.ModProfile.Count==0 && current==ModSyncRules.Digest("[]"u8.ToArray());
        if (entry.ModProfile.Count == 0) return entry.ModEnvironment == current;
        if(entry.ModProfile.Any(m=>m==null || !m.Loaded || m.Version==null || string.IsNullOrWhiteSpace(m.Id) || m.Dependencies==null ||
            m.Dependencies.Any(d=>d==null || string.IsNullOrWhiteSpace(d.Id) || d.Minimum==null)))return false;
        var loaded = entry.ModProfile.ToList();
        if(loaded.Select(m=>m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=loaded.Count)return false;
        if (loaded.Any(m=>m.Id=="sts2_lan_coop"))
        {
            var old = loaded.Single(m=>m.Id=="sts2_lan_coop");
            if (old.Version != "0.9.0-alpha.4" || old.Gameplay || old.Dependencies.Count != 0) return false;
            if (loaded.Any(m=>m.Id is not ("LanCrew" or "Sts2LanLinux") &&
                (m.Id.Equals("LanCrew",StringComparison.OrdinalIgnoreCase) || m.Id.Equals("Sts2LanLinux",StringComparison.OrdinalIgnoreCase)))) return false;
            foreach (var adapter in loaded.Where(m=>m.Id is "Sts2LanLinux" or "LanCrew"))
            {
                if (adapter.Gameplay || !adapter.Dependencies.Contains(new(old.Id,"")) || adapter.Dependencies.Any(d=>d.Minimum.Length!=0)) return false;
                if (adapter.Id == "Sts2LanLinux")
                {
                    if (adapter.Version is not ("1.1.0" or "1.2.0") || adapter.Dependencies.Count != 1) return false;
                }
                else if (adapter.Version is not ("0.3.1" or "0.5.1" or "0.5.2") ||
                         adapter.Dependencies.Count!=2 || !adapter.Dependencies.Contains(new("STS2-RitsuLib","")) ||
                         !loaded.Any(m=>m.Id=="STS2-RitsuLib")) return false;
            }
            if (loaded.Any(m=>m.Id is not ("Sts2LanLinux" or "LanCrew") && m.Dependencies.Any(d=>
                new[]{old.Id,"Sts2LanLinux","LanCrew"}.Contains(d.Id,StringComparer.OrdinalIgnoreCase)))) return false;
            loaded.RemoveAll(m=>m.Id is "Sts2LanLinux" or "LanCrew" or "sts2_lan_coop");
            loaded.Add(old with { Id=ModSyncRules.CoreId });
        }
        else if (loaded.Any(m=>m.Id.Equals("Sts2LanLinux",StringComparison.OrdinalIgnoreCase) ||
                       m.Id.Equals("sts2_lan_coop",StringComparison.OrdinalIgnoreCase)) ||
                 !loaded.Any(m=>m.Id==ModSyncRules.CoreId && (m.Version==LanCrew.Plugin.Version || m.Version is "0.6.0" or "0.6.1" or "0.6.2" or "0.6.3" or "0.7.0" or "0.7.1" or "0.8.0" or "0.8.1" or "0.8.2" or "0.8.3" or "0.8.4" or "0.8.5" or "0.8.6" or "0.8.7" or "0.8.8" or "0.8.9" or "0.8.10" or "0.8.11" or "0.8.12" or "0.8.13" or "0.8.14" or "0.8.15" or "0.8.16" or "0.8.17") && !m.Gameplay && m.Dependencies.Count==0))return false;
        try
        {
            var required=ModSyncRules.Required(new SyncProfile { Mods=loaded });
            if(loaded.Any(m=>required.Contains(m.Id) && (string.IsNullOrWhiteSpace(m.Fingerprint) ||
                m.Fingerprint==ModSyncRules.Fingerprint([]) || !string.IsNullOrEmpty(m.Unavailable))))return false;
            var hash = EnvironmentHash(loaded);
            return hash == current && entry.ModEnvironment == hash;
        }
        catch(InvalidDataException){return false;}
    }
    public static async Task<SyncProfile> HostProfile()
    {
        if(_latest is { IsCompleted:false } pending)await pending;
        var mods=(await Read()).Where(m=>m.Loaded).ToList();
        var profile=new SyncProfile{Game=GameBuild.Version,Session=AdmissionTransport.Session,Mods=mods,
            Platform=LanCapability.Android?ModSyncRules.AndroidPlatform:LanCapability.Linux?ModSyncRules.LinuxPlatform:ModSyncRules.WindowsPlatform};var required=ModSyncRules.Required(profile);
        foreach(var mod in mods.Where(m=>required.Contains(m.Id)&&m.Unavailable.Length>0))throw new IOException(mod.Name+"："+mod.Unavailable);
        var published=new List<SyncMod>();
        foreach(var inventoryMod in mods)
        {
            var mod=inventoryMod;
            if(required.Contains(mod.Id))
                mod=mod with{Manifest=await Task.Run(()=>MobileModFiles.ReadHostManifest(mod))};
            if(!required.Contains(mod.Id)||mod.Id==ModSyncRules.CoreId||!LanSession.Settings.ShareMods||!LanCapability.Windows)
            {published.Add(mod with{Unavailable=mod.Id==ModSyncRules.CoreId?"核心需手动统一版本":
                !LanCapability.Windows?"当前平台房主不分发模组，请手动安装":"主机未同意共享文件"});continue;}
            try
            {
                var units=ModSyncFiles.ReadManifests(mod.Directory);
                if(units.Count!=1||units[0].Id!=mod.Id||mod.Directory.Equals(Path.Combine(GameRoot,"mods"),StringComparison.OrdinalIgnoreCase))
                    throw new IOException("模组须放在独立目录，共享目录含多个模组时需手动整理。");
                var package=await Task.Run(()=>ModSyncFiles.MakePackage(mod.Directory,mod.Files,Cache));
                published.Add(mod with{Bundle=Path.GetFileNameWithoutExtension(package),BundleSize=new FileInfo(package).Length});
            }
            catch(Exception ex){published.Add(mod with{Unavailable=ex.Message});}
        }
        return profile with {Mods=published,Revision=EnvironmentHash(mods,true)};
    }
}
