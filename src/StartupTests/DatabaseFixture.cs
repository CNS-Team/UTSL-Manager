using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using UTSLManager;

static class DatabaseFixture {
    internal const string MySql = """
        {"数据库":{"类型":"MySQL","地址":"127.0.0.1","端口":3306,"库名":"fixture","用户名":"fixture","密码":"fixture"}}
        """;
    internal static string Config(Workspace ws, ServerProfile profile) =>
        Path.Combine(ws.ServerDirectory(profile), "config", "TShockAPI", "CustomPlayer.json");

    // A second copy of this test executable stands in for AuraMySQL. No real database is accessed.
    internal static int Worker() {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        string? request = Console.ReadLine();
        if (request == null || Console.ReadLine() != null) return 2;
        File.AppendAllText("calls.txt", request + Environment.NewLine);
        string mode = File.ReadAllText("mode.txt");
        Console.Error.Write(new string('x', 65536) + "PRIVATE_FIXTURE");
        if (mode is "wait") {
            File.WriteAllText("pid.txt", Environment.ProcessId.ToString());
            using var entered = EventWaitHandle.OpenExisting(File.ReadAllText("signal.txt"));
            entered.Set();
            using var blocked = new ManualResetEvent(false);
            blocked.WaitOne(15000);
            return 3;
        }
        const string ready = """{"Ok":true,"State":"就绪"}""";
        Console.WriteLine(mode switch {
            "ready" => """{"Ok":true,"State":"就绪","Hint":"PRIVATE_FIXTURE","Port":3306}""",
            "minimal" or "exit" => ready,
            "duplicate" => """{"Ok":false,"Ok":true,"State":"就绪"}""",
            "failed" => """{"Ok":false,"State":"就绪","Hint":"PRIVATE_FIXTURE"}""",
            "wrong" => """{"Ok":true,"State":"未就绪"}""",
            "multi" => ready + Environment.NewLine + ready,
            "large" => new string('x', 65536),
            _ => "PRIVATE_FIXTURE"
        });
        return mode == "exit" ? 1 : 0;
    }

    internal static async Task Exercise(Workspace ws, List<ServerProfile> profiles, HostClient client,
        Func<HostClient, Task> wait, Func<HostClient, Task<Reply>> waitStop, Action<string, bool> check) {
        string console = Path.Combine(Directory.GetParent(ws.Root)!.FullName, "流光控制台");
        string tool = Directory.CreateDirectory(Path.Combine(console, "AuraMySQL")).FullName;
        string exe = Path.Combine(tool, "AuraMySQL.exe");
        string pin = Path.Combine(Directory.CreateDirectory(Path.Combine(console, "Config")).FullName, "AuraMySQL.sha256");
        string calls = Path.Combine(tool, "calls.txt"), mode = Path.Combine(tool, "mode.txt");
        string config = Config(ws, profiles[0]);
        foreach (string file in Directory.GetFiles(AppContext.BaseDirectory, "Manager.StartupTests.*"))
            File.Copy(file, Path.Combine(tool, Path.GetFileName(file)));
        File.Copy(Path.Combine(tool, "Manager.StartupTests.exe"), exe);
        File.Copy(typeof(Workspace).Assembly.Location, Path.Combine(tool, "UTSL-Manager.Core.dll"));
        File.WriteAllText(mode, "ready");
        async Task<Reply> Run(Request request) {
            if (!(await client.Send(request)).Ok) throw new IOException("Queue refused fixture");
            await wait(client);
            return await client.Send(new("list"));
        }
        async Task Blocked(string name, string reason) {
            var end = await Run(new("start", "s0"));
            check("database-block-" + name, end.Servers!.All(s => s.Identity == null)
                && end.StartupQueue!.Message.Contains(reason)
                && !Json.Encode(end).Contains("PRIVATE_FIXTURE"));
        }
        await Blocked("missing-pin", "组件");
        File.WriteAllText(pin, new string('0', 64));
        await Blocked("wrong-pin", "组件");
        File.WriteAllText(pin, Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(exe))) + Environment.NewLine);
        File.Delete(config);
        await Blocked("missing-config", "配置");
        foreach (var (label, bad) in new[] {
            ("malformed-config", "{PRIVATE_FIXTURE"), ("missing-db", "{}"),
            ("bad-port", MySql.Replace("3306", "0")), ("unknown-type", MySql.Replace("MySQL", "unknown")),
            ("duplicate-field", MySql.Replace("\"端口\"", "\"端口\":3306,\"端口\""))
        }) {
            File.WriteAllText(config, bad);
            await Blocked(label, "配置");
        }
        check("database-preflight-no-worker", !File.Exists(calls));
        File.WriteAllText(config, MySql);
        foreach (string response in new[] { "wrong", "failed", "duplicate", "multi", "malformed", "exit", "large" }) {
            File.WriteAllText(mode, response);
            await Blocked(response, "未就绪");
        }
        check("database-no-sensitive-audit", !File.ReadAllText(Path.Combine(ws.Data, "actions.jsonl")).Contains("PRIVATE_FIXTURE"));
        File.WriteAllText(mode, "wait");
        foreach (bool stop in new[] { false, true }) {
            profiles[0].StartupTimeoutSeconds = stop ? 30 : 2;
            ws.Save(profiles);
            string signal = "DatabaseFixture_" + Guid.NewGuid().ToString("N");
            using var entered = new EventWaitHandle(false, EventResetMode.ManualReset, signal);
            File.WriteAllText(Path.Combine(tool, "signal.txt"), signal);
            if (!(await client.Send(new("start-all"))).Ok || !entered.WaitOne(5000)) throw new IOException("Worker not reached");
            using var worker = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(tool, "pid.txt"))));
            if (stop) {
                check("database-cancel-responsive", (await client.Send(new("stop-all"), 2000)).Ok);
                await waitStop(client);
            }
            await wait(client);
            var end = await client.Send(new("list"));
            check(stop ? "database-cancel" : "database-timeout", end.Servers!.All(s => s.Identity == null)
                && end.StartupQueue!.Message.Contains(stop ? "取消" : "数据库就绪超时") && worker.HasExited);
        }
        File.WriteAllText(calls, "");
        File.WriteAllText(mode, "minimal");
        var first = await Run(new("start", "s0"));
        check("database-single-ready", first.Servers![0].State == "RUNNING" && first.Servers[1].Identity == null);
        File.WriteAllText(mode, "failed");
        var paused = await Run(new("start-all"));
        check("database-second-failure-preserves-first-stops-before-third",
            paused.StartupQueue?.CurrentId == "s1" && paused.Servers![0].Identity == first.Servers[0].Identity &&
            paused.Servers.Skip(1).All(s => s.Identity == null));
        check("database-exact-single-and-failed-batch", File.ReadAllLines(calls).SequenceEqual(
            profiles.Take(2).Select(p => Json.Encode(new { Op = "ready", Query = p.Folder }))));
        File.WriteAllText(calls, "");
        File.WriteAllText(mode, "ready");
        var batch = await Run(new("start-all"));
        check("database-batch-ready", batch.Servers!.All(s => s.State == "RUNNING")
            && batch.Servers![0].Identity == first.Servers[0].Identity && !Json.Encode(batch).Contains("PRIVATE_FIXTURE"));
        check("database-exact-request-once-per-new-process", File.ReadAllLines(calls).SequenceEqual(
            profiles.Skip(1).Select(p => Json.Encode(new { Op = "ready", Query = p.Folder }))));
    }
}
