using System.Text.Json;
using System.Text.Json.Serialization;
using static UTSLManager.OfflineId;

namespace UTSLManager;

public sealed partial class SharedRuntime {
    // 不能在重建清单时悄悄丢弃未知版本字段。
    static readonly JsonSerializerOptions Strict=new(Json.Options) {
        AllowDuplicateProperties=false, PropertyNameCaseInsensitive=false, UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow
    };
    static T InspectJson<T>(string path) => JsonSerializer.Deserialize<T>(Metadata(path),Strict)
        ?? throw new IOException("空元数据 "+path);
    static byte[] Bytes<T>(T value)=>JsonSerializer.SerializeToUtf8Bytes(value,Json.Options);

    void InspectSelection(ServerProfile profile, RuntimeManifest manifest,Action<string>? log) {
        var selection=InspectJson<SelectionDocument>(Local(workspace.Data,"runtime-selections/"+profile.Id+".json"));
        ValidateSelection(selection.Plugins);
        Require(selection is {Enabled:true,SchemaVersion:1} && selection.EngineRevision==manifest.EngineRevision
            && selection.Plugins.SequenceEqual(manifest.Plugins),"选择与现役清单版本、哈希或顺序不一致");
        string engine=workspace.ServerDirectory(profile);
        if(selection.EngineRevision is {} revision) {
            Require(Directory.Exists(Local(workspace.Dependencies,"Core/Engines")),"缺少核心库");
            engine=new EngineLibrary(workspace).Resolve(revision).Directory;
        }
        Require(SamePath(engine,manifest.EngineDirectory),"引擎根目录不一致");
        // 每本目录只读一次。ReadableLibrary.Find 会为每个依赖重新解析整本目录。
        Dictionary<string,string> CatalogFiles(string name) {
            string root=Local(workspace.Dependencies,"Library/"+name);
            return new ReadableLibrary(root).Entries().ToDictionary(e=>e.Key,e=>Local(root,e.Folder+"/"+e.FileName),StringComparer.Ordinal);
        }
        var store=CatalogFiles("Plugins");
        var dependencies=CatalogFiles("Dependencies");
        var files=manifest.Files.Where(f=>f.Path.StartsWith("plugins/",StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f=>f.Path,StringComparer.Ordinal);
        var modules=new Dictionary<string,string>(StringComparer.Ordinal);
        void CheckFile(string path,string source,long bytes,string sha) {
            Require(files.Remove(path,out var row) && SamePath(row.Source,source) && row.Bytes==bytes &&
                row.Sha256==sha,"现役清单文件不一致 "+path);
        }
        foreach(var plugin in selection.Plugins) {
            string file=store.GetValueOrDefault(PluginKey(plugin)) ?? throw new IOException("插件未入库 "+plugin.FileName);
            Require(Describe(file)==plugin,"插件版本或哈希不符 "+plugin.FileName);
            var metadata=ReadModule(file);
            var folder=metadata.Directory;
            if(folder!=null && metadata.RequiresCore==null) modules.Add(folder,plugin.Sha256);
            CheckFile("plugins/"+(folder==null?"":folder+"/")+plugin.FileName,file,plugin.Bytes,plugin.Sha256);
            log?.Invoke($"{plugin.FileName} {plugin.Version} {plugin.Sha256}");
        }
        foreach(var dep in selection.Support??[]) {
            ValidateLeaf(dep.Module);ValidateRelative(dep.Path);
            string key=dep.Sha256+"/"+Path.GetFileName(dep.Path).ToUpperInvariant();
            string file=dependencies.GetValueOrDefault(key) ?? throw new IOException("依赖未入库 "+key);
            Verify(file,dep.Bytes,dep.Sha256);
            ValidateHash(dep.OwnerSha256);
            Require(modules.GetValueOrDefault(dep.Module)==dep.OwnerSha256,"依赖归属不一致 "+key);
            string relative="plugins/"+dep.Module+"/"+dep.Path;
            if(dep.Source!=null) {
                var expected=Local(workspace.ServerDirectory(profile),relative);
                Require(SamePath(dep.Source,expected),"依赖源目录不一致 "+relative);
                Verify(expected,dep.Bytes,dep.Sha256);
            }
            CheckFile(relative,file,dep.Bytes,dep.Sha256);
        }
        Require(files.Count==0,"选择遗漏现役插件或依赖");
        log?.Invoke($"已验证引擎 {selection.EngineRevision??"本服"}，插件 {selection.Plugins.Length}，依赖 {selection.Support?.Length??0}");
    }

    internal void InspectId(ServerProfile profile,Transaction? tx,Action<string>? log) {
        string from=profile.Id,to=from==Old?New:Old;
        var other=profile with {Id=to};
        string PathOf(string relative)=>Local(workspace.Root,relative);
        string source=workspace.ServerDirectory(profile);
        const string home=Boxes+"/"+Folder,slots=Boxes+"/.manager-slots/";
        const string current=home+"/运行环境";
        string previous=slots+from+"/previous";
        string index=Data+"/runtime-slots/"+from+".json";
        CheckIdle([profile]);
        foreach(string path in new[]{slots+to,Data+"/persistent/"+to,Data+"/runtime-failures/"+to,
            Data+"/runtime-selections/"+to+".json",Data+"/runtime-slots/"+to+".json",Data+"/runs/"+to+".json",Data+"/runtime-runs/"+to+".json"})
            Require(!Exists(PathOf(path)),"存在另一 ID 的活动记录 "+path);
        Require(!Exists(PathOf("备份/Storage/"+to+"/restoring")),"另一 ID 有未完成恢复");
        string serverArchives=PathOf("备份/Servers/"+from);
        Require(Directory.Exists(serverArchives),"缺少旧服务器备份根");
        UnoccupiedTree(serverArchives);
        UnoccupiedTree(PathOf(Data+"/persistent/"+from));
        UnoccupiedTree(PathOf(Data+"/runtime-failures/"+from));
        VerifyStorage(profile,log);
        VerifyStorage(other,log);
        var state=InspectJson<SandboxIndex>(PathOf(index));
        Require(state.Schema==1 && state.ProfileId==from && state.Folder==Folder && SamePath(state.Workspace,workspace.Root)
            && SamePath(state.ServerDirectory,source) && state.Current!=null && state.Current.GenerationId!=state.Previous?.GenerationId,
            "槽位索引身份不符或缺少当前代");
        Require(Directory.EnumerateFileSystemEntries(PathOf(home)).Count()==2,"沙箱组存在未知内容");
        ValidateLink(Path.Combine(PathOf(home),Workspace.DataFolder),source);
        var changes=new List<(string Link,string OldTarget,string NewTarget)>();
        SandboxOwner? InspectGeneration(string path,SandboxOwner? owner) {
            string dir=PathOf(path);
            var original=CheckSandboxSlot(profile,source,dir,owner);
            if(original==null)return null;
            var manifest=InspectJson<RuntimeManifest>(Local(dir,"runtime-manifest.json"));
            Require(InspectJson<SandboxOwner>(Local(dir,SandboxOwnerFile))==owner,"所有者不一致");
            if(path==current)InspectSelection(profile,manifest,log);
            var mappings=manifest.Mappings.ToArray();
            for(int i=0;i<mappings.Length;i++) {
                var item=mappings[i];
                Require(Directory.Exists(item.Target),"失效联接 "+item.Path);
                if(item.Path is not ("Core" or "backups" or "crash-reports" or "dumps" or "GenerateMap"))continue;
                string oldTarget=Transaction.LinkTarget(item.Path,from);
                if(!SamePath(item.Target,PathOf(oldTarget)))continue;
                string newTarget=Transaction.LinkTarget(item.Path,to);
                Require(SamePath(PersistentTarget(other,source,item.Path),PathOf(newTarget)),"目标联接规则不一致");
                mappings[i]=item with {Target=PathOf(newTarget)};
                changes.Add((path+"/"+item.Path,oldTarget,newTarget));
            }
            log?.Invoke($"已验证 {path} {owner!.GenerationId}，{manifest.Files.Length} 文件，{mappings.Length} 联接");
            if(tx==null)return owner;
            var next=Bytes(manifest with {ProfileId=to,Mappings=mappings});
            var updated=owner! with {ProfileId=to,ManifestSha256=Transaction.Sha(next)};
            tx.Replace(path+"/runtime-manifest.json",next);
            tx.Replace(path+"/"+SandboxOwnerFile,Bytes(updated));
            return updated;
        }
        var active=InspectGeneration(current,state.Current);
        var prior=InspectGeneration(previous,state.Previous);
        if(tx==null)return;
        tx.Archive(Data+"/runs/"+from+".json");
        tx.Archive(Data+"/runtime-runs/"+from+".json");
        tx.Archive(Data+"/runtime-failures/"+from,true);
        tx.Archive("服务器配置/"+Folder+"/.manager-runtime-process.json");
        foreach(var link in changes)tx.Junction(link.Link,link.OldTarget,false);
        tx.DirMove(Data+"/persistent/"+from,Data+"/persistent/"+to);
        tx.BackupRoots();
        UnoccupiedTree(PathOf("备份/Servers/"+to));
        foreach(var link in changes)tx.Junction(link.Link,link.NewTarget,true);
        tx.DirMove(slots+from,slots+to);
        tx.FileMove(Data+"/runtime-selections/"+from+".json",Data+"/runtime-selections/"+to+".json");
        tx.Replace(index,Bytes(state with {ProfileId=to,Current=active,Previous=prior}),Data+"/runtime-slots/"+to+".json");
    }
}
