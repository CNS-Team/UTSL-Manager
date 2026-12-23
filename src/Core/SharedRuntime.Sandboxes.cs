using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UTSLManager;

public sealed partial class SharedRuntime {
    const string SandboxOwnerFile = ".manager-sandbox.json";
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SandboxPreparations = new(StringComparer.OrdinalIgnoreCase);
    sealed class SandboxPreparation(string key) : IDisposable {
        public void Dispose() => SandboxPreparations.TryRemove(key, out _);
    }
    IDisposable EnterSandboxPreparation(ServerProfile profile) {
        ValidateId(profile.Id);
        string key = workspace.Root + "/" + profile.Id;
        if (!SandboxPreparations.TryAdd(key, 0)) throw new IOException("BLOCKED_SANDBOX_PREPARE_BUSY");
        return new SandboxPreparation(key);
    }
    sealed record SandboxOwner(int Schema, string Workspace, string ProfileId, string Folder,
        string ServerDirectory, string GenerationId, string ManifestSha256, string PolicySha256);
    sealed record SandboxIndex(int Schema, string Workspace, string ProfileId, string Folder,
        string ServerDirectory, SandboxOwner? Current, SandboxOwner? Previous);
    sealed record SandboxPaths(string Current, string Previous, string Pending, string Retiring, string Index,
        SandboxIndex State, RuntimeManifest? ReuseCandidate);
    string SandboxSlotRoot(ServerProfile profile) => Safe(workspace.Sandboxes, ".manager-slots/" + profile.Id);
    string SandboxIndexPath(ServerProfile profile) { ValidateId(profile.Id); return Safe(workspace.Data, "runtime-slots/" + profile.Id + ".json"); }
    public bool NamedSandboxesEnabled(ServerProfile profile) => File.Exists(SandboxIndexPath(profile));
    void AssertNoSandboxTransaction(ServerProfile profile) {
        string slots = SandboxSlotRoot(profile);
        static bool Occupied(string path) => File.Exists(path) || Directory.Exists(path);
        if (Occupied(Safe(slots, "grouping")) || Occupied(Safe(slots, "publish-intent.json")) || Occupied(Safe(slots, "legacy-migration.pending.json"))
            || Occupied(Safe(slots, "retiring")))
            throw new IOException("BLOCKED_SANDBOX_TRANSACTION_PRESERVED: " + slots);
        if (!NamedSandboxesEnabled(profile) && (File.Exists(Safe(workspace.RuntimeRoot(profile), SandboxOwnerFile))
            || (workspace.Simple && Directory.Exists(Safe(workspace.RuntimeRoot(profile), Workspace.RuntimeFolder)))))
            throw new IOException("BLOCKED_SANDBOX_INDEX_MISSING");
    }
    public void EnableNamedSandboxes(ServerProfile profile) {
        using var preparation = EnterSandboxPreparation(profile);
        ValidateLeaf(profile.Folder); ValidateLeaf(profile.Executable);
        string source = workspace.ServerDirectory(profile);
        using var ownerLease = LockSandboxSource(source);
        lock (Gate) {
            using var libraryLease = LockPluginLibrary();
            AssertNoSandboxTransaction(profile); AssertSandboxStopped(profile, source);
            if (NamedSandboxesEnabled(profile)) throw new IOException("BLOCKED_SANDBOX_ALREADY_ENABLED");
            string current = workspace.RuntimeRoot(profile), slots = SandboxSlotRoot(profile);
            if (Directory.Exists(current) || File.Exists(current) || Directory.Exists(slots) || File.Exists(slots))
                throw new IOException("BLOCKED_SANDBOX_EXPLICIT_LEGACY_MIGRATION_REQUIRED");
            if (profile.Folder.Equals(".manager-slots", StringComparison.OrdinalIgnoreCase)) throw new IOException("BLOCKED_SANDBOX_RESERVED_FOLDER");
            string index = SandboxIndexPath(profile); CreateDirectory(Path.GetDirectoryName(index)!);
            WriteNewJson(index, new SandboxIndex(1, workspace.Root, profile.Id, profile.Folder, source, null, null));
        }
    }

