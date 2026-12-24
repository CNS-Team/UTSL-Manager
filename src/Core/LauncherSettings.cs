using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
namespace UTSLManager;

public static class LauncherSettings {
    public static string Decode(string raw) => UnifierTSL.Plugins.ChineseJson.Read("launcher", raw);
    public static string Encode(string raw) => UnifierTSL.Plugins.ChineseJson.Write("launcher", raw);

    static string Config(Workspace workspace, ServerProfile profile) =>
        Workspace.Under(workspace.ServerDirectory(profile), "config/config.json");

    public static void SaveProfile(Workspace workspace, ServerProfile updated) {
        var profiles = workspace.Load();
        int index = profiles.FindIndex(p => p.Id == updated.Id);
        if (index < 0) throw new IOException("服务器不存在");
        bool changed = !profiles[index].Ports.SequenceEqual(updated.Ports);
        if (changed && (updated.Ports.Distinct().Count() != updated.Ports.Length ||
            profiles.Any(p => p.Id != updated.Id && updated.Ports.Intersect(p.Ports).Any())))
            throw new IOException("端口重复或已由其他服务使用");
        string file = Config(workspace, profiles[index]);
        if (changed && File.Exists(file) &&
            JsonNode.Parse(Decode(File.ReadAllText(file)))?["launcher"]?["listenPort"] is JsonValue value &&
            !updated.Ports.Contains(value.GetValue<int>()))
            throw new IOException("监听端口已变更，请刷新后在常用设置中修改主端口");
        profiles[index] = updated;
        workspace.Save(profiles);
    }

    public static void Save(Workspace workspace, ServerProfile profile, Request request, bool native = false) {
        string file = Config(workspace, profile);
        Workspace.EnsureNoLinks(file);
        string old = File.ReadAllText(file);
        if (request.Files is not [var expected] || Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(old))) != expected)
            throw new IOException("配置已更新，请重新打开");
        bool localized = new SharedRuntime(workspace).CheckLauncherEdit(profile, old, request.Value ?? "");
        var root = JsonNode.Parse(Decode(old))!.AsObject();
        var settings = root["launcher"]!.AsObject();
        var incoming = JsonNode.Parse(Decode(request.Value ?? ""))!.AsObject();
        var changes = incoming["launcher"]!.AsObject();
        int port = changes["listenPort"]!.GetValue<int>();
        int before = settings["listenPort"]!.GetValue<int>();
        var profiles = workspace.Load();
        var live = profiles.Single(p => p.Id == profile.Id);
        if (port is < 1 or > 65535 || profiles.Any(p => (p.Id != profile.Id || port != before) && p.Ports.Contains(port)))
            throw new IOException("端口无效或已由其他服务使用");
        settings["listenPort"] = port;
        bool sync = port != before || !live.Ports.Contains(port);
        if (sync)
            live.Ports = live.Ports.Contains(before) ? live.Ports.Select(v => v == before ? port : v).ToArray() : [port, ..live.Ports];
        var mode = changes["joinServer"]?.GetValue<string>();
        if (mode is "none" or "first" or "random") settings["joinServer"] = mode;
        string output = (native ? incoming : root).ToJsonString(Json.Options);
        if (localized) output = Encode(output);
        string backup = Workspace.Under(workspace.Backups, "launcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(backup);
        string copy = Path.Combine(backup, "config.json");
        File.Copy(file, copy);
        File.Copy(Path.Combine(workspace.Data, "servers.json"), Path.Combine(backup, "servers.json"));
        if (Hashes.FileSha(copy) != Hashes.FileSha(file) || File.ReadAllText(copy) != old) throw new IOException("配置已变化，请重新打开");
        Json.SaveText(file, output);
        try { if (sync) workspace.Save(profiles); }
        catch { File.Copy(copy, file, true); throw; }
        workspace.Audit("launcher-settings-saved", profile.Id, new { backup, port, native });
    }
}
