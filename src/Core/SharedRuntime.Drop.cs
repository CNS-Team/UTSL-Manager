namespace UTSLManager;

public sealed partial class SharedRuntime {
    // Explicit local action only. Importing a drop never changes the running instance or startup selection.
    public (PluginLibraryState Library, PluginArtifact[] Changes) ScanPluginDirectory() {
        lock(Gate) {
            using var lease=LockPluginLibrary();
            if (File.Exists(LibraryImportPending) || File.Exists(LibraryPending))
                throw new IOException("上次收录尚未完成，请先恢复或取消原操作。");
            var old=File.Exists(LibraryIndex) ? ReadLibraryDocument(LibraryIndex).Current : [];
            var files=Directory.EnumerateFiles(workspace.Library,"*.dll").Order(StringComparer.OrdinalIgnoreCase)
                .Select(p=>(Path:p, Item:Describe(p))).ToArray();
            ValidateSelection(files.Select(f=>f.Item).ToArray());
            var changes=files.Where(f=>!old.Contains(f.Item)).ToArray();
            if(changes.Length==0) return (LibraryState(),[]);
            // Require complete, immutable rollback images before accepting externally replaced aliases.
            foreach(var item in old) ResolvePlugin(item);
            var desired=old.ToDictionary(a=>a.Name,StringComparer.OrdinalIgnoreCase);
            foreach(var (path,item) in changes) {
                RequireCurrentFormat(item);
                if(item.Bytes>67108864 || !item.FileName.Equals(item.Name+".dll",StringComparison.OrdinalIgnoreCase))
                    throw new IOException("请使用与程序集同名的本机 DLL，最大 64 MiB：" + item.FileName);
                if(SandboxSnapshot.HasOtherLinks(path)) throw new IOException("投放目录不能使用硬链接：" + path);
                if(old.Any(a=>a.FileName.Equals(item.FileName,StringComparison.OrdinalIgnoreCase) &&
                    !a.Name.Equals(item.Name,StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("文件名和原插件不匹配：" + item.Name);
                _=ReadModule(path);
                if(!desired.TryGetValue(item.Name,out var prior) || CompareVersion(item,prior)>=0)
                    desired[item.Name]=item;
            }
            var target=desired.Values.OrderBy(a=>a.Name,StringComparer.OrdinalIgnoreCase).ToArray();
            ValidateSelection(target);
            foreach(var (path,item) in changes) {
                if(Describe(path)!=item) throw new IOException("扫描期间文件改变，请重新检查。");
                Publish(path,item);
            }
            var accepted=changes.Select(x=>PluginKey(x.Item)).ToHashSet(StringComparer.Ordinal);
            Json.Save(LibraryRejected,RejectedLibraryKeys().Where(k=>!accepted.Contains(k)).ToArray());
            // Normal reconciliation first verifies the archive, then swaps only the visible directory entries.
            Reconcile(target,files.Select(f=>f.Item).ToArray());
            return (LibraryState(),changes.Select(f=>f.Item).ToArray());
        }
    }
}
