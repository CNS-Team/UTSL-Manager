using System.Diagnostics;
using System.Text.Json;
using static UTSLManager.OfflineId;

namespace UTSLManager;

// 编译进离线工具的分部类。调用管理器原有的槽位、文件与备份校验，绝不调用会发布新代的 Prepare。
public sealed partial class SharedRuntime {
    internal static string Local(string root,string relative) {
        ValidateRelative(relative);
        string path=Path.GetFullPath(root);
        NoLinks(path);
        foreach(string part in relative.Split('/','\\')) {
            path=Path.Combine(path,part);
            if(Exists(path)) Require((File.GetAttributes(path)&FileAttributes.ReparsePoint)==0,"禁止重解析点 "+path);
        }
        return path;
    }
    internal static byte[] Metadata(string path) {
        NoLinks(path);
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None);
        CheckSingleFile(file.SafeFileHandle,path);
        Require(file.Length<=64*1024*1024,"元数据过大 "+path);
        byte[] data=new byte[(int)file.Length];
        file.ReadExactly(data);
        return data;
    }
    internal static string DirectoryKey(string path) {
        NoLinks(path);
        using var handle=PinSandboxEntry(path,true,false);
        Require(GetFileInformationByHandle(handle,out var info) && ((FileAttributes)info.Attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint))==FileAttributes.Directory,"目录身份无效 "+path);
        return $"{info.Volume:X8}-{info.IndexHigh:X8}{info.IndexLow:X8}";
    }
    internal static void LinkForMigration(string path,string target) => CreateJunction(path,target);
    internal static void ValidateLink(string path,string target,bool detach=false) {
        NoLinks(target);
        Require(Directory.Exists(target),"联接目标缺失 "+target);
        using var pins=new SandboxSnapshot();
        PinFailedRuntimeAncestors(pins,Path.GetDirectoryName(path)!);
        pins.Pin(path,true,detach);
        Require(SamePath(ReadJunction(path),target),"联接目标不符 "+path);
        if(detach) pins.Delete(path);
    }
    internal void CheckAlternateStopped(ServerProfile profile) {
        AssertSandboxStopped(profile,workspace.ServerDirectory(profile));
        foreach(string part in new[]{"runs","runtime-runs"}) {
            string file=Local(workspace.Root,$"{Data}/{part}/{profile.Id}.json");
            if(!Exists(file))continue;
            using var doc=JsonDocument.Parse(Metadata(file),new JsonDocumentOptions {AllowDuplicateProperties=false});
            var identity=(part=="runs"?doc.RootElement:doc.RootElement.GetProperty("Identity")).Deserialize<ProcessIdentity>(Json.Options);
            Require(identity is { Pid:>0, StartedUtcTicks:>0 } && !string.IsNullOrEmpty(identity.Executable),"无效进程记录 "+file);
            Process? process;
            try {process=Process.GetProcessById(identity!.Pid);} catch(ArgumentException){continue;}
            using(process) Require(process.HasExited || process.StartTime.ToUniversalTime().Ticks!=identity!.StartedUtcTicks,"进程仍存在 "+file);
        }
    }
    internal void CheckStopped(ServerProfile profile,OfflineLocks locks) {
        ValidateId(profile.Id);ValidateLeaf(profile.Folder);ValidateLeaf(profile.Executable);
        string source=workspace.ServerDirectory(profile);
        Require(Directory.Exists(source),"缺少服务器目录 "+source);
        locks.Take(Local(source,".manager-runtime-owner.lock"));
        CheckAlternateStopped(profile);
    }
    internal void CheckIdle(IEnumerable<ServerProfile> profiles) {
        foreach(string name in new[]{"plugin-library.pending.json","plugin-library.import.json"})
            Require(!Exists(Local(workspace.Root,"依赖/Library/"+name)),"插件库待发布 "+name);
        foreach(var p in profiles) {
            AssertNoSandboxTransaction(p);
            string path=SandboxSlotRoot(p);
            if(Directory.Exists(path)) foreach(var e in Directory.EnumerateFileSystemEntries(path))
                Require(Path.GetFileName(e)=="previous" && Directory.Exists(e) && (File.GetAttributes(e)&FileAttributes.ReparsePoint)==0,
                    "待发布或未知槽位 "+e);
            foreach(string rel in new[]{$"备份/Storage/{p.Id}/restoring",$"{Data}/runtime-failures/{p.Id}/prepare-failed.pending.json"})
                Require(!Exists(Local(workspace.Root,rel)),"存在未完成操作 "+rel);
        }
    }

    static void UnoccupiedTree(string root) {
        NoLinks(root);
        if(!Directory.Exists(root))return;
        foreach(string path in Directory.EnumerateFileSystemEntries(root)) {
            var attr=File.GetAttributes(path);
            Require((attr&FileAttributes.ReparsePoint)==0,"禁止持久目录嵌套联接 "+path);
            if((attr&FileAttributes.Directory)!=0)UnoccupiedTree(path);
            else {
                using var file=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.None);
                CheckSingleFile(file.SafeFileHandle,path);
            }
        }
    }

    // 对照 StorageMaintenance.WithStorage 的固定根。通过原 ReadBackup 校验旧身份、范围和每个载荷。
    void VerifyStorage(ServerProfile profile, Action<string>? log) {
        string history=Local(workspace.Backups,"Storage/"+profile.Id);
        if(!Directory.Exists(history))return;
        string source=workspace.ServerDirectory(profile), managed=Local(workspace.Data,"persistent/"+profile.Id);
        var roots=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(string name in new[]{"config","Data","logs"}) {
            roots.Add(name,Safe(source,name));
            roots.Add("Core-"+name,Safe(source,"Core/"+name));
            roots.Add("managed-Core-"+name,Safe(managed,"Core/"+name));
        }
        foreach(string name in new[]{"GenerateMap","crash-reports","dumps"}) {
            roots.Add(name,Safe(source,name));
            roots.Add("managed-"+name,Safe(managed,name));
        }
        var scope=new StorageScope(profile,source,history,true,roots);
        foreach(string entry in Directory.EnumerateFileSystemEntries(history)) {
            NoLinks(entry);
            string id=Path.GetFileName(entry);
            if(id.StartsWith("archive-",StringComparison.Ordinal)) {
                ValidateHash(id[8..]);
                var receipt=Json.Decode<RestoreReceipt>(StorageText(Safe(entry,"result.json")));
                Require(receipt.SafetyId==id[8..] && receipt.Result is "committed" or "rolled-back","无效恢复历史 "+entry);
                continue;
            }
            var manifest=ReadBackup(scope,id,true);
            log?.Invoke($"已验证 Storage/{profile.Id}/{id}，{manifest.Files.Length} 文件");
        }
    }
}
