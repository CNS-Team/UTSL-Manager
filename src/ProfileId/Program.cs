using System.Text.Json;

namespace UTSLManager;

internal static class OfflineId {
    internal const string Old="2", New="pigeonrpg", Folder="2.PigeonRPG";
    internal const string Data="依赖/ManagerData", Boxes="依赖/Sandboxes";
    internal const string Active=Data+"/profile-id-active.json", History=Data+"/profile-id-history";
    internal const string Roster=Data+"/servers.json";

    public static int Main(string[] args) {
        if (args.Length != 2) {
            Console.Error.WriteLine("UTSL.ProfileId <管理器绝对目录> check|apply|verify|check-reverse|reverse|recover");
            return 2;
        }
        try { Run(args[0],args[1],Console.WriteLine); return 0; }
        catch (Exception e) { Console.Error.WriteLine("拒绝或中止 "+e.Message); return 1; }
    }

    internal static void Require(bool condition, string reason) {
        if (!condition) throw new IOException(reason);
    }
    internal static bool Exists(string path) {
        try { File.GetAttributes(path); return true; }
        catch (FileNotFoundException) {return false;}
        catch (DirectoryNotFoundException) {return false;}
    }
    internal static void Run(string root, string command, Action<string>? trace=null) {
        Require(command is "check" or "check-reverse" or "apply" or "reverse" or "recover" or "verify","未知操作");
        Require(OperatingSystem.IsWindows() && Path.IsPathFullyQualified(root) && char.IsAsciiLetter(root[0]) && root[1]==':',"仅接受本机 Windows 绝对路径");
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        Require(new DriveInfo(Path.GetPathRoot(root)!).DriveType==DriveType.Fixed,"必须为本地固定磁盘");
        var volume=Path.GetPathRoot(root)!;
        SharedRuntime.Local(volume,root[volume.Length..]);
        string PathOf(string relative) => SharedRuntime.Local(root,relative);
        foreach (string dir in new[]{Data,Boxes,"服务器配置","服务器配置/地图","Plugins","备份","依赖/Library"})
            Require(Directory.Exists(PathOf(dir)), "缺少 v3 实体目录 "+dir);
        Require(File.Exists(PathOf("依赖/layout-v3.json")) && File.Exists(PathOf(Data+"/shared-worlds.json"))
            && !Exists(PathOf("依赖/Plugins")),"仅支持已完成目录迁移的共享地图 v3 工作区");
        using var locks=new OfflineLocks();
        foreach(string file in new[]{Data+"/host.lock",Data+"/manager-deployment.lock","依赖/Library/plugin-library.lock"})
            locks.Take(PathOf(file));
        using var worlds=JsonDocument.Parse(SharedRuntime.Metadata(PathOf(Data+"/shared-worlds.json")),new JsonDocumentOptions{AllowDuplicateProperties=false});
        Require(worlds.RootElement.GetProperty("schema").GetInt32()==1 &&
            worlds.RootElement.GetProperty("directory").GetString()?.Replace('\\','/')=="服务器配置/地图","共享地图标记不匹配");
        var ws=new Workspace(root);
        var rt=new SharedRuntime(ws);
        bool recovering=command=="recover";
        Require(Exists(PathOf(Active))==recovering,recovering?"没有待恢复的迁移":"存在未完成事务，请先 recover");
        var interrupted=recovering?Transaction.Open(ws,trace):null;
        byte[] roster=interrupted?.RosterBytes() ?? SharedRuntime.Metadata(PathOf(Roster));
        var profiles=ReadRoster(roster);
        var target=profiles.Single(p=>p.Folder==Folder);
        foreach (var profile in profiles) {
            rt.CheckStopped(profile,locks);
            if(profile==target) rt.CheckAlternateStopped(profile with {Id=profile.Id==Old?New:Old});
        }
        if (recovering) {
            interrupted!.Rollback(()=>rt.InspectId(target,null,trace));
            trace?.Invoke("已回到迁移前状态 "+target.Id);
            return;
        }
        rt.CheckIdle(profiles);
        if(command=="verify") { rt.InspectId(target,null,trace); trace?.Invoke("校验通过 "+target.Id); return; }
        bool reverse=command is "check-reverse" or "reverse";
        string from=reverse?New:Old, to=reverse?Old:New;
        Require(target.Id==from,"源 ID 不匹配，当前为 "+target.Id);
        var tx=new Transaction(ws,from,to,trace);
        rt.InspectId(target,tx,trace);
        var next=SwapId(roster,from,to);
        tx.Replace(Roster,next);
        Require(SharedRuntime.Metadata(PathOf(Roster)).AsSpan().SequenceEqual(roster),"检查期间登记文件已变化");
        tx.Describe();
        if(command is "check" or "check-reverse") {trace?.Invoke("预检通过，不迁移");return;}
        tx.Execute(()=>{
            Require(SharedRuntime.Metadata(PathOf(Roster)).AsSpan().SequenceEqual(next),"登记回读复核失败");
            rt.InspectId(target with { Id=to },null,trace);
        },()=>rt.InspectId(target,null,trace));
        trace?.Invoke("完成 "+from+" -> "+to);
    }

