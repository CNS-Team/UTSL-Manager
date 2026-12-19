using System.IO.Pipes;
using System.Text;
using UTSLManager;
using UTSLManager.Host;

if (args.Length != 2 || args[0] != "--root") return;
var workspace = new Workspace(args[1]);
string bundledRuntime = Path.Combine(workspace.Dependencies, "Runtime");
if (File.Exists(Path.Combine(bundledRuntime, "dotnet.exe"))) {
    Environment.SetEnvironmentVariable("DOTNET_ROOT", bundledRuntime);
    Environment.SetEnvironmentVariable("DOTNET_ROOT_X64", bundledRuntime);
}
// A file lock covers interactive and SSH sessions alike; a Local mutex does not.
FileStream hostLock;
try { hostLock = new FileStream(Path.Combine(workspace.Data, "host.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
catch (IOException) { return; }
using var singleInstance = hostLock;
try {
    var manager = new ServerManager(workspace);
    // Native reconciliation is restartable and retains every SHA-pinned revision.
    // A failed migration is recorded, without preventing existing servers from booting.
    try { var library = new SharedRuntime(workspace); if (library.ManagedLibraryEnabled) library.OrganizeLibrary(); }
    catch (Exception e) { workspace.Audit("plugin-library-reconcile-blocked", null, new { error = e.Message }); }
    workspace.Audit("host-start", null, new { pid = Environment.ProcessId, transport = "CurrentUserOnly named pipe" });
    // The queue runs independently, so IPC and consoles stay responsive during loading.
    var autostart = await manager.Handle(new("autostart"));
    workspace.Audit("host-autostart-result", null, new { autostart.Ok, autostart.Message });
    // Reserve capacity before creating a listener. Windows throws ERROR_PIPE_BUSY
    // if all instances are still serving requests when the next listener is created.
    const int capacity = 16;
    var available = new SemaphoreSlim(capacity, capacity);
    while (true) {
        await available.WaitAsync();
        var pipe = new NamedPipeServerStream(workspace.Pipe, PipeDirection.InOut, capacity, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.WaitForConnectionAsync(); }
        catch (IOException) { pipe.Dispose(); available.Release(); continue; }
        _ = Task.Run(async () => {
            try {
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                using var deadline = new CancellationTokenSource(10_000);
                string? line = await reader.ReadLineAsync(deadline.Token);
                if (line == null) return;
                Reply reply;
                try {
                    if (line.Length > 1_000_000) throw new IOException("请求超长");
                    reply = await manager.Handle(Json.Decode<Request>(line));
                } catch (Exception e) { reply = new Reply(false, e.Message); }
                using var send = new CancellationTokenSource(10_000);
                await writer.WriteLineAsync(Json.Encode(reply).AsMemory(), send.Token);
                if (reply.Message == "HOST_CAN_EXIT") Environment.Exit(0);
            } catch (IOException) { /* The caller disconnected. */ }
            catch (OperationCanceledException) { /* A client stopped sending or reading. */ }
            finally { pipe.Dispose(); available.Release(); }
        });
    }
} catch (Exception e) { File.AppendAllText(Path.Combine(workspace.Data, "host-error.log"), DateTimeOffset.Now + " " + e + Environment.NewLine); }
