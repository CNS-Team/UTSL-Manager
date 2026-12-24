using System.IO.Pipes;
using System.Text;

namespace UTSLManager.Host;

sealed partial class ServerManager {
    sealed record Target(ServerProfile Profile, PluginPlan Plan, ProcessIdentity? Identity, LivePluginResponse Check);
    sealed record Batch(string Id,long Until,List<Target> Targets,string Operation);
    Batch? preview;
    sealed class PluginRejected(string message) : IOException(message);

    string ReceiptPath(ServerProfile profile,string? ticket) {
        if (!Guid.TryParseExact(ticket,"N",out var id) || id==Guid.Empty)
            throw new IOException("操作编号无效");
        return Workspace.Under(workspace.Data,"plugin-maintenance/"+profile.Id+"/receipts/"+id.ToString("N")+".json");
    }

    Reply Receipt(Request request) {
        var profile=workspace.Load().Single(p=>p.Id==request.Id);
        var path=ReceiptPath(profile,request.Value);
        if(!File.Exists(path) || new FileInfo(path).Length>131072) return new(false,"没有对应操作的执行回执，勿重发");
        var result=Json.Decode<PluginExecution>(File.ReadAllText(path));
        if(result.Ticket!=request.Value || result.ProfileId!=profile.Id) return new(false,"回执与目标不匹配");
        return new(true,result.Message) { Execution=result };
    }

    static bool SameHash(string? a,string? b) => string.Equals(a??"",b??"",StringComparison.OrdinalIgnoreCase);

