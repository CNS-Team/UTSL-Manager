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

    public PluginPlan PlanPlugin(ServerProfile profile, PluginArtifact artifact) {
        lock(Gate) {
            using var lease=LockPluginLibrary();
            var old=ReadSelection(profile);
            if(!old.Enabled) throw new IOException("请先启用此服的独立沙箱");
            var before=old.Plugins.SingleOrDefault(p=>string.Equals(p.Name,artifact.Name,StringComparison.OrdinalIgnoreCase));
            var chosen=before==null ? [.. old.Plugins,artifact] : old.Plugins.Select(a=>a==before ? artifact : a).ToArray();
            var candidate=PlanPlugins(chosen).Single(x=>x.Artifact==artifact);
            bool hold=candidate.Metadata.Directory!=null ||
                !string.Equals(artifact.FileName,artifact.Name+".dll",StringComparison.OrdinalIgnoreCase) ||
                before!=null && (before.FileName!=artifact.FileName || ReadModule(ResolvePlugin(before)).Directory!=null);
            return new(profile.Id,artifact,before,candidate.Source,Hashes.FileSha(SelectionPath(profile)),hold);
        }
    }

    // The live generation remains byte-for-byte unchanged. A successful handoff advances
    // only the next-launch pin. Never rewrite support bindings or other plugins here.
    public void CommitPlugin(ServerProfile profile,PluginPlan plan) {
        lock(Gate) {
            using var lease=LockPluginLibrary();
            string path=SelectionPath(profile);
            if(profile.Id!=plan.ProfileId || plan.NeedsMaintenance || Hashes.FileSha(path)!=plan.SelectionHash)
                throw new IOException("插件选版已变化或需要维护，请重新检查");
            var old=ReadSelection(profile);
            if(!old.Enabled) throw new IOException("未启用沙箱");
            var before=old.Plugins.SingleOrDefault(a=>string.Equals(a.Name,plan.Candidate.Name,StringComparison.OrdinalIgnoreCase));
            if(before!=plan.Previous || before!=null && (before.FileName!=plan.Candidate.FileName || ReadModule(ResolvePlugin(before)).Directory!=null))
                throw new IOException("原插件选版不符");
            var selected=before==null ? [.. old.Plugins,plan.Candidate] :
                old.Plugins.Select(a=>a==before ? plan.Candidate : a).ToArray();
            if(PlanPlugins(selected).Single(x=>x.Artifact==plan.Candidate).Metadata.Directory!=null)
                throw new IOException("共享依赖插件需要维护");
            Json.Save(path,old with { Plugins=selected });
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
            ValidateSelection(selected);
            if(PlanPlugins(selected).Single(a=>a.Artifact==plan.Candidate).Source!=plan.Source)
                throw new IOException("插件库已变化，请重新预检");
            if(!apply) return;
            var support=PinSupport(profile,selected);
            Json.Save(path,old with { Plugins=selected,Support=support });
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
            Json.Save(RecordPath(profile,plan.Candidate.Name),new PluginRecord(plan,status,message,DateTimeOffset.Now));
        }
    }
    public PluginRecord? LastPluginRecord(ServerProfile profile,string name) {
        lock(Gate) {
            string file=RecordPath(profile,name);
            return File.Exists(file) ? Json.Decode<PluginRecord>(File.ReadAllText(file)) : null;
        }
    }
}
