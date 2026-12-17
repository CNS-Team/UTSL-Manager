namespace UTSLManager;

public sealed partial class SharedRuntime {
    // The destination is a fresh package. Preserve the stopped installation,
    // including its slot index, process markers and backups, for rollback.
    public void CopyStoppedTo(Workspace destination) {
        if (!workspace.Compact || workspace.Simple || !destination.Simple ||
            InsidePath(destination.Root, workspace.Root) || InsidePath(workspace.Root, destination.Root))
            throw new IOException("仅支持旧版独立目录迁移到空的新版安装包");
        using var host = Lock(workspace.Data, "host.lock");
        using var maintenance = Lock(workspace.Data, "manager-deployment.lock");
        using var targetHost = Lock(destination.Data, "host.lock");
        using var targetMaintenance = Lock(destination.Data, "manager-deployment.lock");
        static FileStream Lock(string root, string file) =>
            new(Workspace.Under(root, file), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var profiles = workspace.Load();
        if (profiles.Count == 0 || profiles.Any(p => p.ExistingDirectory != null || p.AutoStart))
            throw new IOException("仅迁移关闭自启动的内置服务器");
        // Fresh packages may contain an empty Core/Engines skeleton. Reject
        // legacy stores and unindexed entries before copying even the first DLL.
        string core = Safe(destination.Dependencies, "Core");
        string engines = Safe(core, "Engines");
        static bool HasContent(string path) => File.Exists(path) ||
            (Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any());
        if (File.Exists(core) || (Directory.Exists(core) && Directory.EnumerateFileSystemEntries(core).Any(p => !SamePath(p, engines))) ||
            HasContent(engines) || HasContent(Safe(destination.Dependencies, "Library")) ||
            Directory.EnumerateFileSystemEntries(destination.Data).Any(p => Path.GetFileName(p) is not ("host.lock" or "manager-deployment.lock")) ||
            new[] {destination.Library, destination.Backups, destination.Sandboxes, destination.Worlds}.Any(d => Directory.EnumerateFileSystemEntries(d).Any()) ||
            Directory.EnumerateFileSystemEntries(destination.Servers).Any(p => !SamePath(p, destination.Worlds)))
            throw new IOException("目标安装包已经使用，请换空包");
        var leases = new List<FileStream>();
        try {
            foreach (var profile in profiles) {
                ValidateId(profile.Id); ValidateLeaf(profile.Folder); ValidateLeaf(profile.Executable);
                string folder = workspace.ServerDirectory(profile);
                if (!Directory.Exists(folder) || !InsidePath(folder, workspace.Servers)) throw new IOException("原服务器目录缺失或不在受管范围");
                leases.Add(LockSandboxSource(folder));
                AssertNoSandboxTransaction(profile);
                AssertSandboxStopped(profile, folder);
            }
            using var library = LockPluginLibrary();
            CompactMigration.CopyTree(workspace.Library, destination.Library);
            CompactMigration.CopyTree(Safe(workspace.Dependencies, "Library"), Safe(destination.Dependencies, "Library"), ["plugin-library.lock"]);
            CompactMigration.CopyTree(Safe(workspace.Dependencies, "Core/Engines"), Safe(destination.Dependencies, "Core/Engines"));
            CompactMigration.CopyTree(workspace.Backups, destination.Backups);
            CompactMigration.CopyTree(workspace.Worlds, destination.Worlds);
            CompactMigration.CopyTree(workspace.Data, destination.Data, ["host.lock", "manager-deployment.lock", "runtime-slots", "runs", "runtime-runs", "servers.json"]);
            var next = new SharedRuntime(destination);
            foreach (var profile in profiles) {
                var selection = ReadSelection(profile);
                string source = workspace.ServerDirectory(profile), target = destination.ServerDirectory(profile);
                Directory.CreateDirectory(target);
                foreach (var entry in Directory.EnumerateFileSystemEntries(source)) {
                    string name = Path.GetFileName(entry);
                    if (name is ".manager-runtime-owner.lock" or ".manager-runtime-process.json") continue;
                    NoLinks(entry);
                    string output = Safe(target, name);
                    if (Directory.Exists(entry)) {
                        if (PersistentDirectories.Contains(name) && name is not ("Data" or "config" or "logs") &&
                            !Directory.EnumerateFileSystemEntries(entry).Any()) continue;
                        CompactMigration.CopyTree(entry, output);
                    } else CopyVerified(entry, output, new FileInfo(entry).Length, Hashes.FileSha(entry));
                }
                if (selection.EngineRevision is {} revision) new EngineLibrary(destination).Resolve(revision);
                foreach (var artifact in selection.Plugins) next.ResolvePlugin(artifact);
                if (selection.Plugins.Length > 0) next.DetachSupportToLibrary(profile);
            }
            if (workspace.SharedWorlds)
                Json.Save(Safe(destination.Data, "shared-worlds.json"), new { schema = 1, directory = "服务器配置/地图" });
            // Commit profiles last. Never copy source sandbox junctions or absolute slot paths.
            string profilesPath = Safe(workspace.Data, "servers.json");
            CopyVerified(profilesPath, Safe(destination.Data, "servers.json"), new FileInfo(profilesPath).Length, Hashes.FileSha(profilesPath));
            destination.Audit("layout-v3-copied-offline", null, new { profiles = profiles.Select(p => p.Id), source = workspace.Root });
        } finally {
            foreach (var lease in leases) lease.Dispose();
        }
    }
}
