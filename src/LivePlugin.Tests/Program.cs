using UTSLManager;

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
runtime.CommitPlugin(profiles[0],runtime.PlanPlugin(profiles[0],one));
Ensure(runtime.GetSelection(profiles[0]).Plugins.Single()==one,"restore archived version");
