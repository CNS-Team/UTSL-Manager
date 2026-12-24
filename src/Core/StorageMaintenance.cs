using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace UTSLManager;

public sealed record StorageBackup(string Id, DateTimeOffset Created, string Kind, int Files, long Bytes);
public sealed record StorageEngine(string Revision, string Label, long Bytes, string Protection);
public sealed record StorageReport(long Bytes, int Files, StorageBackup[] Backups, StorageEngine[] Engines, string[] Notes);
public sealed record StoragePreview(string BackupId, string PlanSha256, int Add, int Replace, int Archive,
    long RestoreBytes, string[] Changes);
public sealed record StorageRestore(string BackupId, StorageBackup SafetyBackup);

public sealed partial class SharedRuntime {
    sealed record StoredFile(string Path, long Bytes, string Sha256);
    sealed record StorageManifest(int Schema, string WorkspaceId, string ProfileId, string Folder, string ScopeSha256, DateTimeOffset Created,
        string Kind, string Nonce, StoredFile[] Files);
    sealed record StorageScope(ServerProfile Profile, string Source, string History, bool SharedWorlds, Dictionary<string, string> Roots);
    sealed record RestoreReceipt(string Result, string SafetyId);
    sealed record StorageChange(string Path, StoredFile? Before, StoredFile? After);
    sealed record RestorePlan(StoragePreview Preview, StoredFile[] Current, StoredFile[] Target, StorageChange[] Changes);

