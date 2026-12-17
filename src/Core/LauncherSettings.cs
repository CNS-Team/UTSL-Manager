using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace UTSLManager;

public static class LauncherSettings {
    public static void Save(Workspace workspace, ServerProfile profile, Request request) {
        string file = Workspace.Under(workspace.ServerDirectory(profile), "config/config.json");
        string old = File.ReadAllText(file);
        if (request.Files is not [var expected] || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(old))) != expected)
            throw new IOException("配置已更新，请重新打开");
        var root = JsonNode.Parse(old)!.AsObject();
        var settings = root["launcher"]!.AsObject();
        var changes = JsonNode.Parse(request.Value ?? "")!["launcher"]!.AsObject();
        int port = changes["listenPort"]!.GetValue<int>();
        int before = settings["listenPort"]!.GetValue<int>();
        var profiles = workspace.Load();
        var live = profiles.Single(p => p.Id == profile.Id);
        if (port is < 1 or > 65535 || (port != before && profiles.Any(p => p.Ports.Contains(port))))
            throw new IOException("端口无效或已由其他服务使用");
        if (port != before) {
            settings["listenPort"] = port;
            live.Ports = live.Ports.Contains(before) ? live.Ports.Select(v => v == before ? port : v).ToArray() : [port, ..live.Ports];
        }
        var mode = changes["joinServer"]?.GetValue<string>();
        if (mode is "none" or "first" or "random")
            settings["joinServer"] = mode;
        string backup = Workspace.Under(workspace.Backups, "launcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        string copy = Path.Combine(backup, "config.json");
        File.Copy(file, copy);
        File.Copy(Path.Combine(workspace.Data, "servers.json"), Path.Combine(backup, "servers.json"));
        if (Hashes.FileSha(copy) != Hashes.FileSha(file) || File.ReadAllText(copy) != old) throw new IOException("配置已变化，请重新打开");
        Json.Save(file, root);
        try { if (port != before) workspace.Save(profiles); }
        catch { File.Copy(copy, file, true); throw; }
        workspace.Audit("launcher-settings-saved", profile.Id, new { backup, port });
    }
}
