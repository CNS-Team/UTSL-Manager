using System.Text.Json;
namespace UTSLManager;

public static class ManagedWorlds {
    public static string Validate(Workspace workspace, ServerProfile profile) {
        bool seen = false;
        var maps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ports = new HashSet<int>();
        foreach (var current in workspace.Load().Where(p => p.Id == profile.Id || new SharedRuntime(workspace).GetSelection(p).Enabled)) {
            seen |= current.Id == profile.Id;
            var file = Workspace.Under(workspace.ServerDirectory(current), "config/config.json");
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var launcher = document.RootElement.GetProperty("launcher");
            int port = launcher.GetProperty("listenPort").GetInt32();
            if (port is < 1 or > 65535 || !ports.Add(port) || (current.Ports.Length != 0 && !current.Ports.Contains(port)))
                throw new IOException($"{current.Name} 监听端口 {port} 无效、重复或与管理器不一致");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in launcher.GetProperty("autoStartServers").EnumerateArray()) {
                string name = item.GetProperty("name").GetString() ?? "";
                string world = item.GetProperty("worldName").GetString() ?? "";
                if (string.IsNullOrWhiteSpace(name) || !names.Add(name) || string.IsNullOrWhiteSpace(world)
                    || world != Path.GetFileName(world) || !maps.Add(world))
                    throw new IOException($"{current.Name} 世界名称或地图文件名为空、无效或重复");
                string path = Workspace.Under(workspace.Worlds, world + ".wld");
                if (!File.Exists(path) || new FileInfo(path).Length == 0)
                    throw new IOException($"{current.Name} 地图缺失或为空，已阻止自动重建。请恢复 {path}");
            }
            if (names.Count == 0) throw new IOException(current.Name + " 未配置启动世界");
        }
        if (!seen) throw new IOException("未找到对应服务器");
        return workspace.Worlds;
    }
}
