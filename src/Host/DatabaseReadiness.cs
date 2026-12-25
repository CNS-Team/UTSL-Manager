using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UTSLManager.Host;

// Only the three console-managed CustomPlayer profiles use the local database worker.
static class DatabaseReadiness {
    static readonly string[] Folders = ["0.PigeonGame", "1.PigeonLive", "2.PigeonRPG"];

    internal static async Task EnsureAsync(Workspace workspace, ServerProfile profile, CancellationToken cancel) {
        if (!Folders.Contains(profile.Folder, StringComparer.OrdinalIgnoreCase)) return;
        string failure = "数据库配置缺失或无效，请核对本服数据库设置。";
        try {
            var parent = Directory.GetParent(workspace.Root) ?? throw new InvalidDataException();
            string console = Path.Combine(parent.FullName, "流光控制台");
            string config = Workspace.Under(workspace.ServerDirectory(profile), "config/TShockAPI/CustomPlayer.json");
            // Legacy standalone servers can share a folder name without using CustomPlayer.
            if (!workspace.Simple && !File.Exists(config) && !Directory.Exists(console)) return;
            using var file = File.OpenRead(config);
            if (!RequiresDatabase(file)) return;
            // The worker resolves Query relative to this exact sibling. A different
            // workspace or imported external directory must not verify another server.
            string expected = Path.Combine(parent.FullName, "UTSL-Manager", "服务器配置", profile.Folder);
            if (!workspace.ServerDirectory(profile).Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException();

            failure = "数据库组件缺失或校验失败，请检查同级流光控制台。";
            string exe = Workspace.Under(console, "AuraMySQL/AuraMySQL.exe");
            string pin = Workspace.Under(console, "Config/AuraMySQL.sha256");
            if (new FileInfo(pin).Length > 256) throw new InvalidDataException();
            string digest = File.ReadAllText(pin).Trim();
            if (digest.Length != 64) throw new InvalidDataException();
            // Keep the verified image open without write/delete sharing through launch.
            using var image = File.OpenRead(exe);
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(image, cancel));
            if (!actual.Equals(digest, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();

            failure = "数据库未就绪，请在流光控制台检查数据库状态后重试。";
            cancel.ThrowIfCancellationRequested();
            using var worker = Process.Start(new ProcessStartInfo(exe, "--stdio") {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false)
            }) ?? throw new IOException();
            using var stdout = worker.StandardOutput;
            using var stderr = worker.StandardError;
            using var stdin = worker.StandardInput;
            try {
                var limit = TimeSpan.FromSeconds(Math.Min(profile.StartupTimeoutSeconds, 90));
                var errors = stderr.BaseStream.CopyToAsync(Stream.Null);
                await stdin.WriteLineAsync(Json.Encode(new { Op = "ready", Query = profile.Folder }));
                stdin.Close();
                await ConfirmAsync(worker, stdout.BaseStream, errors).WaitAsync(limit, cancel);
            } finally {
                // The worker may have started MySQL. Never terminate the database or its process tree.
                if (!worker.HasExited) {
                    worker.Kill();
                    worker.WaitForExit(2000);
                }
            }
        } catch (OperationCanceledException) when (cancel.IsCancellationRequested) {
            throw;
        } catch (TimeoutException) {
            throw new IOException("等待数据库就绪超时，请检查数据库状态后重试。");
        } catch (Exception) {
            // The queue publishes exception messages to both the client and the audit log.
            throw new IOException(failure);
        }
    }

    static bool RequiresDatabase(Stream file) {
        if (file.Length is 0 or > 1048576) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(file, new JsonDocumentOptions {
            AllowDuplicateProperties = false, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip
        });
        var db = doc.RootElement.GetProperty("数据库");
        string? type = db.GetProperty("类型").GetString();
        if (string.Equals(type, "SQLite", StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(type, "MySQL", StringComparison.OrdinalIgnoreCase) ||
            db.GetProperty("地址").GetString() != "127.0.0.1" || db.GetProperty("端口").GetInt32() is < 1 or > 65535 ||
            string.IsNullOrWhiteSpace(db.GetProperty("库名").GetString()) ||
            string.IsNullOrWhiteSpace(db.GetProperty("用户名").GetString()) ||
            string.IsNullOrWhiteSpace(db.GetProperty("密码").GetString())) throw new InvalidDataException();
        return true;
    }

    static async Task ConfirmAsync(Process worker, Stream output, Task errors) {
        byte[] buffer = new byte[4097];
        int count = await output.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
        if (count == buffer.Length) throw new InvalidDataException();
        await worker.WaitForExitAsync();
        await errors;
        if (worker.ExitCode != 0) throw new InvalidDataException();
        using var doc = JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var reply = doc.RootElement;
        if (reply.GetProperty("Ok").ValueKind != JsonValueKind.True || !reply.GetProperty("State").ValueEquals("就绪"))
            throw new InvalidDataException();
    }
}
