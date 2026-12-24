using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Reflection;
using System.Reflection.Emit;
using UTSLManager;

static class LauncherCompatibilityTests {
    const string English = """{"launcher":{"listenPort":2081,"joinServer":"first","autoStartServers":[{"name":"城","worldName":"城图"}]}}""";
    static void Require(bool condition, string label) {
        if (!condition) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    public static void Run() {
        string home = Directory.CreateTempSubdirectory("manager-preflight-").FullName;
        Json.Save(Path.Combine(home, "依赖/layout-v3.json"), new { schema = 3 });
        var ws = new Workspace(home);
        var profile = new ServerProfile { Id = "demo1", Name = "旧版", Folder = "1.Demo", Ports = [2081] };
        ws.Save([profile]);
        string server = ws.ServerDirectory(profile);
        string config = Path.Combine(server, "config", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        File.WriteAllText(config, English);
        File.WriteAllText(Path.Combine(server, profile.Executable), "legacy fixture");
        var old = new EngineLibrary(ws).Import(profile);
        var runtime = new SharedRuntime(ws);
        runtime.SaveSelection(profile, new(true, [], old.Revision));
        Request Edit(string value) => new("save-launcher", profile.Id, value,
            Files: [Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(File.ReadAllText(config))))]);
        LauncherSettings.Save(ws, profile, Edit(English.Replace("2081", "2082")));
        using var saved = JsonDocument.Parse(File.ReadAllText(config));
        Require(saved.RootElement.TryGetProperty("launcher", out var launcher) &&
            launcher.GetProperty("listenPort").GetInt32() == 2082 &&
            launcher.GetProperty("autoStartServers").GetArrayLength() == 1 &&
            launcher.GetProperty("joinServer").GetString() == "first", "old engine reads port and world after quick save");
        void Blocked(Action action, string label) {
            string selected = Path.Combine(ws.Data, "runtime-selections", profile.Id + ".json");
            string[] paths = [config, selected, Path.Combine(ws.Data, "servers.json")];
            var hashes = paths.Select(Hashes.FileSha).ToArray();
            try { action(); }
            catch (IOException e) when (e.Message.Contains("BLOCKED_ENGINE_CONFIG")) {
                Require(paths.Select(Hashes.FileSha).SequenceEqual(hashes), label);
                return;
            }
            throw new Exception("unexpected acceptance: " + label);
        }
        string chinese = LauncherSettings.Encode(English);
        Blocked(() => LauncherSettings.Save(ws, profile, Edit(chinese), true), "reject Chinese advanced input before any write");
        File.WriteAllText(config, chinese);
        Blocked(() => LauncherSettings.Save(ws, profile, Edit(English)), "quick settings never silently rewrite incompatible source");
        Blocked(() => runtime.SaveSelection(profile, new(true, [], old.Revision)), "reject old selection for Chinese launcher");
        Blocked(() => runtime.SaveSelection(profile, new(false, [])), "disabling sandbox also checks the original engine");
        Blocked(() => runtime.Prepare(profile), "startup rechecks config replaced after selection");
        File.WriteAllText(config, English.Replace("first", "首个世界"));
        Blocked(() => runtime.Prepare(profile), "Chinese join mode alone requires a compatible engine");
        File.WriteAllText(config, English.Replace("worldName", "地图文件名"));
        Blocked(() => runtime.Prepare(profile), "Chinese world field alone requires a compatible engine");
        File.WriteAllText(config, English);
        runtime.SaveSelection(profile, new(false, []));
        Require(runtime.Prepare(profile).Directory == server, "paired original rollback remains usable");
        string ssc = Path.Combine(Directory.CreateDirectory(Path.Combine(server, "config/TShockAPI")).FullName, "sscconfig.json");
        string policy = Path.Combine(Directory.CreateDirectory(Path.Combine(server, "config/PigeonCityPolicy")).FullName, "policy.json");
        File.WriteAllText(ssc, """{"Enabled":true,"StartingInventory":[{"物品编号":8}]}""");
        Blocked(() => runtime.Prepare(profile), "original engine cannot load translated SSC item fields");
        File.WriteAllText(ssc, """{"Enabled":true,"StartingInventory":[{"netID":8}]}""");
        File.WriteAllText(policy, """{"限制交互":true}""");
        Blocked(() => LauncherSettings.Save(ws,profile,Edit(English)), "policy mismatch blocks launcher save on legacy engine");
        var translatedPolicy = runtime.CreateStorageBackup(ws.Load().Single());
        File.WriteAllText(policy, """{"RestrictInteractions":true}""");
        Blocked(() => runtime.PreviewStorageRestore(ws.Load().Single(),translatedPolicy.Id), "old engine refuses translated policy from backup");
        File.WriteAllText(config, English, new UTF8Encoding(true));
        var bom = runtime.CreateStorageBackup(ws.Load().Single());
        File.WriteAllText(config, English);
        var bomPlan = runtime.PreviewStorageRestore(ws.Load().Single(),bom.Id);
        runtime.RestoreStorageBackup(ws.Load().Single(),bom.Id,bomPlan.PlanSha256);
        Require(File.ReadAllBytes(config).AsSpan().StartsWith(Encoding.UTF8.Preamble) && File.ReadAllText(config)==English,
            "legacy UTF8 BOM backup restores byte for byte");
        File.Delete(ssc);
        File.Delete(policy);

        // Synthetic metadata, never loaded into a host. Two engines have the same version.
        string enginePath = Path.Combine(server, "lib", "UnifierTSL.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(enginePath)!);
        var legacy = new PersistedAssemblyBuilder(new AssemblyName("UnifierTSL"), typeof(object).Assembly);
        legacy.DefineDynamicModule("UnifierTSL").DefineType("UnifierTSL.LauncherConfigStore").CreateType();
        legacy.Save(enginePath);
        var rollback = new EngineLibrary(ws).Import(profile);
        var archive = new Workspace(Directory.CreateTempSubdirectory("manager-legacy-").FullName);
        archive.Save([profile]);
        var legacyRoot = Path.Combine(archive.Dependencies, "Core", ".store", rollback.Revision);
        Directory.CreateDirectory(Path.Combine(legacyRoot, "lib"));
        foreach (var relative in new[] { profile.Executable, "lib/UnifierTSL.dll", "engine-manifest.json" })
            File.Copy(Path.Combine(rollback.Directory, relative), Path.Combine(legacyRoot, relative));
        var archivedConfig = Path.Combine(archive.ServerDirectory(profile), "config", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(archivedConfig)!);
        File.WriteAllText(archivedConfig, English);
        var archivedRuntime = new SharedRuntime(archive);
        archivedRuntime.SaveSelection(profile,new(true,[],rollback.Revision));
        var restored = archivedRuntime.Prepare(profile);
        Require(File.Exists(restored.Executable) && File.ReadAllText(archivedConfig)==English,
            "original .store rollback layout remains launchable without converting the config");
        (EngineArtifact Engine, Type Helper) BuildEngine(Type? thirdArgument) {
            var current = new PersistedAssemblyBuilder(new AssemblyName("UnifierTSL"), typeof(object).Assembly);
            var module = current.DefineDynamicModule("UnifierTSL");
            module.DefineType("UnifierTSL.LauncherConfigStore").CreateType();
            var converter = module.DefineType("UnifierTSL.Plugins.ChineseJson", TypeAttributes.Public);
            void Method(string name, params Type[] parameters) {
                var method = converter.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, typeof(string), parameters);
                var il = method.GetILGenerator();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ret);
            }
            Method("Read", typeof(string), typeof(string));
            Method("Write", typeof(string), typeof(string));
            if (thirdArgument != null) Method("FieldName", typeof(string), typeof(string), thirdArgument);
            var type = converter.CreateType()!;
            current.Save(enginePath);
            return (new EngineLibrary(ws).Import(profile), type);
        }
        var (modern, helper) = BuildEngine(null);
        var (wrongSignature, _) = BuildEngine(typeof(int));
        var (updated, updatedHelper) = BuildEngine(typeof(bool));
        var bag = new PersistedAssemblyBuilder(new AssemblyName("ProgressBag"), typeof(object).Assembly);
        var bagType = bag.DefineDynamicModule("ProgressBag").DefineType("ProgressBag.Config", TypeAttributes.Public);
        var label = bagType.DefineMethod("Label", MethodAttributes.Public | MethodAttributes.Static, typeof(string), [typeof(string)]);
        var body = label.GetILGenerator();
        body.Emit(OpCodes.Ldstr, "progressbag");
        body.Emit(OpCodes.Ldarg_0);
        body.Emit(OpCodes.Ldc_I4_1);
        body.Emit(OpCodes.Call, updatedHelper.GetMethod("FieldName")!);
        body.Emit(OpCodes.Ret);
        bagType.CreateType();
        string bagPath = Path.Combine(home, "ProgressBag.dll");
        bag.Save(bagPath);
        var progressBag = runtime.Import([bagPath]).Single();
        runtime.SaveSelection(profile, new(true, [progressBag], updated.Revision));
        Require(runtime.GetSelection(profile).Plugins.Single()==progressBag, "matching FieldName(string,string,bool) accepted");
        Blocked(() => runtime.SaveSelection(profile, new(true, [progressBag], modern.Revision)), "r174 Read/Write cannot run r175 ProgressBag");
        Blocked(() => runtime.SaveSelection(profile, new(true, [progressBag], wrongSignature.Revision)), "wrong FieldName overload cannot satisfy ProgressBag");
        // A copied selection predating preflight must not bypass it during a later save or launch.
        Json.Save(Path.Combine(ws.Data, "runtime-selections", profile.Id + ".json"),
            new RuntimeSelection(true, [progressBag], modern.Revision));
        Blocked(() => runtime.Prepare(profile), "restored incompatible ProgressBag pin blocks startup");
        Blocked(() => LauncherSettings.Save(ws, profile, Edit(English)), "restored incompatible ProgressBag pin blocks config writes");
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Menu"), typeof(object).Assembly);
        var entry = assembly.DefineDynamicModule("Menu").DefineType("Menu.Entry", TypeAttributes.Public);
        entry.DefineField("Requires", helper, FieldAttributes.Public);
        entry.CreateType();
        string dll = Path.Combine(home, "Menu.dll");
        assembly.Save(dll);
        var menu = runtime.Import([dll]).Single();
        runtime.SaveSelection(profile, new(true, [menu], modern.Revision));
        Blocked(() => runtime.PlanPlugin(profile, progressBag), "r174 refuses live ProgressBag requiring FieldName");
        foreach (var keys in new[] { "\"ListenPort\":2081,\"监听端口\":2082", "\"监听端口\":2082,\"ListenPort\":2081" })
            Blocked(() => LauncherSettings.Save(ws, profile, Edit(English.Replace("\"listenPort\":2081", keys)), true),
                "duplicate aliases do not depend on key order " + keys);
        LauncherSettings.Save(ws, profile, Edit(English), true);
        using var localized = JsonDocument.Parse(LauncherSettings.Decode(File.ReadAllText(config)));
        Require(File.ReadAllText(config).Contains("启动设置") && localized.RootElement
                .GetProperty("launcher").GetProperty("listenPort").GetInt32() == 2081, "localized engine round-trip");
        var registered=ws.Load().Single();
        var backup=runtime.CreateStorageBackup(registered);
        Blocked(() => runtime.SaveSelection(profile, new(true, [], rollback.Revision)), "rollback checks selected engine instead of source");
        File.WriteAllText(config, English);
        var preview=runtime.PreviewStorageRestore(registered,backup.Id);
        Blocked(() => runtime.SaveSelection(profile, new(true, [menu], rollback.Revision)), "English config cannot make incompatible plugin loadable");
        runtime.SaveSelection(profile, new(true, [], rollback.Revision));
        Require(runtime.GetSelection(profile).EngineRevision == rollback.Revision, "compatible old engine and old plugins accepted");
        Blocked(() => runtime.PlanPlugin(profile, menu), "online or staged plugin preflight checks selected engine");
        Blocked(() => runtime.PreviewStorageRestore(registered,backup.Id), "preview checks the backed-up launcher, not the current launcher");
        Blocked(() => runtime.RestoreStorageBackup(registered,backup.Id,preview.PlanSha256), "restore rechecks switched engine before touching config");
        var original=runtime.CreateStorageBackup(registered);
        File.WriteAllText(config,chinese);
        var restore=runtime.PreviewStorageRestore(registered,original.Id);
        runtime.RestoreStorageBackup(registered,original.Id,restore.PlanSha256);
        Require(File.ReadAllText(config)==English, "paired English backup repairs a mismatched live config unchanged");
        string caseVariant=English.Replace("listenPort","ListenPort").Replace("first","FIRST");
        File.WriteAllText(config,caseVariant);
        runtime.SaveSelection(profile,new(true,[],rollback.Revision));
        Require(runtime.GetSelection(profile).EngineRevision==rollback.Revision,"old English casing is compatible");
        LauncherSettings.Save(ws,profile,Edit(caseVariant.Replace("2081","2083")),true);
        using var edited = JsonDocument.Parse(File.ReadAllText(config));
        var originalLauncher = edited.RootElement.GetProperty("launcher");
        Require(originalLauncher.GetProperty("listenPort").GetInt32()==2083 &&
            originalLauncher.GetProperty("autoStartServers")[0].GetProperty("worldName").GetString()=="城图",
            "legacy advanced edit keeps English launcher keys, port and world");
        File.WriteAllText(config,English);
        Blocked(() => LauncherSettings.Save(ws,profile,Edit(English.Replace("2081", "2081,\"监听端口\":2082")),true),
            "duplicate English and Chinese port keys rejected");