    static List<ServerProfile> ReadRoster(byte[] bytes) {
        using var doc=JsonDocument.Parse(WithoutBom(bytes).ToArray(),new JsonDocumentOptions {AllowDuplicateProperties=false});
        foreach(var item in doc.RootElement.EnumerateArray()) {
            var keys=item.EnumerateObject().Select(p=>p.Name).ToArray();
            Require(keys.Contains("Id") && keys.Contains("Folder") && keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()==keys.Length,
                "登记缺少明确的 Id/Folder 或存在重复字段");
        }
        var list=JsonSerializer.Deserialize<List<ServerProfile>>(WithoutBom(bytes),Json.Options)!;
        Require(list.All(p=>p.ExistingDirectory==null && !string.IsNullOrWhiteSpace(p.Id) && !string.IsNullOrWhiteSpace(p.Folder))
            && list.Select(p=>p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count()==list.Count
            && list.Select(p=>p.Folder).Distinct(StringComparer.OrdinalIgnoreCase).Count()==list.Count
            && list.Count(p=>p.Folder==Folder && (p.Id==Old || p.Id==New))==1
            && list.Count(p=>p.Id==Old || p.Id.Equals(New,StringComparison.OrdinalIgnoreCase))==1,"实例登记存在冲突、外置路径或目标不唯一");
        return list;
    }
    static ReadOnlySpan<byte> WithoutBom(byte[] bytes) => bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble)?bytes.AsSpan(3):bytes;
    static byte[] SwapId(byte[] bytes,string from,string to) {
        var content=WithoutBom(bytes);
        var reader=new Utf8JsonReader(content);
        while(reader.Read()) {
            if(reader.TokenType!=JsonTokenType.PropertyName || reader.CurrentDepth!=2 || !reader.ValueTextEquals("Id") || !reader.Read() || !reader.ValueTextEquals(from)) continue;
            int offset=bytes.Length-content.Length;
            byte[] result=[..bytes.AsSpan(0,offset+(int)reader.TokenStartIndex),..JsonSerializer.SerializeToUtf8Bytes(to),..bytes.AsSpan(offset+(int)reader.BytesConsumed)];
            Require(ReadRoster(result).Single(p=>p.Folder==Folder).Id==to,"登记复核失败");
            return result;
        }
        throw new IOException("未找到目标 ID");
    }
}

internal sealed class OfflineLocks:IDisposable {
    readonly Stack<FileStream> leases=new();
    internal void Take(string path) {
        try {
            // 只清理由本次检查创建的临时锁。现有文件从不截断或删除。
            bool exists=OfflineId.Exists(path);
            leases.Push(new FileStream(path,exists?FileMode.Open:FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1,
                exists?FileOptions.None:FileOptions.DeleteOnClose));
        } catch(IOException e) { throw new IOException("占用或无法取得离线锁 "+path,e); }
    }
    public void Dispose() {while(leases.TryPop(out var lease))lease.Dispose();}
}
