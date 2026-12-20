using System.Security.Cryptography;
using System.Text.Json;
using static UTSLManager.OfflineId;
using static UTSLManager.SharedRuntime;

namespace UTSLManager;

// active 始终指向「最后一条可能已经执行的操作」。前滚/回滚在改名与更新游标之间
// 被终止时，依靠两端是否存在和文件哈希/目录文件号辨认现场，不猜测、不覆盖。
internal sealed class Transaction(Workspace workspace,string from,string to,Action<string>? log) {
    sealed record Step(string Kind,string A,string B,string Proof);
    sealed record Plan(int Schema,string Root,string From,string To,string RosterSha,Step[] Steps);
    sealed record Cursor(string Id,string PlanSha,int Index);
    readonly List<Step> steps=[];
    readonly Dictionary<string,byte[]> inputs=[];
    Cursor cursor=new(Guid.NewGuid().ToString("N"),"",-1);
    string Root => workspace.Root;
    string Journal => Local(Root,History+"/"+cursor.Id);
    string PathOf(string path) => path.StartsWith('@')?Local(Journal,path[1..]):Local(Root,path);
    string ActiveFile => Local(Root,Active);
    internal static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value,Json.Options);
    static T Read<T>(byte[] bytes) => JsonSerializer.Deserialize<T>(bytes,Json.Options) ?? throw new IOException("空事务记录");
    static void Write(string path,byte[] bytes) {
        using var stream=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);
        stream.Write(bytes);
        stream.Flush(true);
    }
    void Progress(int index,bool first=false) {
        var next=cursor with {Index=index};
        string tmp=PathOf("@cursor-"+Guid.NewGuid().ToString("N"));
        Write(tmp,Encode(next));
        if(!first) Require(Read<Cursor>(Metadata(ActiveFile))==cursor,"活动日志已变化");
        File.Move(tmp,ActiveFile,!first);
        cursor=next;
    }
    void Finish(string result) {
        Require(Read<Cursor>(Metadata(ActiveFile))==cursor,"活动日志已变化");
        File.Move(ActiveFile,PathOf("@"+result+".json"));
    }
    internal void FileMove(string a,string b) => steps.Add(new("file",a,b,Sha(Metadata(PathOf(a)))));
    internal void DirMove(string a,string b) => steps.Add(new("dir",a,b,DirectoryKey(PathOf(a))));
    internal void Archive(string path,bool directory=false) {
        if(!Exists(PathOf(path)))return;
        string name="@old-"+steps.Count+"-"+Path.GetFileName(path);
        if(directory)DirMove(path,name);else FileMove(path,name);
    }
    internal void Replace(string path,byte[] bytes,string? destination=null) {
        FileMove(path,"@old-"+steps.Count+"-"+Path.GetFileName(path));
        string name="@new-"+steps.Count;
        inputs.Add(name,bytes);
        steps.Add(new("file",name,destination??path,Sha(bytes)));
    }
    internal void Mkdir(string path) => steps.Add(new("empty","@empty-"+steps.Count,path,""));
    // 保留旧身份的备份树。再次往返只认本站上次切出时的卷号和文件号。
    internal void BackupRoots() {
        string history=Local(Root,History);
        var proofs=new Dictionary<string,string>(StringComparer.Ordinal);
        if(Directory.Exists(history)) foreach(string directory in Directory.EnumerateDirectories(history)) {
            string id=Path.GetFileName(directory);
            Require(Guid.TryParseExact(id,"N",out _),"未知迁移历史 "+id);
            string receipt=Local(Root,$"{History}/{id}/committed.json");
            if(!Exists(receipt))continue;
            var done=Read<Cursor>(Metadata(receipt));
            var content=Metadata(Local(Root,$"{History}/{id}/plan.json"));
            Require(done.Id==id && done.PlanSha==Sha(content),"提交凭据不符 "+id);
            var plan=Read<Plan>(content);
            Require(plan.Schema==1 && plan.Root==Root && done.Index==plan.Steps.Length-1,"迁移历史不属于本站 "+id);
            foreach(var step in plan.Steps.Where(s=>s.Kind=="keep" || s.Kind=="empty")) {
                string key=step.Kind=="keep"?step.A:step.B;
                Require(proofs.TryAdd(key,step.Proof) || proofs[key]==step.Proof,"归档目录历史不一致 "+key);
            }
        }
        foreach(string family in new[]{"Servers","Storage"}) {
            string root="备份/"+family;
            if(!Exists(PathOf(root)))Mkdir(root);
            foreach(string id in new[]{from,to}) {
                string path=root+"/"+id;
                bool known=proofs.TryGetValue(path,out string? proof);
                if(!Exists(PathOf(path))) {
                    Require(!known,"已登记备份目录丢失 "+path);
                    if(id==to)Mkdir(path);
                    continue;
                }
                string actual=DirectoryKey(PathOf(path));
                Require(known?actual==proof:id==from,"备份目录身份冲突 "+path);
                steps.Add(new("keep",path,"",actual));
            }
        }
    }
    internal void Junction(string link,string target,bool add) => steps.Add(new(add?"attach":"detach",link,target,""));
    internal void Describe() {
        for(int i=0;i<steps.Count;i++) {
            var s=steps[i];
            log?.Invoke($"{i} {s.Kind} {s.A} -> {s.B} {s.Proof}");
        }
    }

    // 即使日志损坏也不允许恢复任意相对路径。运行数据、角色和地图从不在操作集内。
    void Validate() {
        Require((from,to) is (Old,New) or (New,Old) && steps.Count is >0 and <100,"迁移计划无效");
        string slots=Boxes+"/.manager-slots/";
        string[] generations=[Boxes+"/"+Folder+"/运行环境",slots+from+"/previous"];
        var files=new HashSet<string> {
            Roster,Data+"/runtime-slots/"+from+".json",Data+"/runtime-slots/"+to+".json",
            Data+"/runs/"+from+".json",Data+"/runtime-runs/"+from+".json","服务器配置/"+Folder+"/.manager-runtime-process.json",
            Data+"/runtime-selections/"+from+".json",Data+"/runtime-selections/"+to+".json"
        };
        foreach(var g in generations) {
            files.Add(g+"/runtime-manifest.json");files.Add(g+"/.manager-sandbox.json");
        }
        for(int i=0;i<steps.Count;i++) {
            var (kind,a,b,_)=steps[i];
            bool ok=kind switch {
                "file" => files.Contains(a) && b=="@old-"+i+"-"+Path.GetFileName(a)
                    || a=="@new-"+i && files.Contains(b) || a==Data+"/runtime-selections/"+from+".json" && b==Data+"/runtime-selections/"+to+".json",
                "empty" => a=="@empty-"+i && (b=="备份/Storage" || b=="备份/Servers/"+to || b=="备份/Storage/"+to),
                "keep" => b=="" && a is "备份/Servers/2" or "备份/Servers/pigeonrpg" or "备份/Storage/2" or "备份/Storage/pigeonrpg",
                "dir" => a==slots+from && b==slots+to || a==Data+"/persistent/"+from && b==Data+"/persistent/"+to
                    || a==Data+"/runtime-failures/"+from && b=="@old-"+i+"-"+from,
                "attach" or "detach" => generations.Any(g=>a==g+"/"+Path.GetFileName(a))
                    && b==LinkTarget(Path.GetFileName(a),kind=="attach"?to:from),
                _ => false
            };
            Require(ok,"操作超出迁移范围 "+i);
        }
        Require(steps[^1].B==Roster && steps[^2].A==Roster,"缺少登记操作");
    }
    internal static string LinkTarget(string name,string id) => name switch {
        "backups"=>"备份/Servers/"+id,
        "Core" or "GenerateMap" or "crash-reports" or "dumps"=>Data+"/persistent/"+id+"/"+name,
        _=>throw new IOException("非 ID 联接 "+name)
    };

    internal static Transaction Open(Workspace ws,Action<string>? trace) {
        var state=Read<Cursor>(Metadata(Local(ws.Root,Active)));
        Require(Guid.TryParseExact(state.Id,"N",out _),"日志编号无效");
        var bytes=Metadata(Local(ws.Root,$"{History}/{state.Id}/plan.json"));
        Require(Sha(bytes)==state.PlanSha,"日志摘要不符");
        var plan=Read<Plan>(bytes);
        Require(plan.Schema==1 && plan.Root==ws.Root && state.Index>=-1 && state.Index<plan.Steps.Length,"日志根目录或进度不符");
        var tx=new Transaction(ws,plan.From,plan.To,trace){cursor=state};
        tx.steps.AddRange(plan.Steps);
        tx.Validate();
        Require(!Exists(tx.PathOf("@committed.json")) && !Exists(tx.PathOf("@rolled-back.json")) &&
            Sha(tx.RosterBytes())==plan.RosterSha && plan.RosterSha==plan.Steps[^2].Proof,"事务已结束或原登记变化");
        return tx;
    }
    internal byte[] RosterBytes()=>Metadata(PathOf("@roster.before"));
    internal void Execute(Action post,Action oldCheck) {
        Validate();
        Require(!Exists(Journal),"历史目录冲突");
        Directory.CreateDirectory(Journal);
        log?.Invoke("事务 "+Journal);
        var roster=Metadata(PathOf(Roster));
        Require(Sha(roster)==steps[^2].Proof,"登记已变化");
        Write(PathOf("@roster.before"),roster);
        foreach(var (path,data) in inputs) Write(PathOf(path),data);
        for(int i=0;i<steps.Count;i++) if(steps[i].Kind=="empty") {
            string stage=PathOf(steps[i].A);
            Directory.CreateDirectory(stage);
            steps[i]=steps[i] with {Proof=DirectoryKey(stage)};
        }
        var plan=Encode(new Plan(1,Root,from,to,Sha(roster),steps.ToArray()));
        Write(PathOf("@plan.json"),plan);
        cursor=cursor with {PlanSha=Sha(plan)};
        Progress(-1,true);
        try {
            for(int i=0;i<steps.Count;i++) {
                Progress(i);
                Apply(steps[i],false);
                log?.Invoke($"applied {i}");
            }
            post();
            Finish("committed");
        } catch(Exception failure) {
            try { Rollback(oldCheck); }
            catch(Exception rollback) { throw new IOException($"迁移失败 {failure.Message}，回滚受阻 {rollback.Message}。保持停服，检查后 recover",rollback); }
            throw new IOException("已回滚 "+failure.Message,failure);
        }
    }
    internal void Rollback(Action oldCheck) {
        while(cursor.Index>=0) {
            int i=cursor.Index;
            Apply(steps[i],true);
            Progress(i-1);
            log?.Invoke($"undone {i}");
        }
        Require(Sha(Metadata(PathOf(Roster)))==steps[^2].Proof,"回滚登记校验失败");
        oldCheck();
        Finish("rolled-back");
    }
    void Apply(Step step,bool undo) {
        var (kind,a,b,proof)=step;
        if(kind=="keep") {
            Require(DirectoryKey(PathOf(a))==proof,"归档目录已被替换 "+a);
            return;
        }
        if(kind is "attach" or "detach") {
            string parent=PathOf(a[..a.LastIndexOf('/')]);
            string link=Path.Combine(parent,Path.GetFileName(a)),target=PathOf(b);
            bool attach=(kind=="attach")!=undo;
            // 创建 junction 需要先建空目录，再写 reparse 数据，最后同卷改名。
            // 两个中断窗口都只能在本事务的固定暂存名上恢复，绝不删除其目标。
            string tmp=Path.Combine(Journal,"link-"+cursor.Index);
            if(Exists(tmp)) {
                Require(undo && !Exists(link),"暂存联接冲突 "+tmp);
                if((File.GetAttributes(tmp)&FileAttributes.ReparsePoint)!=0)
                    ValidateLink(tmp,target,true);
                else {
                    Require(Directory.Exists(tmp) && !Directory.EnumerateFileSystemEntries(tmp).Any(),"未知暂存内容 "+tmp);
                    Directory.Move(tmp,PathOf("@unused-"+Guid.NewGuid().ToString("N")));
                }
            }
            if(Exists(link)) {
                Require(!attach || undo,"联接冲突 "+link);
                ValidateLink(link,target,!attach);
            } else if(attach) {
                LinkForMigration(tmp,target);
                log?.Invoke($"staged {cursor.Index}");
                Directory.Move(tmp,link);
                ValidateLink(link,target);
            } else Require(undo,"缺少联接 "+link);
            return;
        }
        string src=PathOf(undo?b:a),dst=PathOf(undo?a:b);
        bool moved=Exists(dst);
        Require(Exists(src)!=moved && (undo || !moved),"改名冲突或两端缺失 "+src+" "+dst);
        string actual=moved?dst:src;
        Require((kind=="file"?Sha(Metadata(actual)):DirectoryKey(actual))==proof,"对象已被替换 "+actual);
        if(kind=="empty")Require(!Directory.EnumerateFileSystemEntries(actual).Any(),"新增备份目标已非空 "+actual);
        if(moved)return;
        if(kind=="file") File.Move(src,dst); else Directory.Move(src,dst);
    }
}