    static FileStream LockSandboxSource(string source) {
        try {
            return new FileStream(Safe(source, ".manager-runtime-owner.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        } catch (IOException e) { throw new IOException("BLOCKED_SANDBOX_EXTERNAL_OWNER", e); }
    }
    static bool SamePath(string a, string b) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(a))
        .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
    static bool InsidePath(string file, string root) => Path.GetFullPath(file).StartsWith(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    void AssertSandboxStopped(ServerProfile profile, string source) {
        string markerPath = Safe(source, ".manager-runtime-process.json");
        if (File.Exists(markerPath)) {
            try {
                var marker = Json.Decode<RuntimeProcessMarker>(File.ReadAllText(markerPath));
                if (!SamePath(marker.ServerDirectory, source) || marker.Identity is not { Pid: > 0, StartedUtcTicks: > 0 }
                    || marker.Launch is null || !Path.IsPathFullyQualified(marker.Identity.Executable)
                    || !SamePath(marker.Identity.Executable, marker.Launch.Executable)
                    || !SamePath(marker.Launch.Directory, Path.GetDirectoryName(marker.Launch.Executable)!))
                    throw new IOException("BLOCKED_SANDBOX_MARKER_MISMATCH");
                Process? process = null;
                try { process = Process.GetProcessById(marker.Identity.Pid); } catch (ArgumentException) { }
                using (process) {
                    if (process is not null && !process.HasExited && process.StartTime.ToUniversalTime().Ticks == marker.Identity.StartedUtcTicks) {
                        // Same PID + start time but a mismatched/unreadable path is unknown, never stopped.
                        if (!SamePath(process.MainModule?.FileName ?? throw new IOException("BLOCKED_SANDBOX_PROCESS_UNKNOWN"), marker.Identity.Executable))
                            throw new IOException("BLOCKED_SANDBOX_MARKER_PROCESS_PATH");
                        throw new IOException("BLOCKED_SANDBOX_RUNNING_MARKER");
                    }
                }
            } catch (Exception e) when (e is not IOException) { throw new IOException("BLOCKED_SANDBOX_MARKER_UNREADABLE", e); }
        }
        // Fresh native scan, including old run-N/GUID generations without a marker.
        string named = workspace.RuntimeRoot(profile);
        string old = Safe(workspace.Root, "Runtime/" + profile.Id);
        string slots = Safe(workspace.Sandboxes, ".manager-slots/" + profile.Id);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(profile.Executable))) using (process) {
            try {
                if (process.HasExited) continue;
                string exe = process.MainModule?.FileName ?? throw new IOException("BLOCKED_SANDBOX_PROCESS_UNKNOWN");
                if (SamePath(exe, Path.Combine(source, profile.Executable)) || InsidePath(exe, named)
                    || InsidePath(exe, old) || InsidePath(exe, slots))
                    throw new IOException("BLOCKED_SANDBOX_RUNNING_NATIVE: " + process.Id);
            } catch (InvalidOperationException) when (process.HasExited) { }
            catch (System.ComponentModel.Win32Exception e) { throw new IOException("BLOCKED_SANDBOX_PROCESS_UNREADABLE", e); }
        }
    }
    static string ReadJunction(string path) {
        byte[] reparse = new byte[16384];
        using var handle = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900A8, [], 0, reparse, reparse.Length, out int bytes, IntPtr.Zero)
            || bytes < 8 || BitConverter.ToUInt32(reparse) != 0xA0000003u)
            throw new IOException("BLOCKED_SANDBOX_REPARSE_TAG");
        return new DirectoryInfo(path).LinkTarget ?? throw new IOException("BLOCKED_SANDBOX_LINK_TARGET");
    }

    // Only the executable subtree rotates. The data junction stays outside every
    // generation, and must never be traversed by cleanup or move with Previous.
    string GroupRuntime(ServerProfile profile, string source, string home, string slots, SandboxIndex state) {
        if (!workspace.Simple) return home;
        if (InsidePath(source, workspace.Sandboxes) || InsidePath(home, source) || SamePath(home, source))
            throw new IOException("BLOCKED_SANDBOX_DATA_OVERLAP");
        string current = Safe(home, Workspace.RuntimeFolder);
        string data = Path.Combine(home, Workspace.DataFolder);
        if (Directory.Exists(home) && !File.Exists(Safe(home, SandboxOwnerFile))) {
            var entries = Directory.GetFileSystemEntries(home);
            if (entries.Any(p => !SamePath(p, data) && !SamePath(p, current)) ||
                !entries.Any(p => SamePath(p, data)) || !SamePath(ReadJunction(data), source))
                throw new IOException("BLOCKED_SANDBOX_GROUP_LAYOUT");
            return current;
        }

        // Validate both generations before relocating a stopped, flat v3 sandbox.
        // A partial grouping is preserved and blocks any subsequent preparation.
        CheckSandboxSlot(profile, source, home, state.Current);
        AssertSandboxStopped(profile, source);
        CreateDirectory(slots);
        string staging = Safe(slots, "grouping");
        // Never rename a parent containing the just-moved executable directory.
        // Windows Server can deny that second rename even after a clean shutdown.
        bool relocating = state.Current != null;
        if (relocating) Directory.Move(home, staging);
        bool created = false;
        try {
            if (!CreateExclusiveDirectory(home, IntPtr.Zero))
                throw new IOException("BLOCKED_SANDBOX_GROUP_PENDING",
                    new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
            created = true;
            CreateJunction(data, source);
            if (relocating) {
                for (int attempt = 0; ; attempt++) {
                    try { Directory.Move(staging, current); break; }
                    catch (IOException ex) when (attempt < 4 && (ex.HResult & 0xffff) is 5 or 32 &&
                        Directory.Exists(staging) && !Directory.Exists(current)) {
                        Thread.Sleep(150 * (attempt + 1));
                        NoLinks(home); NoLinks(staging);
                        if (!SamePath(ReadJunction(data), source))
                            throw new IOException("BLOCKED_SANDBOX_GROUP_LAYOUT", ex);
                    }
                }
            }
        } catch (Exception error) {
            try {
                if (created) {
                    NoLinks(home);
                    if (Directory.Exists(data) && SamePath(ReadJunction(data), source))
                        Directory.Delete(data, false);
                    Directory.Delete(home, false);
                }
                if (relocating) Directory.Move(staging, home);
            } catch (Exception rollback) {
                error.Data["SandboxRollbackError"] = rollback.ToString();
            }
            throw;
        }
        return current;
    }

    SandboxPaths CreateReadableRuntime(ServerProfile profile, string source, string generation) {
        ValidateLeaf(profile.Folder);
        if (profile.Folder.Equals(".manager-slots", StringComparison.OrdinalIgnoreCase))
            throw new IOException("BLOCKED_SANDBOX_RESERVED_FOLDER");
        string current = workspace.RuntimeRoot(profile);
        string slots = Safe(workspace.Sandboxes, ".manager-slots/" + profile.Id);
        string previous = Safe(slots, "previous"), pending = Safe(slots, "pending");
        string index = Safe(workspace.Data, "runtime-slots/" + profile.Id + ".json");
        var state = new SandboxIndex(1, workspace.Root, profile.Id, profile.Folder, source, null, null);
        if (File.Exists(index)) {
            state = Json.Decode<SandboxIndex>(File.ReadAllText(index));
            if (state.Schema != 1 || !SamePath(state.Workspace, workspace.Root) || state.ProfileId != profile.Id
                || state.Folder != profile.Folder || !SamePath(state.ServerDirectory, source))
                throw new IOException("BLOCKED_SANDBOX_INDEX_OWNER");
        }
        if (Directory.Exists(pending) || File.Exists(pending)) throw new IOException("BLOCKED_SANDBOX_PENDING_PRESERVED: " + pending);
        CheckSandboxSlot(profile, source, previous, state.Previous);
        current = GroupRuntime(profile, source, current, slots, state);
        var manifest = CheckSandboxSlot(profile, source, current, state.Current);
        if (workspace.Simple && manifest?.Mappings.FirstOrDefault(m => m.Path == "Core") is { } core) {
            string original = Safe(source, "Core");
            if (SamePath(core.Target, original) && !Directory.Exists(original)) {
                // Both generations and the actual junction have been checked. Do
                // not recreate anything when a competing data location appears.
                AssertSandboxStopped(profile, source);
                string other = PersistentTarget(profile, source, "Core");
                if (File.Exists(other) || Directory.Exists(other) || !CreateExclusiveDirectory(original, IntPtr.Zero))
                    throw new IOException("BLOCKED_SANDBOX_CORE_CONFLICT");
                NoLinks(original);
            }
        }
        var paths = new SandboxPaths(current, previous, pending, Safe(slots, "retiring"), index, state, workspace.Simple ? manifest : null);
        if (paths.ReuseCandidate is not null) return paths;
        StartPending(profile, source, generation, paths);
        return paths;
    }
    void StartPending(ServerProfile profile, string source, string generation, SandboxPaths paths) {
        string current = paths.Current, pending = paths.Pending;
        CreateDirectory(Path.GetDirectoryName(current)!);
        CreateDirectory(Path.GetDirectoryName(pending)!);
        // Planning may have taken time. Reserve atomically instead of adopting
        // a directory that appeared since the initial slot inspection.
        if (!CreateExclusiveDirectory(pending, IntPtr.Zero))
            throw new IOException("BLOCKED_SANDBOX_PENDING_PRESERVED: " + pending,
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
        WriteNewJson(Safe(pending, "prepare-intent.json"), new { schema = 1, workspace = workspace.Root, profile.Id, profile.Folder, source, generation });
    }
    RuntimeManifest? CheckSandboxSlot(ServerProfile profile, string source, string path, SandboxOwner? owner) {
        if (owner is null) {
            if (Directory.Exists(path) || File.Exists(path)) throw new IOException("BLOCKED_SANDBOX_UNOWNED: " + path);
            return null;
        }
        using var snapshot = InspectSandbox(profile, source, path, owner);
        return snapshot.Manifest;
    }
    sealed class SandboxSnapshot : IDisposable {
        public RuntimeManifest? Manifest { get; set; }
        public readonly Dictionary<string, SafeFileHandle> Handles = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<string> Files = [], Directories = [], Links = [];
        public void Pin(string path, bool directory, bool deletable = true) => Handles.Add(path, PinSandboxEntry(path, directory, deletable));
        public Stream Read(string path) => new FileStream(new SafeFileHandle(Handles[path].DangerousGetHandle(), false), FileAccess.Read);
        public string Text(string path) { using var stream = Read(path); stream.Position = 0; using var reader = new StreamReader(stream); return reader.ReadToEnd(); }
        public void VerifyFile(string path, long? bytes, string sha) {
            ValidateHash(sha);
            using var stream = Read(path); stream.Position = 0;
            if ((bytes is not null && stream.Length != bytes) || Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)) != sha)
                throw new IOException("BLOCKED_SANDBOX_FILE_SHA_OR_LENGTH: " + path);
        }
        public readonly HashSet<string> SharedFiles = new(StringComparer.OrdinalIgnoreCase);

        [StructLayout(LayoutKind.Sequential)]
        struct FileStandardInfo {
            public long AllocationSize, EndOfFile;
            public uint NumberOfLinks;
            public byte DeletePending, Directory;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out FileStandardInfo info, int size);

        public static bool HasOtherLinks(string path) {
            if (!OperatingSystem.IsWindows()) return false;
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!GetFileInformationByHandleEx(handle, 1, out var info, Marshal.SizeOf<FileStandardInfo>()))
                throw new IOException("无法检查硬链接：" + path);
            return info.NumberOfLinks > 1;
        }

        static bool UnlinkSharedImage(SafeFileHandle handle) {
            const int standardInfo = 1, dispositionEx = 21;
            const int delete = 1, posixSemantics = 2;
            if (!GetFileInformationByHandleEx(handle, standardInfo, out var info, Marshal.SizeOf<FileStandardInfo>())
                || info.Directory != 0 || info.DeletePending != 0 || info.NumberOfLinks < 2) return false;
            int flags = delete | posixSemantics;
            return SetFileInformationByHandle(handle, dispositionEx, ref flags, sizeof(int));
        }
        public void Delete(string path) {
            int delete = 1;
            if (!SetFileInformationByHandle(Handles[path], 4, ref delete, sizeof(int))) {
                int error = Marshal.GetLastWin32Error();
                // Windows refuses legacy disposition on an image loaded through a sibling
                // hard link. Only unlink this pinned, verified name, never the shared image.
                if (error != 5 || !SharedFiles.Contains(path) || !UnlinkSharedImage(Handles[path]))
                    throw new IOException("BLOCKED_SANDBOX_UNLINK: " + path, new System.ComponentModel.Win32Exception(error));
            }
            Handles[path].Dispose();
        }
        public void Dispose() { foreach (var handle in Handles.Values) handle.Dispose(); }
    }
    static SafeFileHandle PinSandboxEntry(string path, bool directory, bool deletable = true) {
        // No delete sharing: a pinned ancestor cannot be renamed/replaced by a junction.
        uint access = directory ? 0x80u : 0x80000000u;
        if (deletable) access |= 0x10000u;
        var handle = CreateFileW(path, access, directory ? 3u : 1u,
            IntPtr.Zero, 3, directory ? 0x02200000u : 0x00200000u, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException("BLOCKED_SANDBOX_PIN: " + path, new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error())); }
        return handle;
    }
    SandboxSnapshot InspectSandbox(ServerProfile profile, string source, string root, SandboxOwner owner, bool legacy = false) {
        var snapshot = new SandboxSnapshot();
        try {
            NoLinks(root);
            if (!Directory.Exists(root) || owner.Schema != 1 || !SamePath(owner.Workspace, workspace.Root)
                || owner.ProfileId != profile.Id || owner.Folder != profile.Folder || !SamePath(owner.ServerDirectory, source)
                || !Guid.TryParseExact(owner.GenerationId, "N", out _)) throw new IOException("BLOCKED_SANDBOX_OWNER");
            // Pin every ancestor down to the volume, including the slot root, before enumeration.
            var ancestors = new Stack<string>();
            for (string? path = root; path != null; path = Path.GetDirectoryName(path)) ancestors.Push(path);
            foreach (string path in ancestors) snapshot.Pin(path, true, SamePath(path, root));
            NoLinks(root);
            var physicalFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var physicalDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "" };
            var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Visit(string directory) {
                foreach (string path in Directory.GetFileSystemEntries(directory)) {
                    string relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                    ValidateRelative(relative);
                    var attributes = File.GetAttributes(path);
                    bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                    snapshot.Pin(path, isDirectory);
                    if (File.GetAttributes(path) != attributes) throw new IOException("BLOCKED_SANDBOX_ENTRY_CHANGED");
                    if ((attributes & FileAttributes.ReparsePoint) != 0) {
                        // Only manager-created mount-point junctions, never symlinks or unknown tags.
                        if (!isDirectory) throw new IOException("BLOCKED_SANDBOX_REPARSE_FILE");
                        links.Add(relative, ReadJunction(path));
                        snapshot.Links.Add(path);
                    } else if (isDirectory) {
                        physicalDirectories.Add(relative); Visit(path); snapshot.Directories.Add(path);
                    } else { physicalFiles.Add(relative, path); snapshot.Files.Add(path); }
                }
            }
            Visit(root);
            string ownerPath = Safe(root, SandboxOwnerFile);
            if (!legacy && Json.Decode<SandboxOwner>(snapshot.Text(ownerPath)) != owner) throw new IOException("BLOCKED_SANDBOX_OWNER_MISMATCH");
            snapshot.VerifyFile(Safe(root, "runtime-manifest.json"), null, owner.ManifestSha256);
            snapshot.VerifyFile(Safe(root, "runtime-policy.json"), null, owner.PolicySha256);
            var manifest = Json.Decode<RuntimeManifest>(snapshot.Text(Safe(root, "runtime-manifest.json")));
            if (manifest.GenerationId != owner.GenerationId || manifest.ProfileId != profile.Id
                || !SamePath(manifest.ServerDirectory, source) || manifest.Executable != profile.Executable
                || manifest.Files is null || manifest.Mappings is null || manifest.Plugins is null)
                throw new IOException("BLOCKED_SANDBOX_MANIFEST_IDENTITY");
            var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SandboxOwnerFile, "runtime-manifest.json", "runtime-policy.json" };
            if (legacy) expectedFiles.Remove(SandboxOwnerFile);
            var expectedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "", "plugins" };
            void Parents(string relative) {
                for (string? parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    expectedDirectories.Add(parent.Replace(Path.DirectorySeparatorChar, '/'));
            }
            foreach (var file in manifest.Files) {
                ValidateRelative(file.Path); string relative = file.Path.Replace(Path.DirectorySeparatorChar, '/');
                if (!expectedFiles.Add(relative) || file.Mode is not ("verified-copy" or "verified-hardlink"))
                    throw new IOException("BLOCKED_SANDBOX_MANIFEST_FILE");
                Parents(relative);
                string path = Safe(root, relative);
                snapshot.VerifyFile(path, file.Bytes, file.Sha256);
                if (file.Mode == "verified-hardlink") snapshot.SharedFiles.Add(path);
            }
            var expectedLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var mapping in manifest.Mappings) {
                ValidateRelative(mapping.Path); string relative = mapping.Path.Replace(Path.DirectorySeparatorChar, '/'); Parents(relative);
                bool world = workspace.SharedWorlds && (relative.Equals("Worlds", StringComparison.OrdinalIgnoreCase)
                    || relative.Equals("world", StringComparison.OrdinalIgnoreCase) || relative.Equals("Core/Worlds", StringComparison.OrdinalIgnoreCase)
                    || relative.Equals("Core/world", StringComparison.OrdinalIgnoreCase) || relative.Equals("lib/Saves/Worlds", StringComparison.OrdinalIgnoreCase));
                string target = world ? workspace.Worlds : PersistentTarget(profile, source, relative);
                // Legacy v3 layouts kept the optional Core directory under the server.
                // Losing the empty target must not reassign an existing junction to
                // ManagerData. Only the original, pinned mapping can name that path.
                if (workspace.Simple && !legacy && relative == "Core" && !SamePath(mapping.Target, target)) {
                    string original = Safe(source, relative);
                    if (SamePath(mapping.Target, original) && !Directory.Exists(original) && !File.Exists(original)
                        && !Directory.Exists(target) && !File.Exists(target))
                        target = original;
                }
                if (mapping.Mode != "junction-server-persistent" || !SamePath(mapping.Target, target)
                    || !expectedLinks.Add(relative) || !links.TryGetValue(relative, out string? actual) || !SamePath(actual, target))
                    throw new IOException("BLOCKED_SANDBOX_MAPPING");
                NoLinks(target); // Never enumerate the persistent target.
            }
            // UTSL native startup can create an unmanifested, empty top-level x64.
            // Server/x64 may be absent; if present it must also be real and empty.
            // Never exempt other roots,
            // nested directories, payload files, or reparse points. Applies to both
            // stopped legacy migration and named slot inspection after a native run.
            if (physicalDirectories.Contains("x64") && !expectedDirectories.Contains("x64")
                && IsEmptyNativeX64(snapshot, root, source)) expectedDirectories.Add("x64");
            if (!expectedFiles.SetEquals(physicalFiles.Keys) || !expectedDirectories.SetEquals(physicalDirectories) || !expectedLinks.SetEquals(links.Keys))
                throw new IOException("BLOCKED_SANDBOX_UNKNOWN_CONTENT");
            snapshot.Manifest = manifest;
            snapshot.Directories.Add(root);
            return snapshot;
        } catch { snapshot.Dispose(); throw; }
    }
    static bool IsEmptyNativeX64(SandboxSnapshot snapshot, string root, string source) {
        string runtimeX64 = Safe(root, "x64"), sourceX64 = Safe(source, "x64");
        if (!Directory.Exists(runtimeX64) || File.Exists(sourceX64)) return false;
        // Hold the source and its ancestors against rename/reparse replacement.
        var ancestors = new Stack<string>();
        for (string? path = Directory.Exists(sourceX64) ? sourceX64 : source; path != null; path = Path.GetDirectoryName(path)) ancestors.Push(path);
        foreach (string path in ancestors) {
            if (snapshot.Handles.ContainsKey(path)) continue;
            NoLinks(path); snapshot.Pin(path, true, false); NoLinks(path);
        }
        NoLinks(sourceX64);
        return !Directory.EnumerateFileSystemEntries(runtimeX64).Any()
            && (Directory.Exists(sourceX64) ? !Directory.EnumerateFileSystemEntries(sourceX64).Any() : !File.Exists(sourceX64));
    }
    void RemoveExpiredSandbox(ServerProfile profile, string source, string path, SandboxOwner owner) {
        using var snapshot = InspectSandbox(profile, source, path, owner);
        AssertSandboxStopped(profile, source);
        // Delete the exact pinned objects, bottom-up. No path reopen and no recursive delete;
        // junction handles use OPEN_REPARSE_POINT, so only the link itself is unlinked.
        foreach (string entry in snapshot.Links) snapshot.Delete(entry);
        foreach (string entry in snapshot.Files) snapshot.Delete(entry);
        foreach (string entry in snapshot.Directories) snapshot.Delete(entry);
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, uint infoClass, ref int information, uint size);
    RuntimeLaunch PublishReadableRuntime(ServerProfile profile, string source, SandboxPaths paths, string generation) {
        string manifest = Safe(paths.Pending, "runtime-manifest.json"), policy = Safe(paths.Pending, "runtime-policy.json");
        var owner = new SandboxOwner(1, workspace.Root, profile.Id, profile.Folder, source, generation, Hashes.FileSha(manifest), Hashes.FileSha(policy));
        // Intent is diagnostic metadata for incomplete preparations, not runtime payload.
        File.Delete(Safe(paths.Pending, "prepare-intent.json"));
        WriteNewJson(Safe(paths.Pending, SandboxOwnerFile), owner);
        using (InspectSandbox(profile, source, paths.Pending, owner)) { }
        CheckSandboxSlot(profile, source, paths.Current, paths.State.Current);
        CheckSandboxSlot(profile, source, paths.Previous, paths.State.Previous);
        AssertSandboxStopped(profile, source);
        string intent = Safe(Path.GetDirectoryName(paths.Pending)!, "publish-intent.json");
        WriteNewJson(intent, new { status = "PUBLISH_IN_PROGRESS", paths.State, candidate = owner,
            paths.Current, paths.Previous, paths.Pending, paths.Retiring });
        // Migration can leave only Previous. Keep it until there is a Current to replace it.
        var expired = paths.State.Current is null ? null : paths.State.Previous;
        bool movedPrevious = false, movedCurrent = false, movedPending = false, committed = false;
        try {
            if (expired is not null) { Directory.Move(paths.Previous, paths.Retiring); movedPrevious = true; }
            if (paths.State.Current is not null) { Directory.Move(paths.Current, paths.Previous); movedCurrent = true; }
            Directory.Move(paths.Pending, paths.Current); movedPending = true;
            NoLinks(paths.Index);
            if (Json.Decode<SandboxIndex>(File.ReadAllText(paths.Index)) != paths.State)
                throw new IOException("BLOCKED_SANDBOX_INDEX_CHANGED");
            Json.Save(paths.Index, paths.State with { Current = owner, Previous = paths.State.Current ?? paths.State.Previous });
            committed = true;
            // Re-open and pin the retired tree at its new name. Only the committed
            // index permits reclaiming it, and only if it still matches its owner.
            if (expired is not null) RemoveExpiredSandbox(profile, source, paths.Retiring, expired);
            File.Delete(intent);
        } catch (Exception error) {
            // Once the index commits, directory rollback would contradict its owners.
            // Keep the committed layout and intent; the next Prepare fails closed.
            if (committed) { error.Data["SandboxIndexCommitted"] = true; throw; }
            try {
                if (movedPending) Directory.Move(paths.Current, paths.Pending);
                if (movedCurrent) Directory.Move(paths.Previous, paths.Current);
                if (movedPrevious) Directory.Move(paths.Retiring, paths.Previous);
            } catch (Exception rollbackError) { error.Data["SandboxRollbackError"] = rollbackError.ToString(); }
            throw;
        }
        return new(paths.Current, Safe(paths.Current, profile.Executable), Safe(paths.Current, "runtime-manifest.json"), generation);
    }
}
