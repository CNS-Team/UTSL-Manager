namespace UTSLManager;

// Copy into a new sibling installation. The old package remains a complete rollback target.
public static class CompactMigration {
    public static void CopyStopped(Workspace source, string destination, string? release = null) {
        string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string root = Path.TrimEndingDirectorySeparator(source.Root);
        Workspace.EnsureNoLinks(target);
        if (source.Compact || !string.Equals(Path.GetDirectoryName(root), Path.GetDirectoryName(target), StringComparison.OrdinalIgnoreCase)
            || Directory.Exists(target) || File.Exists(target))
            throw new IOException("目标必须为同级新目录。");

        using var host = new FileStream(Workspace.Under(source.Data, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        using var maintenance = new FileStream(Workspace.Under(source.Data, "manager-deployment.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var profiles = source.Load();
        foreach (var profile in profiles) {
            if (profile.ExistingDirectory != null) throw new IOException("外部服务器目录需要单独迁移：" + profile.Name);
            string folder = source.ServerDirectory(profile);
            if (!Directory.Exists(folder)) throw new IOException("找不到服务器目录：" + folder);
            using var lease = new FileStream(Workspace.Under(folder, ".manager-runtime-owner.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        string staging = target + ".pending-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Path.Combine(staging, "依赖"));
        var copy = new Workspace(staging);
        if (release is null) {
            CopyTree(source.Library, copy.Library);
            CopyTree(Path.Combine(source.LibraryRoot, "Library"), Path.Combine(copy.LibraryRoot, "Library"));
            CopyTree(Path.Combine(root, "Core"), Path.Combine(copy.Dependencies, "Core"), ["Runtime"]);
        } else {
            release = Path.GetFullPath(release);
            if (profiles.Count != 1 || Directory.Exists(Path.Combine(release, "服务器配置")))
                throw new IOException("独立更新包需要匹配单个服务器配置。");
            CopyTree(Workspace.Under(release, "依赖"), copy.Dependencies);
            CopyTree(Workspace.Under(release, "Plugins"), copy.Library);
            SharedRuntime.MigratePluginDirectory(copy);
            File.Copy(Workspace.Under(release, "UTSL-Manager.exe"), Workspace.Under(staging, "UTSL-Manager.exe"));
        }
        CopyTree(source.Data, copy.Data, ["host.lock", "manager-deployment.lock", "runtime-slots", "runtime-runs", "runs", "Library"]);
        CopyTree(source.Backups, copy.Backups);
        CopyTree(source.Servers, copy.Servers);
        var runtime = new SharedRuntime(copy);
        foreach (var profile in profiles) {
            if (!Directory.Exists(copy.ServerDirectory(profile))) throw new IOException("缺少迁移后的配置：" + profile.Name);
            if (release != null) {
                string incoming = Workspace.Under(copy.Dependencies, profile.Id + ".json");
                string current = Workspace.Under(copy.Data, "runtime-selections/" + profile.Id + ".json");
                var previous = runtime.GetSelection(profile);
                File.Move(incoming, current, true);
                var next = runtime.GetSelection(profile);
                if (!next.Enabled || next.EngineRevision == null || !previous.Plugins.Select(p => p.FileName).Order(StringComparer.Ordinal)
                        .SequenceEqual(next.Plugins.Select(p => p.FileName).Order(StringComparer.Ordinal)))
                    throw new IOException("升级包与现役插件集合不一致。");
            }
            var selection = runtime.GetSelection(profile);
            if (selection.EngineRevision is string revision) new EngineLibrary(copy).Resolve(revision);
            if (selection.Plugins.Length > 0) runtime.DetachSupportToLibrary(profile);
        }
        Directory.Move(staging, target);
    }

    internal static void CopyTree(string source, string target, string[]? excluded = null) {
        Workspace.EnsureNoLinks(source);
        if (!Directory.Exists(source)) return;
        Directory.CreateDirectory(target);
        foreach (string entry in Directory.EnumerateFileSystemEntries(source)) {
            string name = Path.GetFileName(entry);
            if (excluded?.Contains(name, StringComparer.OrdinalIgnoreCase) == true ||
                name is ".manager-runtime-process.json" or ".manager-runtime-owner.lock") continue;
            Workspace.EnsureNoLinks(entry);
            string output = Workspace.Under(target, name);
            if (Directory.Exists(entry)) CopyTree(entry, output);
            else {
                File.Copy(entry, output);
                if (Hashes.FileSha(entry) != Hashes.FileSha(output)) throw new IOException("迁移校验失败：" + entry);
            }
        }
    }
}
