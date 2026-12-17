using Pigeon.Manager;

static class PluginLayoutTests {
    static void Check(bool ok, string name) {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    public static void Run() {
        string temp = Directory.CreateTempSubdirectory("ManagerPlugins-").FullName;
        try {
            string upgrade = Path.Combine(temp, "旧简版");
            string previous = Directory.CreateDirectory(Path.Combine(upgrade, "依赖", "Plugins")).FullName;
            string archive = Directory.CreateDirectory(Path.Combine(previous, "Archive")).FullName;
            string versioned = Directory.CreateDirectory(Path.Combine(upgrade, "依赖", "Library", "Plugins")).FullName;
            File.WriteAllText(Path.Combine(versioned, "revision.json"), "keep");
            File.WriteAllText(Path.Combine(archive, "backup.json"), "history");
            string assembly = typeof(Workspace).Assembly.Location;
            File.Copy(assembly, Path.Combine(previous, Path.GetFileName(assembly)));
            var upgraded = new Workspace(upgrade);
            Check(!Directory.Exists(previous) && upgraded.Plugins().Single().FileName == Path.GetFileName(assembly)
                && Hashes.FileSha(Path.Combine(upgrade, "Plugins", Path.GetFileName(assembly))) == Hashes.FileSha(assembly)
                && File.ReadAllText(Path.Combine(upgraded.Library, "Archive", "backup.json")) == "history"
                && File.ReadAllText(Path.Combine(versioned, "revision.json")) == "keep", "legacy-only-upgrade");

            string root = Path.Combine(temp, "简版");
            string dependencies = Directory.CreateDirectory(Path.Combine(root, "依赖")).FullName;
            string old = Path.Combine(dependencies, "Plugins");
            string current = Path.Combine(root, "Plugins");
            var fresh = new Workspace(root);
            Check(fresh.Library == current && Directory.Exists(current) && !Directory.Exists(old), "fresh-root-plugins");

            Directory.CreateDirectory(Path.Combine(old, ".store", "hash"));
            File.WriteAllText(Path.Combine(old, ".store", "hash", "old.dll"), "stored");
            File.WriteAllText(Path.Combine(old, "same.dll"), "same");
            File.WriteAllText(Path.Combine(current, "same.dll"), "same");
            File.WriteAllText(Path.Combine(current, "new.dll"), "new");
            File.WriteAllText(Path.Combine(old, "old.dll"), "old");
            string conflict = Path.Combine(current, "old.dll");
            File.WriteAllText(conflict, "different");
            bool rejected = false;
            try { _ = new Workspace(root); }
            catch (IOException ex) when (ex.Message.Contains("old.dll")) { rejected = true; }
            Check(rejected && File.ReadAllText(conflict) == "different" && File.Exists(Path.Combine(old, "same.dll"))
                && File.ReadAllText(Path.Combine(old, "old.dll")) == "old", "conflict-preserves-both");
            File.Delete(conflict);
            Parallel.For(0, 4, i => { _ = new Workspace(root); });
            Check(!Directory.Exists(old) && File.ReadAllText(conflict) == "old"
                && File.ReadAllText(Path.Combine(current, "same.dll")) == "same"
                && File.ReadAllText(Path.Combine(current, "new.dll")) == "new"
                && File.ReadAllText(Path.Combine(current, ".store", "hash", "old.dll")) == "stored", "concurrent-merge");
            Check(new Workspace(root).Library == current && !Directory.Exists(old), "reopen-idempotent");
            var classic = new Workspace(Path.Combine(temp, "经典"));
            Check(classic.Library == Path.Combine(classic.Root, "Plugins"), "classic-root-plugins");
            File.WriteAllText(Path.Combine(classic.Library, "classic.dll"), "classic");
            string migrated = Path.Combine(temp, "迁移");
            CompactMigration.CopyStopped(classic, migrated);
            Check(File.Exists(Path.Combine(migrated, "Plugins", "classic.dll"))
                && !Directory.Exists(Path.Combine(migrated, "依赖", "Plugins")), "classic-to-compact");
        } finally {
            Directory.Delete(temp, true);
        }
    }
}
