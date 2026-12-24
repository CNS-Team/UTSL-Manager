namespace UTSLManager;

public sealed record PluginPlan(string ProfileId, PluginArtifact Candidate, PluginArtifact? Previous,
    string Source, string SelectionHash, bool NeedsMaintenance);
public sealed record PluginRecord(PluginPlan Plan,string Status,string Message,DateTimeOffset Time);
public sealed record LivePluginResponse(bool Ok,string Status,string Message,string Ticket="",string Sha256="",string Previous="");

public sealed partial class SharedRuntime {
    // Always resolve an immutable library artifact, including archived versions.
    public string[] PluginTargets(PluginArtifact artifact,string? installId) {
        lock(Gate) {
            var targets = new List<string>();
            foreach (var p in workspace.Load()) {
                if (installId!=null && p.Id!=installId) continue;
                var current=ReadSelection(p);
                bool exists=current.Plugins.Any(a=>StringComparer.OrdinalIgnoreCase.Equals(a.Name,artifact.Name));
                if (installId!=null && exists) throw new IOException("目标服已选用此插件，请使用更新");
                if (current.Enabled && (installId!=null || exists)) targets.Add(p.Id);
            }
            if(targets.Count==0) throw new IOException("没有符合条件的目标服。新插件请先选择启用沙箱的目标服。");
            return targets.ToArray();
        }
    }

    public PluginArtifact PreviousPlugin(ServerProfile profile,string name) {
        lock(Gate) {
            var selected=ReadSelection(profile).Plugins.SingleOrDefault(p=>string.Equals(p.Name,name,StringComparison.OrdinalIgnoreCase));
            if(selected==null) throw new IOException("此服未启用该插件。");
            string file=RecordPath(profile,selected.Name)+".previous";
            var record=File.Exists(file) ? Json.Decode<PluginRecord>(File.ReadAllText(file)) : LastPluginRecord(profile,selected.Name);
            if(record is not {Status:"applied" or "selected"} || record.Plan.ProfileId!=profile.Id ||
                record.Plan.Candidate!=selected || record.Plan.Previous is not { } old ||
                !string.Equals(old.Name,selected.Name,StringComparison.OrdinalIgnoreCase) || old.Sha256==selected.Sha256)
                throw new IOException("没有对应当前选版的上一次交接记录。请从「查看历史」选择兼容版本。");
            ResolvePlugin(old);
            return old;
        }
    }

    public PluginPlan PlanPlugin(ServerProfile profile, PluginArtifact artifact) {
        lock(Gate) {
            using var lease=LockPluginLibrary();
            var old=ReadSelection(profile);
            if(!old.Enabled) throw new IOException("请先启用此服的独立沙箱");
            var before=old.Plugins.SingleOrDefault(p=>string.Equals(p.Name,artifact.Name,StringComparison.OrdinalIgnoreCase));
            var chosen=before==null ? [.. old.Plugins,artifact] : old.Plugins.Select(a=>a==before ? artifact : a).ToArray();
            var plugins=PlanPlugins(chosen);
            CheckCompatibility(profile,old,plugins,checkProviders:false);
            var candidate=plugins.Single(x=>x.Artifact==artifact);
            bool hold=candidate.Metadata.Directory!=null ||
                !string.Equals(artifact.FileName,artifact.Name+".dll",StringComparison.OrdinalIgnoreCase) ||
                before!=null && (before.FileName!=artifact.FileName || ReadModule(ResolvePlugin(before)).Directory!=null);
            if (hold && before?.FileName == artifact.FileName && artifact.FileName == artifact.Name+".dll" &&
                InheritSupport(old,before,candidate) != null) hold=false;
            return new(profile.Id,artifact,before,candidate.Source,Hashes.FileSha(SelectionPath(profile)),hold);
        }
    }

