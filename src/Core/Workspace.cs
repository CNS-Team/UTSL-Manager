using System.Reflection;
using System.Text.Json;
namespace UTSLManager;

public sealed class Workspace {
    readonly object auditGate = new();
    public string Root { get; }
    public bool Compact { get; }
    public bool Simple { get; }
    static bool IsSimple(string root) => File.Exists(Path.Combine(root, "依赖", "layout-v3.json"));
    public string Dependencies => Compact ? Path.Combine(Root, "依赖") : Root;
    public string Settings => Compact ? Path.Combine(Root, "服务器配置") : Root;
    public string Sandboxes => Simple ? Path.Combine(Dependencies, "Sandboxes") : Compact ? Path.Combine(Root, "启动沙箱") : Path.Combine(Root, "Core", "Runtime");
    public string Servers => Simple ? Settings : Path.Combine(Settings, "Server");
    public string Worlds => Path.Combine(Servers, Simple ? "地图" : "World");
    public bool SharedWorlds => File.Exists(Path.Combine(Data, "shared-worlds.json"));
    public const string RuntimeFolder = "运行环境";
    public const string DataFolder = "服数据";
    public string RuntimeRoot(ServerProfile profile) => Under(Sandboxes, profile.Folder);
    public string Library => Path.Combine(Root, "Plugins");
    internal string LibraryRoot => Compact ? Dependencies : Data;
    public string Data => Simple ? Path.Combine(Dependencies, "ManagerData") : Path.Combine(Settings, "Data");
    public static string DataDirectory(string root) => IsSimple(root) ? Path.Combine(root, "依赖", "ManagerData") : Directory.Exists(Path.Combine(root, "依赖"))
        ? Path.Combine(root, "服务器配置", "Data") : Path.Combine(root, "Data");
    public string Backups => Simple ? Path.Combine(Root, "备份") : Path.Combine(Settings, "Backups");
    public string Maps => Worlds;
    public string App => Path.Combine(Dependencies, "App");
    public string Pipe => "UTSL_Manager_" + Hashes.RootId(Root);
    public static string DesktopRoot(string? processPath, string baseDirectory) {
        var directory = new DirectoryInfo(Path.GetDirectoryName(processPath) ?? baseDirectory);
        if (directory.Name.Equals("manager", StringComparison.OrdinalIgnoreCase) &&
            directory.Parent?.Name.Equals("App", StringComparison.OrdinalIgnoreCase) == true &&
            directory.Parent.Parent is { } parent)
            return parent.Name == "依赖" ? parent.Parent!.FullName : parent.FullName;
        return string.Equals(Path.GetFileName(processPath), "UTSL-Manager.exe", StringComparison.OrdinalIgnoreCase)
            ? directory.FullName : Path.GetFullPath(Path.Combine(baseDirectory, "..", ".."));
    }
    public Workspace(string root) {
        Root = Path.GetFullPath(root);
        Compact = Directory.Exists(Path.Combine(Root, "依赖"));
        Simple = Compact && IsSimple(Root);
        if (Simple) {
            string marker = Under(Dependencies, "layout-v3.json");
            using var layout = JsonDocument.Parse(File.ReadAllText(marker));
            if (layout.RootElement.GetProperty("schema").GetInt32() != 3 ||
                Directory.Exists(Path.Combine(Settings, "Server")) || Directory.Exists(Path.Combine(Settings, "Data"))
                || Directory.Exists(Path.Combine(Root, "启动沙箱")))
                throw new IOException("新版目录与旧版冲突，请从停服备份迁移到空的新包。");
        }
        if (Compact && (Directory.Exists(Path.Combine(Root, "Server")) || File.Exists(Path.Combine(Root, "Data", "servers.json"))))
            throw new IOException("检测到两套服务器配置，请先完成目录迁移。");
        if (Compact) {
            EnsureNoLinks(Sandboxes);
            Directory.CreateDirectory(Sandboxes);
        }
        foreach (var path in new[] { Root, Servers, Library, Data, Backups, Maps }) {
            EnsureNoLinks(path); Directory.CreateDirectory(path);
        }
        if (Compact) SharedRuntime.MigratePluginDirectory(this);
    }
    public static void EnsureNoLinks(string path) {
        for (string? current = Path.GetFullPath(path); !string.IsNullOrEmpty(current); current = Directory.GetParent(current)?.FullName)
            if ((Directory.Exists(current) || File.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("不允许符号链接 / 重解析点：" + current);
    }
    internal static void ValidateRelativePath(string relative) {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new IOException("只允许非空相对路径");
        foreach (string part in relative.Split(['/', '\\'], StringSplitOptions.None)) {
            if (part.Length == 0 || part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith('.') || part.EndsWith(' '))
                throw new IOException("路径包含非法目录项");
            string stem = part.Split('.')[0];
            if (new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }.Contains(stem, StringComparer.OrdinalIgnoreCase)
                || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9'))
                throw new IOException("禁止 Windows 设备路径");
        }
    }
    public static string Under(string root, string relative) {
        ValidateRelativePath(relative);
        string full = Path.GetFullPath(Path.Combine(root, relative));
        if (!full.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new IOException("路径越界");
        EnsureNoLinks(full); return full;
    }
    public List<ServerProfile> Load() => File.Exists(Path.Combine(Data, "servers.json"))
        ? Json.Decode<List<ServerProfile>>(File.ReadAllText(Path.Combine(Data, "servers.json")))
            .OrderBy(p => int.TryParse(p.Folder.Split('.')[0], out int n) && n >= 0 ? n : int.MaxValue)
            .ThenBy(p => p.Folder, StringComparer.OrdinalIgnoreCase).ToList() : [];
    public void Save(List<ServerProfile> profiles) => Json.Save(Path.Combine(Data, "servers.json"), profiles);
    public string ServerDirectory(ServerProfile profile) {
        if(profile.ExistingDirectory is not {} existing) {
            string current = Under(Servers, profile.Folder);
            if (Simple) {
                if (!Path.GetDirectoryName(current)!.Equals(Servers, StringComparison.OrdinalIgnoreCase)
                    || current.Equals(Worlds, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("无效的服务器目录");
                return current;
            }
            string legacy = Under(Path.Combine(Root, "Servers"), profile.Folder);
            return !Directory.Exists(current) && Directory.Exists(legacy) ? legacy : current;
        }
        string full=Path.GetFullPath(existing);EnsureNoLinks(full);return full;
    }
    public string ServerExecutable(ServerProfile profile) => Under(ServerDirectory(profile), profile.Executable);
    string NextFolder(string label) {
        int next = 0;
        foreach (string folder in Directory.EnumerateDirectories(Servers)) {
            string prefix = Path.GetFileName(folder).Split('.')[0];
            if (int.TryParse(prefix, out int number) && number >= next) next = checked(number + 1);
        }
        string safe = string.Concat(label.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return next + "." + safe;
    }
    public ServerProfile RegisterExisting(string source) {
        source=Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));EnsureNoLinks(source);
        if(!File.Exists(Path.Combine(source,"UnifierTSL.exe")))throw new IOException("目录根部缺少 UnifierTSL.exe");
        if(Load().Any(p=>ServerDirectory(p).Equals(source,StringComparison.OrdinalIgnoreCase)))throw new IOException("该服务器目录已登记");
        if(source.Equals(Root,StringComparison.OrdinalIgnoreCase) || Root.StartsWith(source.TrimEnd('\\')+"\\",StringComparison.OrdinalIgnoreCase))throw new IOException("不能将管理器根目录或其父目录登记为服务器");
        string id=Guid.NewGuid().ToString("N");
        var profile=new ServerProfile{Id=id,Name=Path.GetFileName(source.TrimEnd('\\')),Folder=NextFolder("Existing-"+Path.GetFileName(source)),ExistingDirectory=source};
        string reference=Under(Servers,profile.Folder);Directory.CreateDirectory(reference);
        Json.Save(Path.Combine(reference,"server-reference.json"),new{source,mode="EXPLICIT_EXISTING_DIRECTORY_NO_COPY_NO_START"});
        var list=Load();list.Add(profile);Save(list);Audit("register-existing-no-copy-no-start",id,new{source,reference});return profile;
    }
    public ServerProfile Import(string source) {
        source = Path.GetFullPath(source); EnsureNoLinks(source);
        if (!File.Exists(Path.Combine(source, "UnifierTSL.exe"))) throw new IOException("目录根部缺少 UnifierTSL.exe，请选择完整 UTSL 服务端包");
        if (Root.Equals(source, StringComparison.OrdinalIgnoreCase) || Root.StartsWith(source.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || source.StartsWith(Root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException("导入目录不能与管理器目录相互包含");
        // Preflight every entry before writing, so recursive links cannot escape the import.
        var files = new List<(string Path, string Relative)>();
        void Visit(string dir) {
            EnsureNoLinks(dir);
            foreach (var item in Directory.EnumerateFileSystemEntries(dir)) {
                EnsureNoLinks(item);
                if (Directory.Exists(item)) Visit(item); else files.Add((item, Path.GetRelativePath(source, item)));
            }
        }
        Visit(source);
        string id = Guid.NewGuid().ToString("N");
        string label = Path.GetFileName(source.TrimEnd('\\'));
        string folder = NextFolder(label);
        string stage = Under(Servers, ".import-" + id); Directory.CreateDirectory(stage);
        try {
            foreach (var file in files) { string dest = Under(stage, file.Relative); Directory.CreateDirectory(Path.GetDirectoryName(dest)!); File.Copy(file.Path, dest, false); }
            string target = Under(Servers, folder); Directory.Move(stage, target);
            int[] ports = [];
            string config = Path.Combine(target, "config", "config.json");
            if (File.Exists(config)) {
                try { using var d = JsonDocument.Parse(LauncherSettings.Decode(File.ReadAllText(config))); if (d.RootElement.TryGetProperty("launcher", out var launcher) && launcher.TryGetProperty("listenPort", out var p) && p.TryGetInt32(out int port)) ports = [port]; } catch (JsonException) { }
            }
            var profile = new ServerProfile { Id = id, Name = label, Folder = folder, Ports = ports };
            var list = Load(); list.Add(profile); Save(list);
            Audit("server-import", profile.Id, new { source, target, files = files.Count, copiedOnly = true }); return profile;
        } catch { Audit("server-import-failed", id, new { stage, preserved = true }); throw; }
    }
    public PluginInfo[] Plugins() => Directory.GetFiles(Library, "*.dll").Select(Describe).OrderBy(p => p.FileName).ToArray();
    public static PluginInfo Describe(string path) {
        EnsureNoLinks(path); var identity = AssemblyName.GetAssemblyName(path); var file = new FileInfo(path);
        return new(identity.Name ?? file.Name, file.Name, identity.Version?.ToString() ?? "?", file.Length, Hashes.FileSha(path));
    }
    public void AddPlugins(IEnumerable<string> sources) {
        var library = new SharedRuntime(this);
        if (!library.ManagedLibraryEnabled) {
            var inputs = sources.Select(p => (Path: Path.GetFullPath(p), Info: Describe(p))).ToArray();
            foreach (var (source, info) in inputs) {
                string dest = Under(Library, info.FileName);
                if (File.Exists(dest)) {
                    if (Hashes.FileSha(dest) == info.Sha256) continue;
                    throw new IOException("插件库已有不同版本，请先改名保存旧件：" + info.FileName);
                }
                File.Copy(source, dest, false); Audit("plugin-import", null, info);
            }
            return;
        }
        var artifacts = new SharedRuntime(this).Import(sources.ToArray());
        Audit("plugin-import-latest-with-archive", null, artifacts);
    }
    public void ApplyPlugins(ServerProfile profile, string[] fileNames) {
        if (fileNames.Length == 0) throw new IOException("未选择插件");
        var plan = fileNames.Distinct(StringComparer.OrdinalIgnoreCase).Select(name => {
            if (Path.GetFileName(name) != name || !name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) throw new IOException("非法插件名");
            string source = Under(Library, name); var info = Describe(source); return (Source: source, Info: info);
        }).ToArray();
        string target = Under(ServerDirectory(profile), "plugins"); EnsureNoLinks(target); Directory.CreateDirectory(target);
        string backup = Under(Backups, DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + profile.Id[..6]); Directory.CreateDirectory(backup);
        var manifest = new List<object>();
        foreach (var input in plan) {
            string dest = Under(target, input.Info.FileName);
            string? before = File.Exists(dest) ? Hashes.FileSha(dest) : null;
            if (before == input.Info.Sha256) continue;
            if (before != null) { string copy = Under(backup, input.Info.FileName); File.Copy(dest, copy, false); if (Hashes.FileSha(copy) != before) throw new IOException("备份 SHA 不一致"); }
            manifest.Add(new { file = input.Info.FileName, before, after = input.Info.Sha256 });
            Json.Save(Path.Combine(backup, "manifest.json"), new { profile.Id, items = manifest, status = "IN_PROGRESS" });
            string temp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp"; File.Copy(input.Source, temp, false);
            if (Hashes.FileSha(temp) != input.Info.Sha256) throw new IOException("候选 SHA 不一致");
            File.Move(temp, dest, true);
            if (Hashes.FileSha(dest) != input.Info.Sha256) throw new IOException("落盘 SHA 不一致");
        }
        Json.Save(Path.Combine(backup, "manifest.json"), new { profile.Id, items = manifest, status = "COPIED_TO_STOPPED_SERVER_NOT_LOADED" });
        Audit("plugins-applied-stopped-only", profile.Id, new { backup, count = manifest.Count });
    }
    public void Audit(string action, string? id, object detail) {
        lock (auditGate) File.AppendAllText(Path.Combine(Data, "actions.jsonl"), Json.Encode(new { at = DateTimeOffset.Now, action, id, detail }) + Environment.NewLine);
    }
}