    // Keep all operations on the same stopped-only path as sandbox preparation.
    T WithStorage<T>(ServerProfile profile, Func<StorageScope, T> operation) {
        using var preparing = EnterSandboxPreparation(profile);
        ValidateLeaf(profile.Folder); ValidateLeaf(profile.Executable);
        using var registration = File.Open(Safe(workspace.Data, "servers.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        var roster = workspace.Load();
        if (profile.ExistingDirectory != null || roster.Count(p => p.Id.Equals(profile.Id, StringComparison.OrdinalIgnoreCase)) != 1
            || Json.Encode(roster.SingleOrDefault(p => p.Id == profile.Id)) != Json.Encode(profile)
            || roster.Count(p => p.Folder.Equals(profile.Folder, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new IOException("仅支持身份唯一、已登记的内置服务器。");
        string source = Safe(workspace.Servers, profile.Folder);
        if (!SamePath(source, workspace.ServerDirectory(profile)) || SamePath(source, workspace.Worlds)
            || !Directory.EnumerateDirectories(workspace.Servers).Any(d => SamePath(d, source)))
            throw new IOException("服务器目录不属于当前安装包。");
        if (new[] { SandboxOwnerFile, "runtime-manifest.json", "runtime-policy.json", "prepare-intent.json", "prepare-failed.json" }
            .Any(marker => StorageExists(Safe(source, marker)))) throw new IOException("原服目录含运行沙箱标记，拒绝维护。");
        string history = Safe(workspace.Backups, "Storage/" + profile.Id);
        string managed = Safe(workspace.Data, "persistent/" + profile.Id);
        foreach (var peer in roster.Where(p => p.Id != profile.Id)) {
            string other = workspace.ServerDirectory(peer);
            if (new[] { source, managed, history }.Any(d => SamePath(d, other) || InsidePath(d, other) || InsidePath(other, d)))
                throw new IOException("维护范围与其他服务器重叠。");
        }
        using var lease = new FileStream(Safe(source, ".manager-runtime-owner.lock"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        lock (Gate) {
            AssertNoSandboxTransaction(profile);
            AssertSandboxStopped(profile, source);
            // Labels are internal and flat. No client or manifest supplies a destination root.
            bool sharedWorlds = File.Exists(Safe(workspace.Data, "shared-worlds.json"));
            var roots = new Dictionary<string, string>(StringComparer.Ordinal);
            void Add(string label, string parent, string name) => roots.Add(label, Safe(parent, name));
            foreach (string name in new[] { "config", "Data", "logs", "world", "Worlds" }) {
                if (sharedWorlds && name is ("world" or "Worlds")) continue;
                Add(name, source, name);
                Add("Core-" + name, source, "Core/" + name);
                if (workspace.Simple) Add("managed-Core-" + name, managed, "Core/" + name);
            }
            if (!sharedWorlds) Add("lib-Saves", source, "lib/Saves");
            foreach (string name in new[] { "GenerateMap", "crash-reports", "dumps" }) {
                Add(name, source, name);
                if (workspace.Simple) Add("managed-" + name, managed, name);
            }
            return operation(new(profile, source, history, sharedWorlds, roots));
        }
    }

    static string StorageHash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    static string ScopeHash(StorageScope scope) => StorageHash(Json.Encode(scope.Roots));
    static bool StorageExists(string path) => File.Exists(path) || Directory.Exists(path);
    static void ReserveStorage(string directory) {
        NoLinks(directory);
        if (!CreateExclusiveDirectory(directory, IntPtr.Zero))
            throw new IOException("维护目录已被占用或无法创建：" + directory, new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        NoLinks(directory);
    }
    static void CheckStorageName(string name) {
        ValidateLeaf(name);
        if (name.Contains('~') || name.StartsWith(".manager-", StringComparison.OrdinalIgnoreCase)
            || LegacyFailedRunName(name.ToLowerInvariant()) || Guid.TryParseExact(name, "N", out _)
            || new[] { "runtime-manifest.json", "runtime-policy.json", "prepare-failed.json", "prepare-intent.json",
                "runtime", "sandboxes", "启动沙箱", "plugins", "engines", "backups" }.Contains(name, StringComparer.OrdinalIgnoreCase))
            throw new IOException("持久目录中发现保留名称，拒绝复制：" + name);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct StorageFileInfo {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out StorageFileInfo info);

    static void CheckSingleFile(SafeFileHandle file, string path) {
        if (file.IsInvalid || !GetFileInformationByHandle(file, out var info) || info.Links != 1
            || ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("文件无法独占核验，或存在硬链接、重解析点：" + path);
    }
    static FileStream StorageRead(string path) {
        NoLinks(path);
        // OPEN_REPARSE_POINT. Allow our own pinned rename handles during final verification.
        var handle = CreateFileW(path, 0x80000000, 5, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        try {
            CheckSingleFile(handle, path);
            return new FileStream(handle, FileAccess.Read);
        } catch { handle.Dispose(); throw; }
    }
    // Append only after checking the actual file handle. A linked audit log
    // must not turn a storage operation into a write to another profile.
    void StorageAudit(string action, string id, object detail) {
        using var pins = new SandboxSnapshot();
        PinFailedRuntimeAncestors(pins, workspace.Data);
        string path = Safe(workspace.Data, "actions.jsonl");
        using var handle = CreateFileW(path, 0x40000000, 1, IntPtr.Zero, 4, 0x00200000, IntPtr.Zero);
        CheckSingleFile(handle, path);
        using var stream = new FileStream(handle, FileAccess.Write);
        stream.Seek(0, SeekOrigin.End);
        stream.Write(Encoding.UTF8.GetBytes(Json.Encode(new { at = DateTimeOffset.Now, action, id, detail }) + Environment.NewLine));
        stream.Flush(true);
    }
    static string StorageText(string path) {
        using var stream = StorageRead(path);
        if (stream.Length > 64 * 1024 * 1024) throw new IOException("清单过大，拒绝读取。");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }

    // Inventory real directories only. Never enumerate a runtime, a shared world store or a junction.
    static StoredFile[] Inventory(StorageScope scope, string? payload = null, bool hash = true) {
        var files = new List<StoredFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var pins = new SandboxSnapshot();
        void Visit(string directory, string prefix) {
            PinFailedRuntimeAncestors(pins, directory);
            int before = files.Count;
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory)) {
                string name = Path.GetFileName(entry);
                CheckStorageName(name); NoLinks(entry);
                string relative = prefix + "/" + name;
                if (!seen.Add(relative)) throw new IOException("重复的持久文件路径。");
                if (Directory.Exists(entry)) Visit(entry, relative);
                else {
                    using var stream = StorageRead(entry);
                    files.Add(new(relative, stream.Length, hash ? Convert.ToHexString(SHA256.HashData(stream)) : ""));
                }
            }
            if (payload != null && files.Count == before) throw new IOException("备份中含未登记的空目录。");
        }
        if (payload != null) {
            PinFailedRuntimeAncestors(pins, payload);
            foreach (string entry in Directory.EnumerateFileSystemEntries(payload)) {
                NoLinks(entry);
                string name = Path.GetFileName(entry);
                if (!scope.Roots.ContainsKey(name) || !Directory.Exists(entry)) throw new IOException("备份含未知目录：" + name);
                Visit(entry, name);
            }
        } else foreach (var (label, root) in scope.Roots) {
            NoLinks(root);
            if (File.Exists(root)) throw new IOException("持久目录被文件占用：" + label);
            if (Directory.Exists(root)) Visit(root, label);
        }
        return files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
    }

    static string LiveFile(StorageScope scope, string relative) {
        int split = relative.IndexOf('/');
        if (split <= 0 || !scope.Roots.TryGetValue(relative[..split], out var root))
            throw new IOException("不允许的恢复目标。");
        return Safe(root, relative[(split + 1)..]);
    }
    static StorageBackup Summary(string id, StorageManifest manifest) =>
        new(id, manifest.Created, manifest.Kind, manifest.Files.Length, manifest.Files.Sum(f => f.Bytes));
    static string Payload(StorageScope scope, string id) => Safe(scope.History, id + "/files");
    StorageManifest ReadBackup(StorageScope scope, string id, bool verify) {
        ValidateHash(id);
        string directory = Safe(scope.History, id);
        using var pins = new SandboxSnapshot();
        PinFailedRuntimeAncestors(pins, directory);
        string path = Safe(directory, "manifest.json"), payload = Payload(scope, id);
        if (!Directory.Exists(payload) || Directory.GetFileSystemEntries(directory).Length != 2)
            throw new IOException("备份目录不完整或含未知内容。");
        string json = StorageText(path);
        if (StorageHash(json) != id) throw new IOException("备份清单 SHA256 校验和不匹配。");
        var manifest = Json.Decode<StorageManifest>(json);
        if (manifest.Schema != 1 || manifest.ProfileId != scope.Profile.Id
            || manifest.WorkspaceId != Hashes.RootId(workspace.Root) || manifest.Folder != scope.Profile.Folder
            || manifest.Kind is not ("manual" or "before-restore") || manifest.Files is null
            || manifest.Files.Any(f => f is null || f.Bytes < 0) || Json.Encode(manifest) != json)
            throw new IOException("备份校验和或服务器归属不匹配。");
        if (verify && manifest.ScopeSha256 != ScopeHash(scope)) throw new IOException("持久目录或共享地图模式已变化，拒绝跨布局恢复。");
        if (verify && !Inventory(scope, payload).SequenceEqual(manifest.Files))
            throw new IOException("备份文件、长度或 SHA256 不匹配。");
        return manifest;
    }

    static void CopyStorageFile(string from, string to, StoredFile expected) {
        using var input = StorageRead(from);
        using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
            input.CopyTo(output);
            output.Flush(true);
        }
        using var copy = StorageRead(to);
        if (copy.Length != expected.Bytes || Convert.ToHexString(SHA256.HashData(copy)) != expected.Sha256)
            throw new IOException("备份或暂存校验失败：" + expected.Path);
    }
    static void CheckNoRestore(StorageScope scope) {
        if (StorageExists(Safe(scope.History, "restoring"))) throw new IOException("发现中断的恢复事务，请保持停服并核查恢复记录。");
    }
    StorageBackup SaveBackup(StorageScope scope, StoredFile[] current, string kind) {
        CheckNoRestore(scope);
        string nonce = Guid.NewGuid().ToString("N");
        var manifest = new StorageManifest(1, Hashes.RootId(workspace.Root), scope.Profile.Id, scope.Profile.Folder,
            ScopeHash(scope), DateTimeOffset.UtcNow, kind, nonce, current);
        string id = StorageHash(Json.Encode(manifest));
        string pending = Safe(scope.History, "incomplete-" + nonce);
        using var parents = new SandboxSnapshot();
        PinFailedRuntimeAncestors(parents, scope.History, create: true);
        ReserveStorage(pending);
        string payload = Safe(pending, "files");
        ReserveStorage(payload);
        using (var pins = new SandboxSnapshot()) {
            foreach (var file in current) {
                string source = LiveFile(scope, file.Path), target = Safe(payload, file.Path);
                PinFailedRuntimeAncestors(pins, Path.GetDirectoryName(source)!);
                PinFailedRuntimeAncestors(pins, Path.GetDirectoryName(target)!, create: true);
                CopyStorageFile(source, target, file);
            }
            WriteNewJson(Safe(pending, "manifest.json"), manifest);
        }
        if (!Inventory(scope).SequenceEqual(current) || workspace.SharedWorlds != scope.SharedWorlds)
            throw new IOException("备份时源文件或地图模式已变化，未发布备份。");
        Directory.Move(pending, Safe(scope.History, id));
        var result = Summary(id, ReadBackup(scope, id, verify: true));
        try { StorageAudit("storage-backup", scope.Profile.Id, result); }
        catch (Exception error) { throw new IOException($"备份 {id} 已保存，但审计写入失败，未继续操作。{error.Message}", error); }
        return result;
    }

    public StorageBackup CreateStorageBackup(ServerProfile profile) => WithStorage(profile, scope => {
        var files = Inventory(scope);
        if (files.Length == 0) throw new IOException("本服没有可备份的持久文件。");
        return SaveBackup(scope, files, "manual");
    });

    public StorageReport ListStorage(ServerProfile profile) => WithStorage(profile, scope => {
        var notes = new List<string>();
        var files = Inventory(scope, hash: false);
        var history = new List<StorageBackup>();
        if (Directory.Exists(scope.History)) {
            int ignored = 0, archives = 0;
            foreach (string entry in Directory.EnumerateFileSystemEntries(scope.History)) {
                string id = Path.GetFileName(entry);
                if (id.Equals("restoring", StringComparison.OrdinalIgnoreCase)) { notes.Add("恢复事务中断，请保持停服并核查。"); continue; }
                try {
                    if (id.StartsWith("archive-", StringComparison.Ordinal)) {
                        ValidateHash(id[8..]);
                        var receipt = Json.Decode<RestoreReceipt>(StorageText(Safe(entry, "result.json")));
                        if (receipt.SafetyId == id[8..] && receipt.Result is "committed" or "rolled-back") archives++;
                        else ignored++;
                        continue;
                    }
                    history.Add(Summary(id, ReadBackup(scope, id, verify: false)));
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException
                    or ArgumentException or OverflowException) { ignored++; }
            }
            if (archives > 0) notes.Add($"已保留 {archives} 份恢复事务归档，未计入备份大小。");
            if (ignored > 0) notes.Add($"另有 {ignored} 项未完成或无法核验的记录，已原样保留。");
        }
        var engines = new List<StorageEngine>();
        try {
            string store = Safe(workspace.Dependencies, "Core/Engines");
            if (Directory.Exists(store)) {
                var selected = new HashSet<string>(StringComparer.Ordinal);
                foreach (var server in workspace.Load()) {
                    ValidateId(server.Id);
                    string selection = Safe(workspace.Data, "runtime-selections/" + server.Id + ".json");
                    if (File.Exists(selection) && Json.Decode<RuntimeSelection>(StorageText(selection)).EngineRevision is string revision)
                        selected.Add(revision);
                }
                // Selection hits are informative only. Even a catalog miss cannot prove
                // absence of a reference in legacy runs, diagnostics or rollback state.
                foreach (var engine in new EngineLibrary(workspace).Catalog())
                    engines.Add(new(engine.Revision, engine.Name + " " + engine.Version, engine.Bytes,
                        selected.Contains(engine.Revision) ? "版本选择引用" : "未排除其他引用"));
                int entries = Directory.EnumerateFileSystemEntries(store).Count();
                if (entries > 0 && entries != engines.Count + 1)
                    notes.Add("引擎库含未索引或缺失的内容，已保护。");
            }
        } catch (Exception) { notes.Add("引擎库或引用无法完整读取，全部保留。"); }
        return new StorageReport(files.Sum(f => f.Bytes), files.Length,
            history.OrderByDescending(b => b.Created).ToArray(), engines.ToArray(), notes.ToArray());
    });

    RestorePlan PlanRestore(StorageScope scope, string id) {
        CheckNoRestore(scope);
        var target = ReadBackup(scope, id, verify: true).Files;
        // The engine can change between preview and restore. Check the target files, so a
        // compatible backup can also repair a mismatched live configuration.
        if (target.Any(f => EngineConfigs.Any(c => c.Path.Equals(f.Path, StringComparison.OrdinalIgnoreCase)))) {
            var selection = ReadSelection(scope.Profile);
            CheckCompatibility(scope.Profile, selection, selection.Enabled ? PlanPlugins(selection.Plugins) : [],
                backup: Payload(scope, id));
        }
        var current = Inventory(scope);
        var before = current.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var after = target.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
        var changes = new List<StorageChange>();
        foreach (string path in before.Keys.Union(after.Keys, StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)) {
            var old = before.GetValueOrDefault(path);
            var next = after.GetValueOrDefault(path);
            if (old == next) continue;
            string destination = LiveFile(scope, path);
            if ((old != null && next != null && old.Path != next.Path) || Directory.Exists(destination)
                || (old is null && File.Exists(destination))) throw new IOException("恢复路径冲突：" + path);
            for (string? parent = Path.GetDirectoryName(destination); parent != null; parent = Path.GetDirectoryName(parent))
                if (File.Exists(parent)) throw new IOException("恢复父目录被文件占用：" + path);
            changes.Add(new(path, old, next));
        }
        string hash = StorageHash(Json.Encode(new { backupId = id, scope.Profile.Id, scope.Profile.Folder, scope.Source, scope.Roots, current }));
        var preview = new StoragePreview(id, hash, changes.Count(c => c.Before == null),
            changes.Count(c => c.Before != null && c.After != null), changes.Count(c => c.After == null),
            changes.Sum(c => c.After?.Bytes ?? 0), changes.Take(60).Select(c =>
                (c.Before == null ? "新增" : c.After == null ? "移入归档" : "替换") + "  " + c.Path).ToArray());
        return new(preview, current, target, changes.ToArray());
    }
    public StoragePreview PreviewStorageRestore(ServerProfile profile, string id) =>
        WithStorage(profile, scope => PlanRestore(scope, id).Preview);

    public StorageRestore RestoreStorageBackup(ServerProfile profile, string id, string planSha256) =>
        WithStorage(profile, scope => {
            ValidateHash(planSha256);
            var plan = PlanRestore(scope, id);
            if (plan.Preview.PlanSha256 != planSha256) throw new IOException("恢复预览已失效，请重新核对文件变化。");
            if (plan.Changes.Length == 0) throw new IOException("文件已一致，无需恢复。");
            var safety = SaveBackup(scope, plan.Current, "before-restore");
            RestoreFiles(scope, plan, safety);
            return new StorageRestore(id, safety);
        });

    void RestoreFiles(StorageScope scope, RestorePlan plan, StorageBackup safety) {
        using var parents = new SandboxSnapshot();
        PinFailedRuntimeAncestors(parents, scope.History);
        string tx = Safe(scope.History, "restoring");
        string archive = Safe(scope.History, "archive-" + safety.Id);
        if (StorageExists(archive)) throw new IOException("恢复归档已存在。");
        ReserveStorage(tx);
        string result = "blocked";
        try {
            using var pins = new SandboxSnapshot();
            var moved = new Stack<string>();
            var created = new Stack<string>();
            void PinDestination(string path) {
                if (pins.Handles.ContainsKey(path)) return;
                NoLinks(path);
                if (Directory.Exists(path)) { PinFailedRuntimeAncestors(pins, path); return; }
                PinDestination(Path.GetDirectoryName(path)!);
                ReserveStorage(path);
                pins.Pin(path, true);
                created.Push(path);
                NoLinks(path);
            }
            void MoveVerified(string source, string target, StoredFile expected) {
                NoLinks(source); NoLinks(target);
                pins.Pin(source, false);
                CheckSingleFile(pins.Handles[source], source);
                pins.VerifyFile(source, expected.Bytes, expected.Sha256);
                // FileRenameInfo has ReplaceIfExists=false. Keep the same handle
                // until verification finishes so rollback cannot move a substitute.
                RenameFailedRuntimeDiagnostic(pins.Handles[source], target);
                moved.Push(source);
            }
            try {
                PinFailedRuntimeAncestors(pins, tx);
                WriteNewJson(Safe(tx, "restore.json"), new { plan.Preview, safety.Id, plan.Changes });
                foreach (var change in plan.Changes) {
                    if (change.After is not { } file) continue;
                    string source = Safe(Payload(scope, plan.Preview.BackupId), file.Path);
                    string staged = Safe(tx, "new/" + file.Path);
                    PinFailedRuntimeAncestors(pins, Path.GetDirectoryName(source)!);
                    PinFailedRuntimeAncestors(pins, Path.GetDirectoryName(staged)!, create: true);
                    CopyStorageFile(source, staged, file);
                }
                if (!Inventory(scope).SequenceEqual(plan.Current) || workspace.SharedWorlds != scope.SharedWorlds)
                    throw new IOException("恢复前源文件或地图模式已变化。");
                AssertSandboxStopped(scope.Profile, scope.Source);
                foreach (var change in plan.Changes) {
                    string target = LiveFile(scope, change.Path);
                    PinDestination(Path.GetDirectoryName(target)!);
                    if (change.Before is { } old) {
                        string saved = Safe(tx, "old/" + old.Path);
                        PinFailedRuntimeAncestors(pins, Path.GetDirectoryName(saved)!, create: true);
                        MoveVerified(target, saved, old);
                    }
                    if (change.After is { } next) MoveVerified(Safe(tx, "new/" + next.Path), target, next);
                }
                if (!Inventory(scope).SequenceEqual(plan.Target) || workspace.SharedWorlds != scope.SharedWorlds)
                    throw new IOException("恢复后文件清单或地图模式不一致。");
                StorageAudit("storage-restored", scope.Profile.Id, new { plan.Preview.BackupId, safety.Id });
                result = "committed";
            } catch (Exception cause) {
                var errors = new List<string>();
                foreach (var move in moved) {
                    try { RenameFailedRuntimeDiagnostic(pins.Handles[move], move); }
                    catch (Exception error) { errors.Add(error.Message); }
                }
                foreach (string directory in created) {
                    try { pins.Delete(directory); } // Kernel refuses non-empty directories.
                    catch (Exception error) { errors.Add(error.Message); }
                }
                try {
                    if (!Inventory(scope).SequenceEqual(plan.Current)) errors.Add("回滚清单不一致");
                } catch (Exception error) { errors.Add(error.Message); }
                if (errors.Count != 0) {
                    throw new IOException($"回滚未完成，请保持停服并核查 {tx}。安全备份 {safety.Id}。{cause.Message} / {errors[0]}", cause);
                }
                result = "rolled-back";
                throw new IOException($"恢复失败，已核验回滚。安全备份 {safety.Id}。{cause.Message}", cause);
            }
        } finally {
            if (result != "blocked") {
                try {
                    WriteNewJson(Safe(tx, "result.json"), new RestoreReceipt(result, safety.Id));
                    Directory.Move(tx, archive);
                } catch (Exception error) {
                    throw new IOException($"恢复结果 {result}，归档未完成，请保持停服并核查 {tx}。安全备份 {safety.Id}", error);
                }
            }
        }
    }
}
