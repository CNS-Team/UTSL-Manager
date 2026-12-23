using System.Text;
using System.Text.Json;
namespace UTSLManager;

public static class ManagedWorlds {
    public static string Validate(Workspace workspace, ServerProfile profile) {
        var profiles = workspace.Load();
        var target = profiles.SingleOrDefault(p => p.Id == profile.Id) ?? throw new IOException("未找到对应服务器");
        var maps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ports = target.Ports.ToHashSet();
        var runtime = new SharedRuntime(workspace);
        JsonDocument Read(ServerProfile p) => JsonDocument.Parse(LauncherSettings.Decode(File.ReadAllText(
            Workspace.Under(workspace.ServerDirectory(p), "config/config.json"))));
        using var document = Read(target);
        var launcher = document.RootElement.GetProperty("launcher");
        int port = launcher.GetProperty("listenPort").GetInt32();
        if (port is < 1 or > 65535 || (ports.Count != 0 && !ports.Contains(port)) || ports.Count != target.Ports.Length)
            throw new IOException($"{target.Name} 监听端口 {port} 无效、重复或与管理器不一致");
        ports.Add(port);
        foreach (var item in launcher.GetProperty("autoStartServers").EnumerateArray()) {
            string name = item.GetProperty("name").GetString() ?? "";
            string world = item.GetProperty("worldName").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name) || string.IsNullOrWhiteSpace(world)
                || world != Path.GetFileName(world) || world.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !maps.Add(world))
                throw new IOException($"{target.Name} 世界名称或地图文件名为空、无效或重复");
        }
        if (names.Count == 0) throw new IOException(target.Name + " 未配置启动世界");

        // Only shared reservations cross profile boundaries. Never open another server's map.
        foreach (var other in profiles.Where(p => p.Id != target.Id)) {
            if (ports.Overlaps(other.Ports)) throw new IOException($"{other.Name} 与 {target.Name} 端口冲突");
            JsonDocument peer;
            try {
                if (!runtime.GetSelection(other).Enabled) continue;
                peer = Read(other);
            } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) {
                workspace.Audit("peer-config-unreadable", other.Id, new { target.Id });
                continue;
            }
            using (peer) {
                if (!Property(peer.RootElement, "launcher", out var settings)) continue;
                if (Property(settings, "listenPort", out var p) && p.ValueKind == JsonValueKind.Number &&
                    p.TryGetInt32(out int value) && ports.Contains(value))
                    throw new IOException($"{other.Name} 已使用端口 {value}");
                if (Property(settings, "autoStartServers", out var worlds) && worlds.ValueKind == JsonValueKind.Array)
                    foreach (var item in worlds.EnumerateArray())
                        if (Property(item, "worldName", out var w) && w.ValueKind == JsonValueKind.String && maps.Contains(w.GetString()!))
                            throw new IOException($"{other.Name} 已使用地图 {w.GetString()}.wld");
            }
        }
        foreach (string world in maps) ValidateFile(Workspace.Under(workspace.Worlds, world + ".wld"));
        return workspace.Worlds;
    }

    static bool Property(JsonElement parent, string key, out JsonElement value) {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out value);
    }

    // Validate the 1.4 file envelope, not every tile. Imported maps can have a different internal name.
    public static void ValidateFile(string path) {
        Workspace.EnsureNoLinks(path);
        if (!File.Exists(path)) throw new IOException($"地图缺失，已阻止自动重建。请恢复 {path}");
        try {
            using var input = File.OpenRead(path);
            using var reader = new BinaryReader(input, new UTF8Encoding(false, true));
            void Require(bool valid, string field) {
                if (!valid) throw new InvalidDataException(field);
            }
            string ReadText(long end) {
                int bytes = reader.Read7BitEncodedInt();
                Require(bytes is >= 0 and <= 4096 && input.Position + bytes <= end, "文本长度");
                return new UTF8Encoding(false, true).GetString(reader.ReadBytes(bytes));
            }
            int version = reader.ReadInt32();
            Require(version is >= 225 and <= 329, $"不支持版本 {version}");
            Require(reader.ReadBytes(7).AsSpan().SequenceEqual("relogic"u8) && reader.ReadByte() == 2, "世界标识");
            input.Position = 24;
            int count = reader.ReadInt16();
            Require(count == 11, "分区数");
            var offsets = new int[count];
            for (int i = 0; i < count; i++) {
                offsets[i] = reader.ReadInt32();
                Require(offsets[i] < input.Length && offsets[i] > (i == 0 ? 0 : offsets[i - 1]), "分区边界");
            }
            int tiles = reader.ReadInt16();
            Require(tiles > 0 && input.Position + (tiles + 7) / 8 == offsets[0], "方块索引");
            input.Position = offsets[0];
            string name = ReadText(offsets[1]);
            Require(!string.IsNullOrWhiteSpace(name), "世界名");
            _ = ReadText(offsets[1]);
            reader.ReadUInt64();
            Require(new Guid(reader.ReadBytes(16)) != Guid.Empty, "世界 UUID");
            int id = reader.ReadInt32();
            int left = reader.ReadInt32(), right = reader.ReadInt32(), top = reader.ReadInt32(), bottom = reader.ReadInt32();
            int height = reader.ReadInt32(), width = reader.ReadInt32();
            Require(width is > 0 and <= 8400 && height is > 0 and <= 2400 &&
                right - (long)left == width * 16 && bottom - (long)top == height * 16 &&
                input.Position < offsets[1] && offsets[2] - offsets[1] >= width, "世界尺寸或方块分区");
            input.Position = offsets[^1];
            Require(reader.ReadByte() == 1 && ReadText(input.Length) == name && reader.ReadInt32() == id &&
                input.Position == input.Length, "文件结尾或世界身份不一致");
        } catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException) {
            throw new IOException($"地图校验失败 {Path.GetFileName(path)}（{ex.Message}），请从备份恢复。", ex);
        }
    }
}