    static async Task<LivePluginResponse> PluginRequest(Session session,ProcessIdentity identity,string action,string? value) {
        if (session.Terminal?.Identity!=identity || !identity.IsCurrent() || session.WorldPipe==null || session.State!="RUNNING")
            throw new IOException("实例正在切换或尚未就绪");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
        var ct=timeout.Token;
        using var pipe = new NamedPipeClientStream(".",session.WorldPipe,PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(3500,ct);
        using var writer = new StreamWriter(pipe,new UTF8Encoding(false),leaveOpen:true) {AutoFlush=true};
        using var reader = new StreamReader(pipe,Encoding.UTF8,false,leaveOpen:true);
        await writer.WriteLineAsync(Json.Encode(new {Action=action,Value=value,Cursor=identity.Pid}).AsMemory(),ct);
        var result=Json.Decode<LivePluginResponse>(await reader.ReadLineAsync(ct) ?? throw new IOException("未收到插件回执"));
        if (session.Terminal?.Identity!=identity || !identity.IsCurrent()) throw new IOException("实例已变化，需重新核对实际版本");
        if (!result.Ok && result.Status=="error")
            throw new PluginRejected(string.IsNullOrWhiteSpace(result.Message) ? "实例拒绝操作，请核对记录" : result.Message);
        if (!result.Ok || action=="plugin-status" && result.Status!="status")
            throw new IOException("实例回执不完整，结果待核对");
        return result;
    }

    async Task<Reply> MaintainPlugins(Request request) {
        // Same ordering as the existing lifecycle queue. Never start a second terminal.
        if (!startupGate.Wait(0)) return new(false,"启停或插件维护正在进行");
        var held=new List<SemaphoreSlim>();
        var lines=new List<string>();
        string current="";
        PluginExecution? execution=null;
        try {
            if(request.Action=="live-receipt") return Receipt(request);
            if (stopQueue.Active || startupQueue.Active) return new(false,"请等待启停完成");
            var runtime=new SharedRuntime(workspace);
            var profiles=workspace.Load();
            async Task<Session> GetSession(ServerProfile p) {
                current=p.Name;
                var gate=gates.GetOrAdd(p.Id,_=>new(1));
                if (!await gate.WaitAsync(0)) throw new IOException("目标服维护中");
                held.Add(gate);
                return sessions.GetOrAdd(p.Id,_=>new());
            }

            if (request.Action is "live-status" or "live-enable" or "live-disable") {
                var profile=profiles.Single(p=>p.Id==request.Id);
                var session=await GetSession(profile);
                string? selected=null;
                if (request.Value!=null && request.Action=="live-status") {
                    var artifact=Json.Decode<PluginArtifact>(request.Value);
                    selected=artifact.Name;
                    var last=runtime.LastPluginRecord(profile,artifact.Name);
                    if (last!=null) lines.Add($"{last.Time:MM-dd HH:mm} · {last.Plan.Candidate.Name} · {last.Status} · {last.Message}");
                }
                if (session.Terminal==null && lines.Count!=0) return new(true,string.Join("\n",lines));
                var identity=session.Terminal?.Identity ?? throw new IOException("请选择已运行的托管实例");
                if (request.Identity!=identity) throw new IOException("实例已变化，请刷新");
                var op=request.Action.Replace("live-","plugin-");
                var state=await PluginRequest(session,identity,op,selected);
                lines.Insert(0,profile.Name+" · "+(selected==null ? "" : selected+" · ")+state.Message);
                if (op!="plugin-status") workspace.Audit(op,profile.Id,new {identity.Pid});
                return new(true,string.Join("\n",lines)) {
                    RunningSha256 = selected == null ? null : state.Sha256
                };
            }

            if(request.Action=="live-staged") {
                preview=null;
                var artifact=Json.Decode<PluginArtifact>(request.Value ?? "");
                var profile=profiles.Single(p=>p.Id==request.Id);
                var session=await GetSession(profile);
                RequireStopped(profile,session);
                var plan=runtime.PlanPlugin(profile,artifact);
                runtime.CheckStaged(profile,plan);
                preview=new(Guid.NewGuid().ToString("N"),Environment.TickCount64+240000,
                    [new(profile,plan,session.Terminal?.Identity,new(true,"staged",""))],"staged");
                return new(true,$"{profile.Name} · 停服选版 · {artifact.Name} {plan.Previous?.Version??"新增"} → {artifact.Version} · 下次启动加载",Path:preview.Id);
            }

            if (request.Action is "live-install" or "live-update" or "live-single" or "live-rollback" or "live-reload") {
                preview=null;
                var artifact=Json.Decode<PluginArtifact>(request.Value ?? "");
                bool install=request.Action=="live-install";
                if(install && string.IsNullOrEmpty(request.Id)) throw new IOException("请选择安装目标");
                bool one=request.Action is "live-single" or "live-rollback" or "live-reload";
                bool reload=request.Action=="live-reload";
                var ids=runtime.PluginTargets(artifact,install ? request.Id : null);
                if(one){
                    if(request.Id==null || !ids.Contains(request.Id)) throw new IOException("此服没有启用该插件。");
                    ids=[request.Id];
                    var profile=profiles.Single(p=>p.Id==request.Id);
                    if(request.Action=="live-rollback") artifact=runtime.PreviousPlugin(profile,artifact.Name);
                    if(reload) artifact=runtime.GetSelection(profile).Plugins.Single(p=>p.Name==artifact.Name);
                }
                var targets=new List<Target>();
                foreach(var id in ids) {
                    var profile=profiles.Single(p=>p.Id==id);
                    var session=await GetSession(profile);
                    var plan=runtime.PlanPlugin(profile,artifact);
                    var identity=session.Terminal?.Identity;
                    LivePluginResponse check;
                    if(identity==null || session.Launch?.GenerationId is not {Length:>0} || (plan.NeedsMaintenance && !reload)) {
                        check=new(true,"pending",identity==null ? "未运行，待手动选版" : "共享依赖或非沙箱实例，需手动维护");
                    } else {
                        check=await PluginRequest(session,identity,reload ? "plugin-reload-check" : "plugin-check",plan.Source);
                        if(!SameHash(check.Sha256,artifact.Sha256) || check.Status is not ("ready" or "pending" or "same"))
                            throw new IOException("候选版本与插件库不一致");
                        if(check.Status=="ready" && string.IsNullOrWhiteSpace(check.Ticket))
                            throw new IOException("实例未返回执行票据，请重新检查");
                        if(check.Status=="ready" && !SameHash(check.Previous,plan.Previous?.Sha256))
                            throw new IOException("运行版和已保存选版不一致，请先核对");
                    }
                    if(reload && (check.Status!="ready" || plan.Previous!=artifact))
                        throw new IOException("仅支持重新初始化当前可在线交接的版本。"+check.Message);
                    if(reload && !check.Message.Contains("重新初始化",StringComparison.Ordinal)) check=check with {Message="重新初始化 · "+check.Message};
                    targets.Add(new(profile,plan,identity,check));
                    lines.Add($"{profile.Name} · {(check.Status=="pending" ? "仅暂存 · " : "")}{check.Message}");
                }
                preview=new(Guid.NewGuid().ToString("N"),Environment.TickCount64+240000,targets,request.Action[5..]);
                return new(true,string.Join("\n",lines),Path:preview.Id,Artifacts:[artifact]);
            }

            if (request.Action!="live-confirm" || preview is not { } batch || request.Value!=batch.Id || batch.Until<Environment.TickCount64)
                return new(false,"预检已过期，请重新选择插件并检查");
            preview=null;
            foreach(var t in batch.Targets) {
                var session=await GetSession(t.Profile);
                if(session.Terminal?.Identity!=t.Identity || runtime.PlanPlugin(t.Profile,t.Plan.Candidate)!=t.Plan)
                    throw new IOException("实例或插件选版已变化，请重新检查");
            }
            foreach(var t in batch.Targets) {
                current=t.Profile.Name;
                var session=sessions[t.Profile.Id];
                if (stopQueue.Active) throw new IOException("已停止分发，存在停服请求");
                var plan=t.Plan;
                var item=plan.Candidate;
                string status=t.Check.Status;
                string message;
                if(status=="staged") {
                    RequireStopped(t.Profile,session);
                    lock(filesGate) runtime.CheckStaged(t.Profile,plan,apply:true);
                    message="已保存暂存选版，下次启动加载。请核对启动结果。";
                    status="selected";
                } else if(status=="pending") {
                    message="已暂存，未切换 · "+t.Check.Message;
                } else if(status=="same" && plan.Previous==item) {
                    message="已是目标版本，跳过";
                } else {
                    var identity=t.Identity ?? throw new IOException("实例不可用");
                    var receiptPath=ReceiptPath(t.Profile,batch.Id);
                    void RecordExecution(string outcome,string detail) {
                        var entry=new PluginExecution(batch.Id,t.Profile.Id,batch.Operation,item.Name,item.Sha256,
                            identity.Pid,identity.StartedUtcTicks,outcome,detail);
                        Json.Save(receiptPath,entry);
                        if(batch.Targets.Count==1) execution=entry;
                    }
                    RecordExecution("confirming","确认已提交，执行结果待核对");
                    runtime.RecordPlugin(t.Profile,plan,"confirming","等待实例确认，勿重复初始化");
                    bool reinitialize=batch.Operation=="reload";
                    try {
                        var response=status=="same"
                            ? await PluginRequest(session,identity,"plugin-status",item.Name)
                            : await PluginRequest(session,identity,"plugin-apply",t.Check.Ticket);
                        if(response.Status!=(status=="same" ? "status" : "applied") || !SameHash(response.Sha256,item.Sha256))
                            throw new IOException("实例未确认执行或摘要与候选不一致");
                        if(!reinitialize) runtime.CommitPlugin(t.Profile,plan);
                        message=reinitialize ? "已重新初始化并保留运行状态" : "已生效并保存下次启动版本";
                        status="applied";
                        RecordExecution(status,message);
                    } catch (Exception e) {
                        // A transport error or a matching current image proves no execution.
                        // Never repair a pin or advance to another target on an unknown outcome.
                        string outcome=e is PluginRejected ? "failed" : "unconfirmed";
                        RecordExecution(outcome,e is PluginRejected && !e.Message.Contains('\\') ? e.Message : "执行结果待核对");
                        runtime.RecordPlugin(t.Profile,plan,outcome,e.Message);
                        throw;
                    }
                }
                runtime.RecordPlugin(t.Profile,plan,status,message);
                if(batch.Targets.Count>1 && status is "applied" or "same") {
                    var seen=await PluginRequest(session,t.Identity!,"plugin-status",item.Name);
                    if(seen.Status!="status" || !SameHash(seen.Sha256,item.Sha256) ||
                        !runtime.GetSelection(t.Profile).Plugins.Contains(item))
                        throw new IOException("运行或启动摘要未确认，请按编号核对 "+batch.Id);
                }
                lines.Add(current+" · "+message);
                workspace.Audit("live-plugin",t.Profile.Id,new {ticket=batch.Id,item.Name,item.Sha256,previous=plan.Previous?.Sha256,status});
            }
            return new(true,string.Join("\n",lines)) { Execution=execution };
        } catch (Exception e) {
            lines.Add(current+" · 已停止后续操作 · "+e.Message);
            return new(false,string.Join("\n",lines)) { Execution=execution };
        } finally {
            foreach (var gate in held) gate.Release();
            startupGate.Release();
        }
    }
}
