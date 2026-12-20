using System.Diagnostics;
using System.Text.Json.Nodes;
using UTSLManager;

if (args.Length == 2 && args[0] is "interrupt" or "interrupt-link" or "interrupt-undo") {
    OfflineId.Run(args[1], "apply", msg => {
        if(args[0]=="interrupt" && msg=="applied 6" || args[0]=="interrupt-link" && msg.StartsWith("staged ")
            || args[0]=="interrupt-undo" && msg.StartsWith("undone "))Environment.Exit(86);
        if(args[0]=="interrupt-undo" && msg.StartsWith("applied ") && File.Exists(Path.Combine(args[1],OfflineId.Roster))
            && File.ReadAllText(Path.Combine(args[1],OfflineId.Roster)).Contains("pigeonrpg"))throw new IOException("模拟提交前失败");
    });
    return;
}

var suite = Path.Combine(args.Single(), "synthetic-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(suite);
int passed = 0;
void Check(bool ok, string label) {
    if (!ok) throw new Exception(label);
    Console.WriteLine("[PASS] " + label);
    passed++;
}
void Block(Action work, string label) {
    try { work(); }
    catch (IOException ex) { Console.WriteLine("拒绝 " + ex.Message); Check(true, label); return; }
    throw new Exception("未拒绝 " + label);
}
string Make(string label) {
    string root = Path.Combine(suite, label);
    Json.Save(Path.Combine(root,"依赖/layout-v3.json"),new {schema=3});
    var ws = new Workspace(root);
    Json.Save(Path.Combine(ws.Data,"shared-worlds.json"),new {schema=1,directory="服务器配置/地图"});
    var profile = new ServerProfile { Id="2", Folder="2.PigeonRPG", Name="苍穹传说", Ports=[49112], Arguments=["2","rpg"], UseManagedLauncherShutdown=true };
    var peer = new ServerProfile { Id="pigeonlive", Folder="1.PigeonLive", Name="2", Ports=[49113] };
    var city = new ServerProfile { Id="pigeongame", Folder="0.PigeonGame", Name="流光城", Ports=[49114] };
    Directory.CreateDirectory(ws.ServerDirectory(city));
    Directory.CreateDirectory(ws.ServerDirectory(peer));
    ws.Save([city,peer,profile]);
    var source = ws.ServerDirectory(profile);
    Directory.CreateDirectory(source);
    File.Copy(typeof(Workspace).Assembly.Location, Path.Combine(source,profile.Executable));
    Json.Save(Path.Combine(source,"config/config.json"), new { serverId="2",route="rpg", season=2 });
    Json.Save(Path.Combine(source,"Data/player.json"),new {slot=2,name="synthetic"});
    var rt = new SharedRuntime(ws);
    rt.SaveSelection(profile, new(true,[]));
    rt.Prepare(profile);
    File.WriteAllText(Path.Combine(source,"demo.pdb"),"v2");
    rt.Prepare(profile);
    File.WriteAllText(Path.Combine(ws.Data,"persistent/2/GenerateMap/sentinel"),"before");
    File.WriteAllText(Path.Combine(ws.Backups,"Servers/2/history"),"old");
    Json.Save(Path.Combine(ws.Data,"runtime-failures/2/prepare-failed.json"),new {Id="2"});
    var launch=rt.Prepare(profile);
    var identity=new ProcessIdentity(2147483647,123,launch.Executable);
    Json.Save(Path.Combine(ws.Data,"runs/2.json"),identity);
    Json.Save(Path.Combine(ws.Data,"runtime-runs/2.json"),new {Identity=identity,launch});
    Json.Save(Path.Combine(source,".manager-runtime-process.json"),new RuntimeProcessMarker(source,identity,launch));
    return root;
}
Console.WriteLine("LAB " + suite);
string root = Make("roundtrip");
string P(string name) => Path.Combine(root,name);
string D(string name) => P("依赖/ManagerData/"+name);
string S(string name) => P("依赖/Sandboxes/"+name);
var workspace = new Workspace(root);
var runtime = new SharedRuntime(workspace);
var old = workspace.Load().Single(x=>x.Id=="2");
var source = workspace.ServerDirectory(old);
string selection = Hashes.FileSha(D("runtime-selections/2.json"));
string roster = File.ReadAllText(D("servers.json"));
var backup = runtime.CreateStorageBackup(old);
var player=Hashes.FileSha(Path.Combine(source,"Data/player.json"));
var config=Hashes.FileSha(Path.Combine(source,"config/config.json"));
var audit=Hashes.FileSha(D("actions.jsonl"));
var index=JsonNode.Parse(File.ReadAllBytes(D("runtime-slots/2.json")))!;
Check(new[]{"Current","Previous"}.All(k=>index[k]!["ProfileId"]!.GetValue<string>()=="2" &&
    index[k]!["Folder"]!.GetValue<string>()=="2.PigeonRPG" && index[k]!.AsObject().Count==8)
    && index["Schema"]!.GetValue<int>()==1 && Directory.Exists(S(".manager-slots/2/previous"))
    && new DirectoryInfo(S("2.PigeonRPG/服数据")).LinkTarget==source && Directory.Exists(P("备份/Servers/2"))
    && Directory.Exists(D("persistent/2")) && JsonNode.Parse(roster)![2]!.AsObject().Count==11,"生产脱敏结构双代与 11 个登记字段");
string archive = P($"备份/Storage/2/{backup.Id}/manifest.json");
string original = Hashes.FileSha(archive);
OfflineId.Run(root,"check");
Check(roster==File.ReadAllText(D("servers.json")) && !Directory.Exists(D("persistent/pigeonrpg")), "预检不迁移");
using(var self=Process.GetCurrentProcess()) {
    var stale=File.ReadAllBytes(D("runs/2.json"));
    Json.Save(D("runs/2.json"),new ProcessIdentity(self.Id,self.StartTime.ToUniversalTime().Ticks,Environment.ProcessPath!));
    Block(()=>OfflineId.Run(root,"apply"),"进程身份仍存活");
    File.WriteAllBytes(D("runs/2.json"),stale);
}
Directory.CreateDirectory(P("备份/Servers/pigeonrpg"));
Block(()=>OfflineId.Run(root,"apply"),"不能接管未知备份目录");
Directory.Delete(P("备份/Servers/pigeonrpg"));
using(File.Open(D("persistent/2/GenerateMap/sentinel"),FileMode.Open,FileAccess.Read,FileShare.None))
    Block(()=>OfflineId.Run(root,"check"),"持久文件被占用");
Directory.Delete(S("2.PigeonRPG/服数据"));
SharedRuntime.LinkForMigration(S("2.PigeonRPG/服数据"),P("服务器配置/1.PigeonLive"));
Block(()=>OfflineId.Run(root,"apply"),"服数据错指其他服");
Directory.Delete(S("2.PigeonRPG/服数据"));
SharedRuntime.LinkForMigration(S("2.PigeonRPG/服数据"),source);
using (File.Open(D("host.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None))
    Block(()=>OfflineId.Run(root,"apply"),"共享 Host 运行");
using (File.Open(D("runtime-selections/2.json"),FileMode.Open,FileAccess.Read,FileShare.None))
    Block(()=>OfflineId.Run(root,"check"),"文件被占用");
Directory.CreateDirectory(S(".manager-slots/2/pending"));
Block(()=>OfflineId.Run(root,"check"),"发布未完成");
Directory.Delete(S(".manager-slots/2/pending"));
Directory.CreateDirectory(D("persistent/pigeonrpg"));
Block(()=>OfflineId.Run(root,"apply"),"目标冲突");
Directory.Delete(D("persistent/pigeonrpg"));
var changedRoster=roster.Replace("\"pigeonlive\"","\"PIGEONRPG\"");
File.WriteAllText(D("servers.json"),changedRoster);
Block(()=>OfflineId.Run(root,"apply"),"登记 ID 大小写冲突");
File.WriteAllText(D("servers.json"),roster);
Json.Save(D("shared-worlds.json"),new {schema=1,directory="其他目录"});
Block(()=>OfflineId.Run(root,"check"),"共享地图标记失配");
Json.Save(D("shared-worlds.json"),new {schema=1,directory="服务器配置/地图"});
var foreign=D("persistent/2/forbidden");
SharedRuntime.LinkForMigration(foreign,P("服务器配置/1.PigeonLive"));
Block(()=>OfflineId.Run(root,"check"),"持久目录内联接不能跟随");
Directory.Delete(foreign);
var wrong=S("2.PigeonRPG/运行环境/backups");
var external=P("outside");
Directory.CreateDirectory(external);
File.WriteAllText(Path.Combine(external,"untouched"),"safe");
Directory.Delete(wrong);
Directory.CreateSymbolicLink(wrong,external);
Block(()=>OfflineId.Run(root,"apply"),"外部符号链接拒绝");
Check(File.ReadAllText(Path.Combine(external,"untouched"))=="safe","保护外部目标");
Directory.Delete(wrong);
SharedRuntime.LinkForMigration(wrong,P("备份/Servers/2"));
var manifest=S(".manager-slots/2/previous/runtime-manifest.json");
var bytes=File.ReadAllBytes(manifest);
File.AppendAllText(manifest," ");
Block(()=>OfflineId.Run(root,"check"),"上一代清单被改动");
File.WriteAllBytes(manifest,bytes);
Block(()=>OfflineId.Run(root,"apply",s=>{if(s=="applied 6")throw new IOException("注入故障");}),"写后失败回滚");
OfflineId.Run(root,"check");
Check(roster==File.ReadAllText(D("servers.json")) && File.Exists(D("runs/2.json")),"回滚保留原文和历史");
var start = new ProcessStartInfo(Environment.ProcessPath!) {UseShellExecute=false,CreateNoWindow=true};
start.ArgumentList.Add("interrupt");start.ArgumentList.Add(root);
using (var child = Process.Start(start)!) {
    Check(child.WaitForExit(15000) && child.ExitCode==86,"模拟进程中断");
}
Block(()=>OfflineId.Run(root,"apply"),"中断禁止覆盖");
var active=D("profile-id-active.json");
var journal=File.ReadAllBytes(active);
var damaged=JsonNode.Parse(journal)!;
damaged["PlanSha"]=new string('0',64);
File.WriteAllText(active,damaged.ToJsonString());
Block(()=>OfflineId.Run(root,"recover"),"损坏日志拒绝恢复");
File.WriteAllBytes(active,journal);
OfflineId.Run(root,"recover");
OfflineId.Run(root,"check");
foreach(string interrupt in new[]{"interrupt-link","interrupt-undo"}) {
    start.ArgumentList[0]=interrupt;
    using var process=Process.Start(start)!;
    Check(process.WaitForExit(30000) && process.ExitCode==86,interrupt);
    OfflineId.Run(root,"recover");
    OfflineId.Run(root,"check");
    Check(!Directory.EnumerateDirectories(D("profile-id-history")).SelectMany(d=>Directory.EnumerateFileSystemEntries(d))
        .Any(p=>(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0),"中断恢复后历史无联接 "+interrupt);
}
Block(()=>OfflineId.Run(root,"apply",msg=>{
    if(msg.StartsWith("applied ") && Directory.Exists(D("persistent/pigeonrpg"))) {
        Directory.CreateDirectory(D("persistent/2"));
        File.WriteAllText(D("persistent/2/collision"),"external");
        throw new IOException("故障后原名被占用");
    }
}),"回滚遇冲突保持活动日志");
Block(()=>OfflineId.Run(root,"recover"),"恢复拒绝覆盖未知目录");
Check(File.Exists(active) && File.ReadAllText(D("persistent/2/collision"))=="external","保留现场");
Directory.Move(D("persistent/2"),P("foreign"));
OfflineId.Run(root,"recover");
OfflineId.Run(root,"check");
Block(()=>OfflineId.Run(root,"apply",msg=>{
    if(msg.StartsWith("applied ") && File.Exists(D("servers.json")) && File.ReadAllText(D("servers.json")).Contains("pigeonrpg"))
        throw new IOException("切换登记后故障");
}),"最后一步故障回滚全部联接与两代元数据");
OfflineId.Run(root,"check");
OfflineId.Run(root,"apply");
var next=workspace.Load().Single(x=>x.Id=="pigeonrpg");
Check(File.ReadAllText(D("servers.json"))==roster.Replace("\"Id\":\"2\"","\"Id\":\"pigeonrpg\""),"只改苍穹 ID");
Check(selection==Hashes.FileSha(D("runtime-selections/pigeonrpg.json")) && !File.Exists(D("runtime-selections/2.json")),"选择逐字节保留");
Check(!File.Exists(D("runs/2.json")) && !File.Exists(D("runs/pigeonrpg.json")) && !Directory.Exists(D("runtime-failures/2")),"不复用运行身份");
Check(!File.Exists(D("runtime-runs/2.json")) && !File.Exists(Path.Combine(source,".manager-runtime-process.json"))
    && Hashes.FileSha(Path.Combine(source,"Data/player.json"))==player && Hashes.FileSha(Path.Combine(source,"config/config.json"))==config
    && Hashes.FileSha(D("actions.jsonl"))==audit,"角色、外部服号、旧审计逐字节不变，旧运行标记归档");
Check(File.ReadAllText(P("备份/Servers/2/history"))=="old" && Hashes.FileSha(archive)==original,"旧备份完整");
Check(File.ReadAllText(D("persistent/pigeonrpg/GenerateMap/sentinel"))=="before","持久内容保留");
foreach(string dir in new[]{"2.PigeonRPG/运行环境",".manager-slots/pigeonrpg/previous"}) {
    Check(new DirectoryInfo(S(dir+"/GenerateMap")).LinkTarget==D("persistent/pigeonrpg/GenerateMap").Replace('/','\\'),"新联接 "+dir);
}
OfflineId.Run(root,"verify");
Block(()=>OfflineId.Run(root,"apply"),"拒绝重复迁移");
runtime.Prepare(next);
runtime.Prepare(next);
File.WriteAllText(D("persistent/pigeonrpg/GenerateMap/sentinel"),"after");
File.WriteAllText(P("备份/Servers/pigeonrpg/new"),"latest");
var fresh=runtime.CreateStorageBackup(next);
OfflineId.Run(root,"check-reverse");
OfflineId.Run(root,"reverse");
OfflineId.Run(root,"verify");
runtime.Prepare(old);
Check(File.ReadAllText(D("persistent/2/GenerateMap/sentinel"))=="after" && File.Exists(P("备份/Servers/pigeonrpg/new")),"反向带回现役持久数据，保留两侧备份");
Check(Hashes.FileSha(archive)==original && File.Exists(P($"备份/Storage/pigeonrpg/{fresh.Id}/manifest.json")),"两代归档归属");
var restore=runtime.PreviewStorageRestore(old,backup.Id);
runtime.RestoreStorageBackup(old,backup.Id,restore.PlanSha256);
Check(File.ReadAllText(D("persistent/2/GenerateMap/sentinel"))=="before","旧 ID 管理器校验并恢复旧归档");
OfflineId.Run(root,"check");
OfflineId.Run(root,"apply");
OfflineId.Run(root,"verify");
Check(File.Exists(P("备份/Servers/pigeonrpg/new")) && Hashes.FileSha(archive)==original,"回退后可再次升级，仅复用已登记归档");
runtime.PreviewStorageRestore(next,fresh.Id);
OfflineId.Run(root,"reverse");
Directory.Move(P("备份/Servers/pigeonrpg"),P("备份/Servers/protected"));
Directory.CreateDirectory(P("备份/Servers/pigeonrpg"));
Block(()=>OfflineId.Run(root,"apply"),"已登记归档被换成同名目录时拒绝");
Console.WriteLine($"PASS {passed}");