        // Unknown dynamic providers have never been valid for this engine. Reject before replacing the pin.
        var api = new PersistedAssemblyBuilder(new AssemblyName("FixtureModuleApi"),typeof(object).Assembly);
        var attribute = api.DefineDynamicModule("FixtureModuleApi").DefineType("UnifierTSL.Module.ModuleDependenciesAttribute",
            TypeAttributes.Public | TypeAttributes.Sealed, typeof(Attribute));
        attribute.DefineDefaultConstructor(MethodAttributes.Public);
        var constructor=attribute.CreateType()!.GetConstructor(Type.EmptyTypes)!;
        var owner = new PersistedAssemblyBuilder(new AssemblyName("FixtureModule"),typeof(object).Assembly);
        owner.DefineDynamicModule("FixtureModule");
        owner.SetCustomAttribute(new CustomAttributeBuilder(constructor,[]));
        string folder=Directory.CreateDirectory(Path.Combine(home,"FixtureModule")).FullName;
        string file=Path.Combine(folder,"FixtureModule.dll");
        owner.Save(file);
        Json.Save(Path.Combine(folder,"dependencies.json"),new { Dependencies=new {} });
        var unknown=runtime.Import([file]).Single();
        try {
            runtime.SaveSelection(profile,new(true,[unknown],rollback.Revision));
            throw new Exception("unknown provider replaced the original pin");
        } catch (IOException e) when(e.Message.Contains("BLOCKED_OPEN_DYNAMIC_MODULE_DEPENDENCIES")) {
            Require(runtime.GetSelection(profile).Plugins.Length==0,"unknown dynamic provider cannot replace previous pin");
        }
    }
}