    // The live generation remains byte-for-byte unchanged. A successful handoff advances
    // only the next-launch pin. Only a verified same-core package can rebind its own support.
    public void CommitPlugin(ServerProfile profile,PluginPlan plan) {
        lock(Gate) {
            using var lease=LockPluginLibrary();
            string path=SelectionPath(profile);
            if(profile.Id!=plan.ProfileId || plan.NeedsMaintenance || Hashes.FileSha(path)!=plan.SelectionHash)
                throw new IOException("插件选版已变化或需要维护，请重新检查");
            var old=ReadSelection(profile);
            if(!old.Enabled) throw new IOException("未启用沙箱");
            var before=old.Plugins.SingleOrDefault(a=>string.Equals(a.Name,plan.Candidate.Name,StringComparison.OrdinalIgnoreCase));
            if(before!=plan.Previous || before!=null && (before.FileName!=plan.Candidate.FileName))
                throw new IOException("原插件选版不符");
            var selected=before==null ? [.. old.Plugins,plan.Candidate] :
                old.Plugins.Select(a=>a==before ? plan.Candidate : a).ToArray();
            var plugins=PlanPlugins(selected);
            var next=plugins.Single(x=>x.Artifact==plan.Candidate);
            var support=old.Support;
            if (next.Source!=plan.Source) throw new IOException("插件库已变化");
            if (next.Metadata.Directory!=null || before!=null && ReadModule(ResolvePlugin(before)).Directory!=null) {
                var files=InheritSupport(old,before,next) ?? throw new IOException("共享依赖插件需要维护");
                var binding=BindingPath(next.Artifact.Sha256);
                if (!File.Exists(binding)) WriteNewJson(binding,new SupportBinding(next.Metadata.Name,next.Artifact.Sha256,files));
                support=[..(support??[]).Where(f=>f.Module!=next.Metadata.Name),..files];
            }
            var updated=old with { Plugins=selected, Support=support };
            CheckCompatibility(profile,updated,plugins);
            Json.Save(path,updated);
        }
    }

    // Called by the host only while holding the stopped profile's lifecycle gate.
    public void CheckStaged(ServerProfile profile,PluginPlan plan,bool apply=false) {
        lock(Gate) {
            using var lease=LockPluginLibrary();
            var path=SelectionPath(profile);
            if(profile.Id!=plan.ProfileId || LastPluginRecord(profile,plan.Candidate.Name) is not { Status:"pending" } last ||
                last.Plan!=plan || Hashes.FileSha(path)!=plan.SelectionHash)
                throw new IOException("暂存版本或选版已变更，请重新预检并暂存");
            var old=ReadSelection(profile);
            var before=old.Plugins.SingleOrDefault(a=>string.Equals(a.Name,plan.Candidate.Name,StringComparison.OrdinalIgnoreCase));
            if(!old.Enabled || before!=plan.Previous) throw new IOException("原插件选版不符");
            PluginArtifact[] selected=before==null ? [.. old.Plugins,plan.Candidate] :
                old.Plugins.Select(a=>a==before ? plan.Candidate : a).ToArray();
            var plugins=PlanPlugins(selected);
            CheckCompatibility(profile,old,plugins,checkProviders:false);
            if(plugins.Single(a=>a.Artifact==plan.Candidate).Source!=plan.Source)
                throw new IOException("插件库已变化，请重新预检");
            if(!apply) return;
            var updated=old with { Plugins=selected,Support=PinSupport(profile,plugins) };
            CheckCompatibility(profile,updated,plugins);
            Json.Save(path,updated);
        }
    }

    string RecordPath(ServerProfile profile,string name) {
        ValidateId(profile.Id);
        ValidateLeaf(name);
        string dir=CreateDirectory(Safe(workspace.Data,"plugin-maintenance/"+profile.Id));
        return Safe(dir,name+".json");
    }
    public void RecordPlugin(ServerProfile profile,PluginPlan plan,string status,string message) {
        lock(Gate) {
            if(profile.Id!=plan.ProfileId) throw new IOException("插件任务与目标服不符");
            var path=RecordPath(profile,plan.Candidate.Name);
            var record=new PluginRecord(plan,status,message,DateTimeOffset.Now);
            if(status is "applied" or "selected" && plan.Previous!=null && plan.Previous.Sha256!=plan.Candidate.Sha256)
                Json.Save(path+".previous",record);
            Json.Save(path,record);
        }
    }
    public PluginRecord? LastPluginRecord(ServerProfile profile,string name) {
        lock(Gate) {
            string file=RecordPath(profile,name);
            return File.Exists(file) ? Json.Decode<PluginRecord>(File.ReadAllText(file)) : null;
        }
    }
}
