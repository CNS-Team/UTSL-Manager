using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace UTSLManager.Host;

// Only link the live plug-in request handler. No real host, terminal, launcher or game process.
sealed partial class ServerManager(Workspace workspace) {
    sealed record Terminal(ProcessIdentity Identity);
    sealed class Session {
        public Terminal? Terminal;
        public string State = "RUNNING";
        public string? WorldPipe;
        public RuntimeLaunch Launch = new("", "", "", "fixture");
    }
    readonly ConcurrentDictionary<string,Session> sessions = new();
    readonly ConcurrentDictionary<string,SemaphoreSlim> gates = new();
    readonly SemaphoreSlim startupGate = new(1);
    readonly object filesGate = new();
    readonly StartupQueueState stopQueue = new(false), startupQueue = new(false);
    static void RequireStopped(ServerProfile p,Session s) => throw new Exception("unexpected stopped path");

    static void Require(bool ok,string label) {
        if (!ok) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    async Task Respond(string id, string action, LivePluginResponse? result) {
        using var pipe = new NamedPipeServerStream(sessions[id].WorldPipe!, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await pipe.WaitForConnectionAsync(limit.Token);
        using var reader = new StreamReader(pipe,Encoding.UTF8,false,leaveOpen:true);
        using var command = JsonDocument.Parse((await reader.ReadLineAsync(limit.Token))!);
        if (command.RootElement.GetProperty("Action").GetString()!=action) throw new Exception("unexpected IPC action");
        if (result!=null) {
            using var writer = new StreamWriter(pipe,new UTF8Encoding(false),leaveOpen:true);
            await writer.WriteLineAsync(Json.Encode(result));
        } else pipe.Dispose();
    }

    async Task<Reply> WithInstance(Request request, string id, string action, LivePluginResponse? result) {
        var peer = Respond(id,action,result);
        var response = await MaintainPlugins(request);
        await peer;
        return response;
    }

    public static async Task CheckReceipts() {
        string root = Directory.CreateTempSubdirectory("manager-receipts-").FullName;
        var ws = new Workspace(root);
        var runtime = new SharedRuntime(ws);
        var profile = new ServerProfile { Id="demo1", Name="测试", Folder="1.Demo" };
        ws.Save([profile]);
        Directory.CreateDirectory(ws.ServerDirectory(profile));
        var item = runtime.Import([typeof(ServerManager).Assembly.Location]).Single();
        runtime.SaveSelection(profile,new(true,[item]));
        using var process = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(process.Id,process.StartTime.ToUniversalTime().Ticks,process.MainModule!.FileName);
        var host = new ServerManager(ws);
        host.sessions[profile.Id]=new Session { Terminal=new(identity),WorldPipe="utsl-receipts-"+Guid.NewGuid().ToString("N") };
        async Task<string> Reload(LivePluginResponse? applied,bool success) {
            var pre=await host.WithInstance(new("live-reload",profile.Id,Json.Encode(item)),profile.Id,"plugin-reload-check",
                new(true,"ready","重新初始化","fixture",item.Sha256,item.Sha256));
            if(!pre.Ok || pre.Path==null) throw new Exception(pre.Message);
            var confirm=new Request("live-confirm",Value:pre.Path);
            var done=await host.WithInstance(confirm,profile.Id,"plugin-apply",applied);
            Require(done.Ok==success && !(await host.MaintainPlugins(confirm)).Ok,"reload outcome and no replay "+applied?.Status);
            return pre.Path;
        }
        string first=await Reload(new(true,"applied","初始化完成","",item.Sha256,item.Sha256),true);
        string failure=await Reload(new(false,"error","初始化失败"),false);
        string lost=await Reload(null,false);
        string ambiguous=await Reload(new(true,"status","仍在运行","",item.Sha256),false);
        string malformed=await Reload(new(false,"",""),false);
        var replacement=new ServerManager(ws);
        foreach(var (ticket,status) in new[]{(first,"applied"),(failure,"failed"),(lost,"unconfirmed"),(ambiguous,"unconfirmed"),(malformed,"unconfirmed")}) {
            var reply=await replacement.MaintainPlugins(new("live-receipt",profile.Id,ticket));
            if (!reply.Ok) throw new Exception(reply.Message);
            var entry=JsonSerializer.SerializeToElement(reply).GetProperty("Execution");
            Require(entry.GetProperty("Ticket").GetString()==ticket && entry.GetProperty("Operation").GetString()=="reload" &&
                entry.GetProperty("Status").GetString()==status && entry.GetProperty("Candidate").GetString()==item.Sha256 &&
                entry.GetProperty("StartedUtcTicks").GetInt64()==identity.StartedUtcTicks, "durable ticket after later operations "+status);
        }
        var invalidStatus=await host.WithInstance(new("live-status",profile.Id,Json.Encode(item),Identity:identity),
            profile.Id,"plugin-status",new(true,"applied","非状态回执","",item.Sha256));
        Require(!invalidStatus.Ok && invalidStatus.RunningSha256==null,"non-status response cannot attest to the running digest");
        var noTicket=await host.WithInstance(new("live-reload",profile.Id,Json.Encode(item)),profile.Id,"plugin-reload-check",
            new(true,"ready","重新初始化","",item.Sha256,item.Sha256));
        Require(!noTicket.Ok && noTicket.Path==null,"no instance ticket cannot authorize a reload");
        Require(!(await replacement.MaintainPlugins(new("live-receipt",profile.Id,"../invalid"))).Ok,
            "invalid receipt ticket denied");
        Require(!(await replacement.MaintainPlugins(new("live-receipt","other",first))).Ok,
            "wrong profile cannot read another ticket");
        var second=profile with { Id="demo2", Name="第二服", Folder="2.Demo" };
        ws.Save([profile,second]);
        Directory.CreateDirectory(ws.ServerDirectory(second));
        host.sessions[second.Id]=new Session { Terminal=new(identity),WorldPipe="utsl-receipts-"+Guid.NewGuid().ToString("N") };
        runtime.SaveSelection(second,new(true,[item]));
        string candidate=Path.Combine(root,item.FileName);
        File.Copy(typeof(ServerManager).Assembly.Location,candidate);
        File.AppendAllText(candidate,"same version different file");
        var next=runtime.Import([candidate]).Single();
        var check=new LivePluginResponse(true,"ready","可在线应用","update",next.Sha256,item.Sha256);
        var firstCheck=host.Respond(profile.Id,"plugin-check",check);
        var secondCheck=host.Respond(second.Id,"plugin-check",check);
        var batch=await host.MaintainPlugins(new("live-update",Value:Json.Encode(next)));
        await firstCheck;
        await secondCheck;
        Require(batch.Ok && batch.Path!=null && item.Sha256!=next.Sha256 && item.Version==next.Version,"two targets accepted independent of version display");
        var stopped=await host.WithInstance(new("live-confirm",Value:batch.Path),profile.Id,"plugin-apply",new(true,"applied","已执行"));
        Require(!stopped.Ok && stopped.Message.Contains("已停止后续操作") &&
            runtime.GetSelection(profile).Plugins.Single()==item && runtime.GetSelection(second).Plugins.Single()==item &&
            runtime.LastPluginRecord(second,item.Name)==null,"unknown first digest stops batch without pinning or dispatching second");
        firstCheck=host.Respond(profile.Id,"plugin-check",check);
        secondCheck=host.Respond(second.Id,"plugin-check",check);
        var verifiedBatch=await host.MaintainPlugins(new("live-update",Value:Json.Encode(next)));
        await firstCheck;
        await secondCheck;
        if (!verifiedBatch.Ok || verifiedBatch.Path==null) throw new Exception(verifiedBatch.Message);
        async Task AppliedWithoutStatus() {
            await host.Respond(profile.Id,"plugin-apply",new(true,"applied","已执行","",next.Sha256,item.Sha256));
            await host.Respond(profile.Id,"plugin-status",new(true,"status","摘要缺失"));
        }
        var peer=AppliedWithoutStatus();
        var interrupted=await host.MaintainPlugins(new("live-confirm",Value:verifiedBatch.Path));
        await peer;
        var proof=await replacement.MaintainPlugins(new("live-receipt",profile.Id,verifiedBatch.Path));
        Require(!interrupted.Ok && interrupted.Message.Contains(verifiedBatch.Path) && proof.Execution?.Status=="applied" &&
            runtime.GetSelection(profile).Plugins.Single()==next && runtime.GetSelection(second).Plugins.Single()==item &&
            runtime.LastPluginRecord(second,item.Name)==null,"missing post-apply running digest preserves execution and stops before second server");
    }
}
