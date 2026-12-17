using System.Security.Cryptography;
using System.Text;
using UTSLManager;

namespace RuntimeChecks;

static class ManagedWorldScenarios {
    public static void Run(Evidence e, string output, string package) {
        var f = new ServerFixture(Path.Combine(output, "world-preflight"), package);
        var w = f.Workspace;
        var a = f.Profiles[0]; var b = f.Profiles[1];
        a.Ports = [2021]; b.Ports = [2020, 7877]; w.Save([a,b]);
        f.Select(1);
        string Settings(int index) => Path.Combine(f.Source(index), "config", "config.json");
        void Configure(int i, int port, string file) => Json.Save(Settings(i), new {
            launcher = new { listenPort = port, joinServer = "first", autoStartServers = new[] { new { name = "middle", worldName = file } } }
        });
        bool Rejected(Action action) {
            try { action(); return false; } catch (IOException) { return true; }
        }
        Configure(0, 2021, "town"); Configure(1, 2020, "missing");
        string path = Path.Combine(w.Worlds, "town.wld");
        File.WriteAllBytes(path, [1]);
        e.Require("map/truncated", Rejected(() => ManagedWorlds.Validate(w, a)));
        foreach (var version in new[] { 279, 326, 329 }) {
            File.WriteAllBytes(path, Example(version));
            e.Require("map/envelope-different-internal-name-" + version, ManagedWorlds.Validate(w, a) == w.Worlds);
        }
        e.Require("map/peer-missing-isolated", Rejected(() => ManagedWorlds.Validate(w, b)));
        Configure(1, 2020, "TOWN");
        e.Require("map/shared-path", Rejected(() => ManagedWorlds.Validate(w, a)));
        Configure(1, 2021, "missing");
        e.Require("map/peer-port", Rejected(() => ManagedWorlds.Validate(w, a)));
        Configure(1, 2020, "missing");
        foreach (string invalid in new[] { "version","type","offset","size","identity","tail" }) {
            byte[] data = Example(329);
            switch (invalid) {
                case "version": data[0]++; break;
                case "type": data[11] = 1; break;
                case "offset": BitConverter.GetBytes(10).CopyTo(data,30); break;
                case "size": BitConverter.GetBytes(-1).CopyTo(data,133); break;
                case "identity": data[^1] ^= 1; break;
                case "tail": data = data[..^1]; break;
            }
            File.WriteAllBytes(path, data);
            e.Require("map/reject-" + invalid, Rejected(() => ManagedWorlds.Validate(w, a)));
        }
        string Expected() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(Settings(0)))));
        var change = new Request("save-launcher", a.Id, """{"launcher":{"listenPort":3031}}""", Files:[Expected()]);
        LauncherSettings.Save(w, a, change);
        e.Require("launcher/stale-parent", Rejected(() => LauncherSettings.SaveProfile(w,a)));
        e.Require("launcher/stale-json", Rejected(() => LauncherSettings.Save(w,a,change,true)));
        var full = change with { Value = File.ReadAllText(Settings(0)).Replace("3031","3131"), Files=[Expected()] };
        LauncherSettings.Save(w,a,full,true);
        e.Require("launcher/full-json-updates-port", w.Load()[0].Ports.SequenceEqual([3131]));
        var collision = change with { Value = File.ReadAllText(Settings(0)).Replace("3131","7877"), Files=[Expected()] };
        e.Require("launcher/no-overlap", Rejected(() => LauncherSettings.Save(w,a,collision,true)) && Expected() == collision.Files![0]);
    }

    static byte[] Example(int version) {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write(version); w.Write("relogic"u8); w.Write((byte)2);
        stream.Position = 24; w.Write((short)11);
        foreach (int pos in new[] { 73, 160, 4400, 4410, 4420, 4430, 4440, 4450, 4460, 4470, 4480 }) w.Write(pos);
        w.Write((short)8); w.Write((byte)0);
        w.Write("PigeonGame"); w.Write(""); w.Write(0L); w.Write(Guid.NewGuid().ToByteArray());
        foreach (int value in new[]{ 51,0,67200,0,19200,1200,4200 }) w.Write(value);
        stream.Position = 4480; w.Write(true); w.Write("PigeonGame"); w.Write(51);
        return stream.ToArray();
    }
}
