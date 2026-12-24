using UTSLManager;

if (args is ["--preflight"]) {
    LauncherCompatibilityTests.Run();
    return;
}
if (args is ["--receipts"]) {
    await UTSLManager.Host.ServerManager.CheckReceipts();
    return;
}

var home=Directory.CreateTempSubdirectory("utsl-manager-live-").FullName;
Json.Save(Path.Combine(home,"依赖/layout-v3.json"),new{ schema=3 });
var ws=new Workspace(home);
var runtime=new SharedRuntime(ws);
var profiles=Enumerable.Range(1,3).Select(i=>new ServerProfile {Id="test"+i,Name="测试"+i,Folder=i+".Test",Ports=[49100+i]}).ToArray();
ws.Save([.. profiles]);
foreach(var p in profiles) Directory.CreateDirectory(ws.ServerDirectory(p));
var one=runtime.Import([Path.GetFullPath(args[0])]).Single();
var two=runtime.Import([Path.GetFullPath(args[1])]).Single();
runtime.OrganizeLibrary();
foreach(var p in profiles) runtime.SaveSelection(p,new(true,p==profiles[2] ? [] : [one]));
void Ensure(bool test,string text) {
    if(!test) throw new InvalidOperationException(text);
    Console.WriteLine("PASS "+text);
}
Ensure(runtime.PluginTargets(two,null).SequenceEqual(profiles.Take(2).Select(p=>p.Id)),"only enabled instances");
Ensure(runtime.PluginTargets(two,profiles[2].Id).Single()==profiles[2].Id,"explicit installation");
var pending=runtime.PlanPlugin(profiles[0],two);
runtime.RecordPlugin(profiles[0],pending,"pending","test");
Ensure(runtime.GetSelection(profiles[0]).Plugins.Single()==one,"pending is inert");
runtime.CommitPlugin(profiles[0],pending);
Ensure(runtime.GetSelection(profiles[0]).Plugins.Single()==two && runtime.GetSelection(profiles[1]).Plugins.Single()==one,"isolated pin");
bool stale=false;
try { runtime.CommitPlugin(profiles[0],pending); } catch(IOException) {stale=true;}
Ensure(stale,"stale selection rejected");
void Reject(Action action,string label) {
    try { action(); } catch(IOException) { Ensure(true,label);return; }
    throw new Exception(label);
}
Reject(()=>runtime.CheckStaged(profiles[0],pending,true),"changed selection invalidates stage");
var stage=runtime.PlanPlugin(profiles[2],two);
Reject(()=>runtime.CheckStaged(profiles[2],stage,true),"cannot select without staging");
runtime.RecordPlugin(profiles[2],stage,"pending","test");
Reject(()=>runtime.CheckStaged(profiles[1],stage,true),"wrong server rejected");
runtime.CheckStaged(profiles[2],stage);
Ensure(runtime.GetSelection(profiles[2]).Plugins.Length==0,"preview does not install");
runtime.CheckStaged(profiles[2],stage,true);
Ensure(runtime.GetSelection(profiles[2]).Plugins.Single()==two,"staged install");
Reject(()=>runtime.CheckStaged(profiles[2],stage,true),"stale replay rejected");
runtime.CommitPlugin(profiles[0],runtime.PlanPlugin(profiles[0],one));
Ensure(runtime.GetSelection(profiles[0]).Plugins.Single()==one,"restore archived version");

var selected=runtime.GetSelection(profiles[0]).Plugins.Single();
var oldDrop=runtime.LibraryState().Current.Single();
string drop=Path.Combine(ws.Library,oldDrop.FileName);
var swap=oldDrop.Sha256==one.Sha256?two:one;
var swapFile=swap==one ? args[0] : args[1];
File.Copy(swapFile,drop,true);
Reject(()=>runtime.OrganizeLibrary(),"background reconciliation does not adopt external changes");
var scan=runtime.ScanPluginDirectory();
Ensure(scan.Changes.Single()==swap,"scan identifies exact dropped version");
Ensure(scan.Library.Current.Concat(scan.Library.Archived).Contains(oldDrop),"rollback bytes preserved");
Ensure(runtime.GetSelection(profiles[0]).Plugins.Single()==selected,"scan leaves running selection untouched");
Ensure(runtime.ScanPluginDirectory().Changes.Length==0,"no repeat update on unchanged files");
var oldPlan=runtime.PlanPlugin(profiles[0],two);
runtime.CommitPlugin(profiles[0],oldPlan);
runtime.RecordPlugin(profiles[0],oldPlan,"applied","ok");
Ensure(runtime.PreviousPlugin(profiles[0],two.Name)==one,"previous image belongs to selected instance");
Reject(()=>runtime.PreviousPlugin(profiles[1],two.Name),"no cross-instance rollback");
var pinned=runtime.GetSelection(profiles[0]).Plugins.Single();
var alias=File.ReadAllBytes(drop);
File.WriteAllText(drop,"incomplete");
try { runtime.ScanPluginDirectory(); throw new Exception("invalid scan succeeded"); }
catch(Exception ex) when (ex is IOException or BadImageFormatException) { }
Ensure(runtime.GetSelection(profiles[0]).Plugins.Single()==pinned,"invalid drop keeps selection");
File.WriteAllBytes(drop,alias);
string extra=Path.Combine(ws.Library,Path.GetFileName(typeof(Workspace).Assembly.Location));
File.Copy(typeof(Workspace).Assembly.Location,extra);
Ensure(runtime.ScanPluginDirectory().Changes.Single().FileName==Path.GetFileName(extra),"new DLL indexed without installation");
Ensure(runtime.GetSelection(profiles[0]).Plugins.Length==1,"addition requires a target");
