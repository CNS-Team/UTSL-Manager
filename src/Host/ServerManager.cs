using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.IO.Pipes;
using System.Text;
namespace UTSLManager.Host;

sealed partial class ServerManager(Workspace workspace) {
    sealed class Session {
        public ConPty? Terminal;
        readonly object sampleLock = new();
        ProcessIdentity? sampled;
        long sampledAt;
        TimeSpan cpu;
        double? percent;
        // Piggyback on the existing list request. Never scan processes or sample an external PID.
        public (long Bytes, double? Cpu) Usage(ConPty terminal) {
            lock (sampleLock) {
                try {
                    var process = terminal.Process;
                    process.Refresh();
                    var bytes = process.WorkingSet64;
                    long now = Stopwatch.GetTimestamp();
                    bool reset = sampled != terminal.Identity;
                    var interval = Stopwatch.GetElapsedTime(sampledAt, now);
                    if (reset || interval.TotalSeconds >= 1) {
                        var total = process.TotalProcessorTime;
                        percent = reset || total < cpu ? null :
                            Math.Clamp(100d * (total - cpu).TotalSeconds / interval.TotalSeconds / Environment.ProcessorCount, 0, 100);
                        sampled = terminal.Identity;
                        sampledAt = now;
                        cpu = total;
                    }
                    return (bytes, percent);
                } catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) {
                    sampled = null;
                    return (0, null);
                }
            }
        }
        public readonly Queue<LogChunk> Chunks = new();
        public readonly object Sync = new();
        public readonly object FileSync = new();
        public readonly Queue<string> DeferredLog = new();
        public int DeferredChars;
        public long DroppedChars;
        public long Sequence;
        public int Characters;
        public string? Error;
        public string State = "STOPPED";
        public string? WorldPipe;
        public string? ShutdownPipe;
        public int? ExitCode;
        public Task Exit = Task.CompletedTask;
        public Task Cleanup = Task.CompletedTask;
        public bool OffSent;
        public string? StopSaveDetail;
        public RuntimeLaunch? Launch;
    }
    readonly ConcurrentDictionary<string, Session> sessions = new();
    readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new();
    readonly object filesGate = new();
    readonly SemaphoreSlim startupGate = new(1);
    // Admission, cancellation and the process creation commit share one lock.
    // startupGate spans the entire start/stop operation; never wait for it here.
    readonly object lifecycleSync = new();
    CancellationTokenSource? startupCancellation;
    Task startupTask = Task.CompletedTask;
    volatile StartupQueueState startupQueue = new(false);
    volatile StartupQueueState stopQueue = new(false);
    readonly object externalCacheSync = new();
    Dictionary<string, ProcessIdentity> externalCache = new(StringComparer.OrdinalIgnoreCase);
    long externalCacheAt;
    string externalCacheProfiles = "";
    async Task<Reply> Overview(ServerProfile profile, Session session) {
        string root = workspace.ServerDirectory(profile);
        int? port = null, total = null, running = null, online = null, plugins = null;
        try {
            using var doc = System.Text.Json.JsonDocument.Parse(LauncherSettings.Decode(File.ReadAllText(Workspace.Under(root, "config/config.json"))));
            var settings = doc.RootElement.GetProperty("launcher");
            port = settings.GetProperty("listenPort").GetInt32();
            total = settings.GetProperty("autoStartServers").GetArrayLength();
            var selection = new SharedRuntime(workspace).GetSelection(profile);
            if (selection.Enabled) plugins = selection.Plugins.Length;
            if (session.Terminal is { } terminal && terminal.Identity.IsCurrent()) {
                bool Current() => ReferenceEquals(session.Terminal, terminal) && terminal.Identity.IsCurrent();
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800));
                using var probe = new WorldReadiness(root);
                (running, online) = await probe.Overview(Current, timeout.Token);
                if (!Current()) running = online = null;
            }
        } catch (Exception) {
            // A failed status query must never be presented as zero players or leak a REST URL.
        }
        return new(true, Json.Encode(new { Online = online, Port = port, Running = running, Total = total, PluginCount = plugins }));
    }
    public ServerState[] Snapshot() {
        var profiles = workspace.Load();
        // Owned terminals already have a complete process identity. Do not scan
        // every process/module in Windows on each UI refresh to rediscover them.
        var owned = new Dictionary<string, ServerState>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in profiles)
            if (sessions.TryGetValue(p.Id, out var s) && s.Terminal is { } t && t.Identity.IsCurrent()) {
                var (memory, cpu) = s.Usage(t);
                owned[p.Id] = new(p, s.State, t.Identity, memory, s.Error, s.Launch?.Directory, s.Launch?.ManifestPath, cpu);
            }
        var externalProcesses = DisplayExternal(profiles.Where(p => !owned.ContainsKey(p.Id)));
        return profiles.Select(p => {
            if (owned.TryGetValue(p.Id, out var current)) return current;
            sessions.TryGetValue(p.Id, out var s);
            externalProcesses.TryGetValue(p.Id, out var external);
            // Display cache entries can outlive an exit, but may never confer ownership.
            if (external != null && !external.IsCurrent()) external = null;
            return new ServerState(p, external != null ? "EXTERNAL" : s?.State ?? "STOPPED", external, 0, s?.Error);
        }).ToArray();
    }
    Dictionary<string, ProcessIdentity> DisplayExternal(IEnumerable<ServerProfile> profiles) {
        lock (externalCacheSync) {
            var registered = profiles.ToArray();
            if (registered.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
            // A different unresolved set must not reuse a cache that omitted it.
            string key = Json.Encode(registered);
            if (externalCacheAt != 0 && externalCacheProfiles == key && Environment.TickCount64 - externalCacheAt < 900) return externalCache;
            var found = new Dictionary<string, ProcessIdentity>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in registered.Select(p => Path.GetFileNameWithoutExtension(p.Executable)).Distinct(StringComparer.OrdinalIgnoreCase))
            foreach (var proc in Process.GetProcessesByName(name)) using (proc) {
                try {
                    string? exe = proc.MainModule?.FileName;
                    if (!proc.HasExited && exe != null) foreach (var profile in registered)
                        if (MatchesExecutable(profile, exe)) found.TryAdd(profile.Id, new(proc.Id, proc.StartTime.ToUniversalTime().Ticks, exe));
                } catch { }
            }
            foreach (var profile in registered) if (RuntimeMarker(profile) is {} marker) found.TryAdd(profile.Id, marker);
            externalCache = found; externalCacheProfiles = key; externalCacheAt = Environment.TickCount64; return found;
        }
    }
    bool MatchesExecutable(ServerProfile profile, string executable) {
        if (string.Equals(workspace.ServerExecutable(profile), executable, StringComparison.OrdinalIgnoreCase)) return true;
        // A host restart must still recognize an old sandbox as external. Selection
        // changes must never turn an already running generation into an orphan.
        if (profile.Id.Length == 0 || profile.Id is "." or ".." || profile.Id.EndsWith('.')
            || profile.Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) return false;
        string readable = workspace.RuntimeRoot(profile);
        // Native full-path detection survives a missing marker or selection change.
        // Detection only denies duplicates; it never confers process ownership.
        if (string.Equals(Path.GetFullPath(Path.Combine(readable, profile.Executable)), executable, StringComparison.OrdinalIgnoreCase)) return true;
        if (workspace.Simple && string.Equals(Path.Combine(readable, Workspace.RuntimeFolder, profile.Executable),
            executable, StringComparison.OrdinalIgnoreCase)) return true;
        string slots = Path.Combine(workspace.Sandboxes, ".manager-slots", profile.Id);
        if (new[] { "previous", "pending" }.Any(slot => string.Equals(
            Path.GetFullPath(Path.Combine(slots, slot, profile.Executable)), executable, StringComparison.OrdinalIgnoreCase))) return true;
        string[] readableParts = Path.GetRelativePath(readable, executable).Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (readableParts.Length >= 2 && readableParts[0].StartsWith("run-", StringComparison.Ordinal)
            && int.TryParse(readableParts[0][4..], out int run) && run > 0
            && string.Equals(Path.GetFullPath(Path.Combine(readable, readableParts[0], profile.Executable)), executable, StringComparison.OrdinalIgnoreCase)) return true;
        string root = Path.GetFullPath(Path.Combine(workspace.Root, "Runtime", profile.Id));
        string relative = Path.GetRelativePath(root, executable);
        string[] parts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && Guid.TryParseExact(parts[0], "N", out _)
            && string.Equals(Path.GetFullPath(Path.Combine(root, parts[0], profile.Executable)), executable, StringComparison.OrdinalIgnoreCase);
    }
    ProcessIdentity? External(ServerProfile p) {
        if (RuntimeMarker(p) is {} marker) return marker;
        // This is a fresh control-path check, not the display cache. Still match
        // the full source/sandbox executable path, never grant ownership by name.
        foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(p.Executable))) using (proc) {
            try { if (!proc.HasExited && proc.MainModule?.FileName is {} exe && MatchesExecutable(p, exe)) return new(proc.Id, proc.StartTime.ToUniversalTime().Ticks, exe); } catch { }
        }
        return null;
    }
    ProcessIdentity? RuntimeMarker(ServerProfile profile) {
        string source = workspace.ServerDirectory(profile);
        string path = Workspace.Under(source, ".manager-runtime-process.json");
        if (!File.Exists(path)) return null;
        try {
            var marker = Json.Decode<RuntimeProcessMarker>(File.ReadAllText(path));
            if (!string.Equals(marker.ServerDirectory, source, StringComparison.OrdinalIgnoreCase) || !marker.Identity.IsCurrent()) return null;
            if (!string.Equals(marker.Identity.Executable, marker.Launch.Executable, StringComparison.OrdinalIgnoreCase)) return null;
            // The marker may deny a duplicate launch, never grant stop ownership.
            return marker.Identity;
        } catch (IOException) { throw; }
        catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or NullReferenceException) {
            throw new IOException("原服运行身份记录损坏，拒绝猜测是否可以再次启动", e);
        }
    }
    public async Task<Reply> Handle(Request request) {
        if (request.Action.StartsWith("live-", StringComparison.Ordinal)) return await MaintainPlugins(request);
        if (request.Action == "ping") return new(true, "后台就绪");
        if (request.Action == "list") return new(true, Servers: Snapshot(), StartupQueue: startupQueue, StopQueue: stopQueue);
        if (request.Action is "start" or "start-all" or "autostart") {
            var profiles = workspace.Load().Where(p => request.Action == "start" ? p.Id == request.Id : request.Action == "start-all" || p.AutoStart).ToArray();
            if (profiles.Length == 0) return new(false, "没有待启动的服务器");
            if (request.Action == "start" && Snapshot().Any(s => s.Profile.Id == request.Id && s.Identity != null)) return new(false, "同目录服务端已运行，拒绝重复启动");
            lock (lifecycleSync) {
                if (stopQueue.Active) return new(false, "停止队列正在运行", StartupQueue: startupQueue, StopQueue: stopQueue);
                if (!startupGate.Wait(0)) return new(false, "启动队列正在运行，请等待当前服务器全部世界就绪", StartupQueue: startupQueue);
                var cancellation = startupCancellation = new();
                startupQueue = new(true, Message: "按编号顺序启动；前一服全部世界就绪后继续", Order: profiles.Select(p => p.Id).ToArray());
                startupTask = Task.Run(() => RunStartupQueue(profiles, cancellation));
                return new(true, startupQueue.Message, StartupQueue: startupQueue, StopQueue: stopQueue);
            }
        }
        if (request.Action is "stop-all" or "stop" or "force-stop") {
            var profiles = workspace.Load().Where(p => request.Action == "stop-all" || p.Id == request.Id).ToArray();
            if (request.Action != "stop-all" && profiles.Length == 0) return new(false, "服务器不存在");
            Task<Reply> operation;
            lock (lifecycleSync) {
                if (stopQueue.Active) return new(false, "停止队列正在运行，拒绝重复停止", StopQueue: stopQueue);
                if (request.Action == "force-stop" && (request.Identity == null
                    || !sessions.TryGetValue(profiles[0].Id, out var s) || s.Terminal is not { } t
                    || request.Identity != t.Identity || !t.Identity.IsCurrent())) return new(false, "精确进程身份不匹配，拒绝停止");
                stopQueue = new(true, Message: "取消启动队列后，按各服设置逐个停止所属进程；外部进程将跳过", Order: profiles.Select(p => p.Id).ToArray());
                startupCancellation?.Cancel();
                var pendingStartup = startupTask;
                operation = Task.Run(() => RunStopQueue(profiles, pendingStartup, request.Action == "stop-all"));
                // stop-all must not hold an IPC connection through world saves or /off.
                if (request.Action == "stop-all") return new(true, stopQueue.Message, StartupQueue: startupQueue, StopQueue: stopQueue);
            }
            return await operation;
        }
        if (request.Action == "plugins") return new(true, Plugins: workspace.Plugins());
        if (request.Action == "engine-list") { lock (filesGate) return new(true, Engines: new EngineLibrary(workspace).Catalog()); }
        if (request.Action == "shared-library-list") { lock (filesGate) return new(true, Artifacts: new SharedRuntime(workspace).Catalog()); }
        if (request.Action == "shared-library-state") {
            lock (filesGate) { var library = new SharedRuntime(workspace); return new(true, Library: library.LibraryState()); }
        }
        if (request.Action == "shared-library-organize") {
            lock (filesGate) {
                var state = new SharedRuntime(workspace).OrganizeLibrary();
                workspace.Audit("plugin-library-organized", null, new { current = state.Current.Length, archived = state.Archived.Length });
                return new(true, "主目录仅保留每个插件的当前版本；历史版本已归档，可按 SHA256 回退", Library: state, Artifacts: state.Current.Concat(state.Archived).ToArray());
            }
        }
        if (request.Action == "shared-library-restore") {
            lock (filesGate) {
                var artifact = Json.Decode<PluginArtifact>(request.Value ?? "");
                var state = new SharedRuntime(workspace).SetLibraryCurrent(artifact);
                workspace.Audit("plugin-library-restored", null, artifact);
                return new(true, "已回退主库当前版本；运行中的沙箱与已保存的精确选择保持不变", Library: state, Artifacts: state.Current.Concat(state.Archived).ToArray());
            }
        }
        if (request.Action == "shared-library-cancel-import") {
            lock (filesGate) {
                var state = new SharedRuntime(workspace).CancelLibraryImport();
                workspace.Audit("plugin-library-incomplete-import-cancelled", null, new { });
                return new(true, "已取消尚未提交的导入并保留失败记录；主库和各服选择未改变", Library: state);
            }
        }
        if (request.Action == "shared-library-scan") {
            if (!startupGate.Wait(0)) return new(false,"启停或插件维护中，请稍后扫描");
            try {
                if (stopQueue.Active || startupQueue.Active) return new(false,"启停中，请稍后扫描");
                lock (filesGate) {
                    preview=null;
                    var (library, changes) = new SharedRuntime(workspace).ScanPluginDirectory();
                    workspace.Audit("plugin-directory-scan", null, new {changes});
                    return new(true, changes.Length==0 ? "没有新投放的 DLL。" :
                        $"已收录 {changes.Length} 个变动，保留历史版本。尚未切换运行版。", Artifacts:changes, Library:library);
                }
            } finally { startupGate.Release(); }
        }
        if (request.Action == "shared-library-import") {
            lock (filesGate) {
                var library = new SharedRuntime(workspace);
                library.Import(request.Files ?? []);
                return new(true, "已导入最新版主库；旧版本已归档，运行中版本保持锁定", Artifacts: library.Catalog(), Library: library.LibraryState());
            }
        }
        if (request.Action == "import") { lock (filesGate) { var p = workspace.Import(request.Value ?? ""); return new(true, "服务端包已复制，原目录未修改", Servers: Snapshot(), Path: workspace.ServerDirectory(p)); } }
        if (request.Action == "register-existing") { lock(filesGate){var p=workspace.RegisterExisting(request.Value??"");return new(true,"已登记原目录；未复制、未启动、未接管当前进程",Servers:Snapshot(),Path:workspace.ServerDirectory(p));} }
        if (request.Action == "library-add") { lock (filesGate) workspace.AddPlugins(request.Files ?? []); return new(true, "已导入插件库", Plugins: workspace.Plugins()); }
        if (request.Action == "shutdown-host") {
            if (startupQueue.Active || stopQueue.Active || Snapshot().Any(s => s.Identity != null)) return new(false, "仍有服务端或启停队列在运行，不能关闭后台");
            return new(true, "HOST_CAN_EXIT");
        }
        var profile = workspace.Load().SingleOrDefault(p => p.Id == request.Id) ?? throw new IOException("服务器不存在");
        var session = sessions.GetOrAdd(profile.Id, _ => new());
        if (request.Action == "overview") return await Overview(profile, session);
        if (request.Action == "runtime-selection") {
            lock (filesGate) return new(true, RuntimeSelection: new SharedRuntime(workspace).GetSelection(profile));
        }
        if (request.Action is "world-consoles" or "world-send") {
            if (session.Terminal is not { } worldTerminal || !worldTerminal.Identity.IsCurrent() || session.WorldPipe is null)
                return new(false, "没有所属的世界控制台；不会接管外部进程");
            if (request.Action == "world-send" && session.State != "RUNNING") return new(false, "全部世界尚未就绪，暂不发送世界命令");
            try {
                using var cancel = new CancellationTokenSource(2000);
                using var pipe = new NamedPipeClientStream(".", session.WorldPipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(cancel.Token);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
                await writer.WriteLineAsync(Json.Encode(new { Action = request.Action == "world-send" ? "send" : "read", request.World, request.Value, request.Cursor }).AsMemory(), cancel.Token);
                var reply = Json.Decode<Reply>(await reader.ReadLineAsync(cancel.Token) ?? throw new IOException("世界控制台已断开"));
                if (!worldTerminal.Identity.IsCurrent() || !ReferenceEquals(session.Terminal, worldTerminal)) return new(false, "世界控制台进程代际已变化");
                if (request.Action == "world-send" && reply.Ok) workspace.Audit("send-exact-world", profile.Id, new { worldTerminal.Identity, request.World });
                return reply;
            } catch (Exception e) when (e is IOException or OperationCanceledException) { return new(false, "世界控制台接口尚未连接；可查看宿主控制台"); }
        }
        if(request.Action=="read-config") {string path=Workspace.Under(workspace.ServerDirectory(profile),"config/config.json");return File.Exists(path)?new(true,File.ReadAllText(path)):new(false,"config/config.json 不存在");}
        if (request.Action == "read") { lock (session.Sync) return new(true, Log: new(session.Sequence, request.Cursor > session.Sequence || (session.Chunks.Count > 0 && request.Cursor < session.Chunks.Peek().Sequence - 1), session.Chunks.Where(c => c.Sequence > request.Cursor || request.Cursor > session.Sequence).ToArray())); }
        await gates.GetOrAdd(profile.Id, _ => new(1)).WaitAsync();
        try {
            switch (request.Action) {
                case "resize":
                    if(session.Terminal is not {} resize || !resize.Identity.IsCurrent())return new(false,"没有所属控制台");
                    string[] dimensions=(request.Value??"").Split('x');if(dimensions.Length!=2 || !int.TryParse(dimensions[0],out int cols) || !int.TryParse(dimensions[1],out int rows) || cols<30 || cols>240 || rows<10 || rows>100)throw new IOException("终端尺寸无效");
                    resize.Resize(cols,rows);return new(true);
                case "storage-list" or "storage-backup" or "storage-preview" or "storage-restore":
                    RequireStopped(profile, session);
                    lock (filesGate) return Maintenance(profile, request);
                case "save-launcher":
                    RequireStopped(profile, session);
                    lock (filesGate) LauncherSettings.Save(workspace, profile, request);
                    return new(true, "已备份并保存。下次启动生效。", Servers: Snapshot());
                case "save-config":
                    RequireStopped(profile,session);
                    lock (filesGate) LauncherSettings.Save(workspace, profile, request, native: true);
                    return new(true, "已备份并保存，下次启动生效。", Servers: Snapshot());
                case "send":
                    if (session.Terminal is not { } sender || !sender.Identity.IsCurrent()) return new(false, "没有可写入的所属控制台");
                    if (request.Identity != null && request.Identity != sender.Identity) return new(false, "控制台进程代际已变化");
                    string text = request.Value ?? "";
                    if (text.Length > 8192 || text.Contains('\0')) throw new IOException("命令过长或包含非法字符");
                    sender.Write(text); return new(true);
                case "save-profile":
                    RequireStopped(profile, session);
                    var updated = request.Profile ?? throw new IOException("缺少设置");
                    if (updated.Id != profile.Id || updated.Folder != profile.Folder || updated.Executable != profile.Executable || updated.ExistingDirectory != profile.ExistingDirectory) throw new IOException("禁止变更目录或程序身份");
                    if (updated.Ports.Any(p => p < 1 || p > 65535) || updated.Arguments.Any(a => a.Contains('\0')) || updated.StartupTimeoutSeconds is < 1 or > 3600) throw new IOException("设置无效");
                    lock (filesGate) LauncherSettings.SaveProfile(workspace, updated);
                    workspace.Audit("profile-update", profile.Id, updated); return new(true, "启动配置已保存；未改服务端原配置", Servers: Snapshot());
                case "apply-plugins":
                    RequireStopped(profile, session); lock (filesGate) workspace.ApplyPlugins(profile, request.Files ?? []); return new(true, "已备份并同步到停止的服务端，尚未加载");
                case "runtime-selection-save":
                    RequireStopped(profile, session);
                    lock (filesGate) new SharedRuntime(workspace).SaveSelection(profile, Json.Decode<RuntimeSelection>(request.Value ?? ""));
                    return new(true, "已保存此服插件与版本选择；下次启动生成独立沙箱", RuntimeSelection: new SharedRuntime(workspace).GetSelection(profile));
                case "engine-import-current":
                    RequireStopped(profile, session);
                    lock (filesGate) {
                        var engines = new EngineLibrary(workspace);
                        var artifact = engines.Import(profile);
                        return new(true, "已收录当前核心及代码依赖；未切换此服版本", Engines: engines.Catalog(), Path: artifact.Revision);
                    }
                case "runtime-import-current":
                    RequireStopped(profile, session);
                    lock (filesGate) {
                        string plugins = Workspace.Under(workspace.ServerDirectory(profile), "plugins");
                        var inputs = new List<string>();
                        if (Directory.Exists(plugins)) {
                            inputs.AddRange(Directory.GetFiles(plugins, "*.dll"));
                            foreach (var directory in Directory.GetDirectories(plugins)) {
                                Workspace.EnsureNoLinks(directory);
                                inputs.AddRange(Directory.GetFiles(directory, "*.dll"));
                            }
                        }
                        var library = new SharedRuntime(workspace);
                        var imported = library.Import(inputs.ToArray());
                        var selection = new RuntimeSelection(false, imported);
                        library.SaveSelection(profile, selection);
                        return new(true, "已收录原服插件并锁定版本；沙箱尚未启用", Artifacts: library.Catalog(), RuntimeSelection: selection);
                    }
                case "runtime-preview":
                    RequireStopped(profile, session);
                    lock (filesGate) {
                        var launch = new SharedRuntime(workspace).Prepare(profile);
                        return new(true, "已准备并校验运行目录；未创建服务端进程", Path: launch.Directory);
                    }
                case "runtime-compact":
                    RequireStopped(profile, session);
                    lock (filesGate) {
                        var library = new SharedRuntime(workspace);
                        if (!library.NamedSandboxesEnabled(profile)) {
                            if (Directory.Exists(workspace.RuntimeRoot(profile))) {
                                var plan = library.PlanLegacyRuntimeMigration(profile);
                                library.MigrateNamedSandboxes(profile, plan.PlanSha256);
                            } else library.EnableNamedSandboxes(profile);
                        }
                        workspace.Audit("runtime-named-retention-enabled", profile.Id, new { root = workspace.RuntimeRoot(profile), retainedPrevious = 1 });
                        return new(true, "已启用按 Server 目录命名的沙箱；最多保留一个上一版，未启动服务端", Path: workspace.RuntimeRoot(profile));
                    }
                default: return new(false, "未知操作");
            }
        } finally { gates[profile.Id].Release(); }
    }
    async Task RunStartupQueue(ServerProfile[] profiles, CancellationTokenSource cancellation) {
        string? current = null;
        var cancel = cancellation.Token;
        try {
            workspace.Audit("startup-queue-begin", null, new { order = profiles.Select(p => p.Id).ToArray() });
            foreach (var profile in profiles) {
                cancel.ThrowIfCancellationRequested();
                current = profile.Id;
                startupQueue = startupQueue with { CurrentId = current, Message = "等待全部世界就绪：" + profile.Name };
                var session = sessions.GetOrAdd(current, _ => new());
                // Validate readiness configuration before creating a process.
                using var readiness = new WorldReadiness(workspace.ServerDirectory(profile));
                if (profile.StartupTimeoutSeconds is < 1 or > 3600) throw new IOException("启动就绪超时范围必须为1–3600秒");
                var gate = gates.GetOrAdd(current, _ => new(1));
                ConPty terminal;
                await gate.WaitAsync(cancel);
                try {
                    RuntimeLaunch? prepared = null;
                    if (session.Terminal is not { } existing || !existing.Identity.IsCurrent()) {
                        if (External(profile) != null) throw new IOException("外部服务端正在运行，拒绝接管或重复启动");
                        // File scans, hashing and sandbox creation run on the queue worker,
                        // outside lifecycleSync so stop/cancel and UI status stay responsive.
                        cancel.ThrowIfCancellationRequested();
                        lock (filesGate) prepared = new SharedRuntime(workspace).Prepare(profile);
                        cancel.ThrowIfCancellationRequested();
                        await DatabaseReadiness.EnsureAsync(workspace, profile, cancel);
                    }
                    lock (lifecycleSync) {
                    cancel.ThrowIfCancellationRequested();
                    if (session.State is "STOPPING" or "STOP_TIMEOUT") throw new IOException("此服已请求停止，启动队列暂停");
                    if (session.Terminal is { } running && running.Identity.IsCurrent()) terminal = running;
                    else {
                        if (External(profile) != null) throw new IOException("外部服务端正在运行，拒绝接管或重复启动");
                        cancel.ThrowIfCancellationRequested();
                        terminal = Launch(profile, session, cancel, prepared ?? throw new IOException("运行目录尚未准备"));
                    }
                    session.State = "STARTING";
                    }
                } finally { gate.Release(); }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                timeout.CancelAfter(TimeSpan.FromSeconds(profile.StartupTimeoutSeconds));
                int identityRetries = 0;
                while (true) {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(session.Terminal, terminal) || session.State is "STOPPING" or "STOP_TIMEOUT" || terminal.Process.HasExited)
                        throw new IOException("就绪前进程已退出或已请求停止，后续服未启动");
                    // Windows may expose the PID before the executable path. Never accept a partial identity.
                    if (!terminal.Identity.IsCurrent()) {
                        if (++identityRetries > 10) throw new IOException("启动进程身份未能确认，后续服未启动");
                        await Task.Delay(150, timeout.Token);
                        continue;
                    }
                    var check = await readiness.Check(timeout.Token);
                    timeout.Token.ThrowIfCancellationRequested();
                    session.Error = check.Detail;
                    if (check.Ready) {
                        await gate.WaitAsync(timeout.Token);
                        try {
                            lock (lifecycleSync) {
                            timeout.Token.ThrowIfCancellationRequested();
                            if (!ReferenceEquals(session.Terminal, terminal) || !terminal.Identity.IsCurrent() || session.State != "STARTING")
                                throw new IOException("就绪核验期间进程状态变化，后续服未启动");
                            session.State = "RUNNING"; session.Error = null;
                            workspace.Audit("server-worlds-ready", current, new { terminal.Identity, detail = check.Detail });
                            }
                        } finally { gate.Release(); }
                        break;
                    }
                    startupQueue = startupQueue with { Message = profile.Name + " · " + check.Detail };
                    await Task.Delay(500, timeout.Token);
                }
            }
            cancel.ThrowIfCancellationRequested();
            startupQueue = startupQueue with { Active = false, CurrentId = null, Message = "启动队列完成，所有目标服的世界已就绪" };
            workspace.Audit("startup-queue-complete", null, startupQueue);
        } catch (Exception e) {
            string message = cancel.IsCancellationRequested ? "启动队列已取消；后续服务器未启动"
                : e is OperationCanceledException ? "世界启动等待超时；后续服务器未启动，请查看当前服控制台" : "启动队列暂停：" + e.Message;
            if (current != null && sessions.TryGetValue(current, out var session)) { if (session.State == "STARTING") session.State = cancel.IsCancellationRequested ? "START_CANCELLED" : "START_FAILED"; session.Error = message; }
            startupQueue = startupQueue with { Active = false, Message = message };
            workspace.Audit(cancel.IsCancellationRequested ? "startup-queue-cancelled" : "startup-queue-failed", current, new { message });
        } finally {
            lock (lifecycleSync) {
                if (ReferenceEquals(startupCancellation, cancellation)) startupCancellation = null;
                cancellation.Dispose(); startupGate.Release();
            }
        }
    }
    async Task<Reply> RunStopQueue(ServerProfile[] profiles, Task pendingStartup, bool all) {
        var results = new List<string>();
        bool ok = true, acquired = false;
        try {
            await pendingStartup;
            await startupGate.WaitAsync(); acquired = true;
            workspace.Audit("stop-queue-begin", null, new { all, order = profiles.Select(p => p.Id).ToArray() });
            foreach (var profile in profiles) {
                stopQueue = stopQueue with { CurrentId = profile.Id, Message = "保存并停止：" + profile.Name };
                var gate = gates.GetOrAdd(profile.Id, _ => new(1));
                await gate.WaitAsync();
                try {
                    var session = sessions.GetOrAdd(profile.Id, _ => new());
                    if (session.Terminal is not { } terminal || !terminal.Identity.IsCurrent()) {
                        var external = External(profile); // Always fresh for control decisions.
                        string reason = external != null ? "EXTERNAL_SKIPPED" : "ALREADY_STOPPED";
                        results.Add(profile.Id + ": " + reason);
                        workspace.Audit("stop-skipped", profile.Id, new { reason, external });
                        if (!all) ok = false;
                        continue;
                    }
                    try {
                        string detail = await StopOwned(profile, session, terminal);
                        results.Add(profile.Id + ": " + detail);
                    } catch (Exception e) {
                        ok = false;
                        // REST exception text can contain a token. Keep diagnostics structural.
                        string detail = e is IOException ? e.Message : "STOP_FAILED：" + e.GetType().Name;
                        session.Error = detail;
                        if (session.State is not ("STOP_SAVE_FAILED" or "STOP_IDENTITY_CHANGED" or
                            "STOP_NATIVE_FAILED_PRESERVED" or "STOP_NATIVE_EXIT_FAILED")) session.State = "STOP_FAILED";
                        results.Add(profile.Id + ": " + session.State + " " + detail);
                        workspace.Audit("stop-failed", profile.Id, new { terminal.Identity, session.State, detail });
                    }
                } finally { gate.Release(); }
            }
        } catch (Exception e) {
            ok = false; results.Add("STOP_QUEUE_FAILED：" + e.GetType().Name);
        } finally {
            lock (lifecycleSync) {
                // Publish the final queue state only after releasing its admission gate.
                if (acquired) startupGate.Release();
                stopQueue = stopQueue with { Active = false, CurrentId = null,
                    Message = (ok ? "停止队列完成：" : "停止队列存在失败：") + string.Join("；", results) };
            }
        }
        workspace.Audit("stop-queue-complete", null, new { ok, results });
        return new(ok, stopQueue.Message, Servers: Snapshot(), StartupQueue: startupQueue, StopQueue: stopQueue);
    }
    async Task<string> StopOwned(ServerProfile profile, Session session, ConPty terminal) {
        bool Current() => ReferenceEquals(session.Terminal, terminal) && terminal.Identity.IsCurrent();
        void RequireCurrent() {
            if (!Current()) { session.State = "STOP_IDENTITY_CHANGED"; throw new IOException("STOP_IDENTITY_CHANGED：拒绝操作已变化的所属终端或进程"); }
        }
        RequireCurrent();
        if (session.ShutdownPipe is not null)
            return await StopManaged(profile, session, terminal);
        var exited = session.Exit;
        var cleanup = session.Cleanup;
        if (!session.OffSent && !profile.StopWithoutWorldSave) {
            session.State = "SAVING"; session.Error = null;
            try {
                using var readiness = new WorldReadiness(workspace.ServerDirectory(profile));
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                session.StopSaveDetail = await readiness.SaveRunning(Current, (world, outcome) => {
                    workspace.Audit("stop-world-save", profile.Id, new { terminal.Identity, world, outcome });
                    stopQueue = stopQueue with { Message = profile.Name + " · " + world + " · " + outcome };
                }, deadline.Token);
                RequireCurrent();
            } catch (Exception e) {
                session.State = "STOP_SAVE_FAILED";
                session.Error = "SAVE_FAILED：保存未全部确认，保留进程且未发送 /off；" + (e is IOException ? e.Message : e.GetType().Name);
                workspace.Audit("stop-save-failed-preserved", profile.Id, new { terminal.Identity, detail = session.Error });
                throw new IOException(session.Error);
            }
        }
        session.State = "STOPPING";
        var deadlineOff = Task.Delay(TimeSpan.FromSeconds(20));
        if (!session.OffSent) {
            RequireCurrent(); session.OffSent = true; // Before scheduling the potentially blocking pipe write.
            string stopCommand = profile.StopWithoutWorldSave ? "/off-nosave\r" : "/off\r";
            if (profile.StopWithoutWorldSave) {
                session.StopSaveDetail = "WORLD_SAVE_SKIPPED_BY_PROFILE";
                workspace.Audit("stop-world-save-skipped-by-profile", profile.Id, terminal.Identity);
            }
            workspace.Audit("graceful-stop-once", profile.Id, terminal.Identity);
            _ = Task.Run(() => {
                try { if (Current()) terminal.Write(stopCommand); }
                catch (Exception e) { workspace.Audit("stop-off-write-failed", profile.Id, new { terminal.Identity, error = e.GetType().Name }); }
            });
        }
        if (await Task.WhenAny(exited, deadlineOff) != exited) {
            // Never tree-kill or find a process by name. Recheck the very same
            // terminal object and complete identity immediately before Kill(false).
            lock (lifecycleSync) {
                if (!exited.IsCompleted) {
                    RequireCurrent();
                    terminal.Process.Kill(entireProcessTree: false);
                    workspace.Audit("stop-residual-single-pid", profile.Id, terminal.Identity);
                }
            }
        }
        await exited.WaitAsync(TimeSpan.FromSeconds(10));
        await cleanup.WaitAsync(TimeSpan.FromSeconds(10)); // Includes draining and flushing the last log chunk.
        session.State = "STOPPED"; session.Error = null;
        return "STOPPED; " + session.StopSaveDetail;
    }

    async Task<string> StopManaged(ServerProfile profile, Session session, ConPty terminal) {
        session.State = "STOPPING";
        session.Error = null;
        try {
            if (!session.OffSent) {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await ManagedShutdownChannel.RequestAsync(session.ShutdownPipe!, terminal.Identity,
                    saveWorlds: !profile.StopWithoutWorldSave, deadline.Token);
                session.OffSent = true;
                workspace.Audit("managed-shutdown-accepted", profile.Id,
                    new { terminal.Identity, SaveWorlds = !profile.StopWithoutWorldSave });
            }
            await session.Cleanup.WaitAsync(TimeSpan.FromSeconds(90));
            workspace.Audit("managed-shutdown-exited", profile.Id, new { terminal.Identity, session.ExitCode });
            if (session.ExitCode != 0)
                throw new IOException("MANAGED_SHUTDOWN_EXIT_FAILED：退出码 " + session.ExitCode);
            return "STOPPED; MANAGED_SHUTDOWN_EXIT_0";
        } catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or UnauthorizedAccessException) {
            session.State = terminal.Identity.IsCurrent() ? "STOP_NATIVE_FAILED_PRESERVED" : "STOP_NATIVE_EXIT_FAILED";
            session.Error = error is TimeoutException or OperationCanceledException
                ? "MANAGED_SHUTDOWN_TIMEOUT：等待本机退出请求或进程收尾超时"
                : error.Message;
            workspace.Audit("managed-shutdown-failed", profile.Id, new { terminal.Identity, session.State, session.Error });
            throw new IOException(session.Error, error);
        }
    }

    ConPty Launch(ServerProfile profile, Session session, CancellationToken cancel, RuntimeLaunch launch) {
        string? worldPath = workspace.Simple && workspace.SharedWorlds && launch.GenerationId.Length != 0
            ? ManagedWorlds.Validate(workspace, profile) : null;
        string exe = launch.Executable;
        if (!File.Exists(exe)) throw new IOException("服务端程序缺失");
        foreach (int port in profile.Ports) {
            if (port < 1 || port > 65535) throw new IOException("端口范围错误");
            var listener = new TcpListener(IPAddress.Any, port); try { listener.Start(); } finally { listener.Stop(); }
        }
        session.State = "STARTING"; session.Error = null;
        session.OffSent = false; session.StopSaveDetail = null;
        session.ExitCode = null;
        ConPty terminal;
        session.WorldPipe = "UTSLWorlds_" + Guid.NewGuid().ToString("N");
        session.ShutdownPipe = profile.UseManagedLauncherShutdown ? "UTSLShutdown_" + Guid.NewGuid().ToString("N") : null;
        cancel.ThrowIfCancellationRequested();
        FileStream lease;
        try {
            lease = new FileStream(Workspace.Under(workspace.ServerDirectory(profile), ".manager-runtime-owner.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        } catch (IOException e) { throw new IOException("原服数据目录已由另一管理器占用，拒绝并发启动", e); }
        try {
            cancel.ThrowIfCancellationRequested();
            if (External(profile) != null) throw new IOException("原服已存在运行代次，拒绝重复启动");
            string? savePath = workspace.Compact ? launch.Directory : null;
            terminal = new(exe, launch.Directory, profile.Arguments, profile.HeadlessWorlds, session.WorldPipe, session.ShutdownPipe, savePath, worldPath);
        }
        catch { lease.Dispose(); session.State = "ERROR"; throw; }
        session.Terminal = terminal; session.Launch = launch;
        var drain = terminal.Drain(text => Append(profile.Id, session, text));
        session.Exit = terminal.Process.WaitForExitAsync();
        var exited = session.Exit;
        session.Cleanup = Task.Run(async () => {
            try {
                await exited;
                session.ExitCode = terminal.Process.ExitCode;
                await Task.Run(terminal.Dispose); await drain;
                Append(profile.Id, session, "\r\n[manager] 进程已退出\r\n");
            } finally {
                lease.Dispose();
                lock (lifecycleSync) {
                    if (ReferenceEquals(session.Terminal, terminal)) {
                        session.Terminal = null; session.WorldPipe = null; session.ShutdownPipe = null; session.State = "STOPPED";
                    }
                }
            }
        });
        // Cleanup owns the process and lease before any fallible evidence IO.
        workspace.Audit("start-owned-conpty", profile.Id, new { terminal.Identity, launch.Directory, launch.ManifestPath, launch.GenerationId });
        Json.Save(Path.Combine(workspace.Data, "runs", profile.Id + ".json"), terminal.Identity);
        Json.Save(Path.Combine(workspace.Data, "runtime-runs", profile.Id + ".json"), new { terminal.Identity, launch });
        Json.Save(Workspace.Under(workspace.ServerDirectory(profile), ".manager-runtime-process.json"),
            new RuntimeProcessMarker(workspace.ServerDirectory(profile), terminal.Identity, launch));
        return terminal;
    }
    void RequireStopped(ServerProfile profile, Session session) {
        if (startupQueue.Active || stopQueue.Active) throw new IOException("启停队列运行中，拒绝修改待启动或停止中的服务端");
        if (session.Terminal?.Identity.IsCurrent() == true || External(profile) != null) throw new IOException("必须先停止目标服，拒绝修改运行中的服务端");
    }
    void Append(string id, Session s, string text) {
        lock (s.Sync) {
            s.Chunks.Enqueue(new(++s.Sequence, text)); s.Characters += text.Length;
            while (s.Characters > 1_000_000 && s.Chunks.Count > 1) s.Characters -= s.Chunks.Dequeue().Text.Length;
        }
        // Disk errors must not escape into ConPty.Drain: an unread console can
        // block Windows console calls and eventually the game process itself.
        lock (s.FileSync) {
            try {
                string path = Path.Combine(workspace.Data, "logs", id + ".ansi.log");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > 20_000_000)
                    File.Move(path, path + ".1", true);
                using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) {
                    if (s.DroppedChars > 0)
                        writer.WriteLine($"\r\n[manager] 日志写入中断，已跳过 {s.DroppedChars} 个字符");
                    foreach (string chunk in s.DeferredLog) writer.Write(chunk);
                    writer.Write(text);
                }
                s.DeferredLog.Clear();
                s.DeferredChars = 0;
                s.DroppedChars = 0;
            } catch (Exception error) when (error is IOException or UnauthorizedAccessException) {
                s.DeferredLog.Enqueue(text);
                s.DeferredChars += text.Length;
                while (s.DeferredChars > 262_144) {
                    int length = s.DeferredLog.Dequeue().Length;
                    s.DeferredChars -= length;
                    s.DroppedChars += length;
                }
            }
        }
    }
}
