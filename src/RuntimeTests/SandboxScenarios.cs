using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using UTSLManager;

namespace RuntimeChecks;

static class SandboxScenarios {
    static Workspace EmptyPackage(string root) {
        Json.Save(Path.Combine(root, "依赖", "layout-v3.json"), new { schema = 3 });
        return new Workspace(root);
    }

    static string Generation(string directory) =>
        Json.Decode<RuntimeManifest>(File.ReadAllText(Path.Combine(directory, "runtime-manifest.json"))).GenerationId;

    // Exercise the private policy without requiring real server binaries or a second allowlist.
    sealed record Provider(string Name, string OwnerSha256, string SupportFingerprint);
    sealed record Row(string CodeFingerprint, Provider[] Providers);
    static void CheckProviderPolicy(Evidence e) {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var type = typeof(SharedRuntime);
        var table = type.GetField("VerifiedProviderCombinations", flags)!.GetValue(null);
        var rows = Json.Decode<Row[]>(Json.Encode(table));
        var match = type.GetMethod("MatchVerifiedProviders", flags)!;
        var optional = type.GetMethod("VerifiedOptionalSupportReference", flags)!;
        object? Match(string code, params Provider[] providers) => match.Invoke(null,
            [code, JsonSerializer.Deserialize(Json.Encode(providers), match.GetParameters()[1].ParameterType)]);
        var support = new RuntimeFile("plugins/TShockAPI/lib/System.Windows.Extensions.dll", "", 0,
            "878F568D394CBBA6E52404891A24E462C2E5BCFE9F33E0F3C1F30DE8CA6D8348", "verified-copy");
        bool Allowed(object? row, RuntimeFile file, string name = "System.Drawing.Common") =>
            (bool)optional.Invoke(null, [row, file, name])!;
        e.Require("sandbox/providers-all-rows-order-independent", rows.Length > 0 && rows.All(row =>
            Allowed(Match(row.CodeFingerprint, row.Providers.Reverse().ToArray()), support)));
        var first = rows[0];
        var code = first.CodeFingerprint;
        var a = first.Providers[0];
        var b = first.Providers[1];
        var other = rows.SelectMany(row => row.Providers).First(provider => provider.Name == b.Name &&
            !rows.Any(row => row.CodeFingerprint == code && row.Providers.Contains(a) && row.Providers.Contains(provider)));
        string unknown = new('0', 64);
        e.Check("sandbox/providers-no-cross-pairing", Match(code, a, other) is null && Match(code, a) is null &&
            Match(code, a, b, other) is null && Match(code, a, a) is null);
        e.Check("sandbox/providers-exact-fingerprints", Match(unknown, a, b) is null &&
            Match(code, a with { OwnerSha256 = unknown }, b) is null &&
            Match(code, a, b with { SupportFingerprint = unknown }) is null &&
            Match(code, a with { Name = a.Name.ToLowerInvariant() }, b) is null);
        var verified = Match(code, a, b);
        e.Check("sandbox/providers-optional-reference-exact", !Allowed(null, support) &&
            !Allowed(verified, support with { Path = "plugins/other.dll" }) &&
            !Allowed(verified, support with { Sha256 = unknown }) && !Allowed(verified, support, "Other"));
    }

    public static async Task Run(Evidence e, string output, string package) {
        await e.Scenario("sandbox/provider-policy", () => {
            CheckProviderPolicy(e);
            return Task.CompletedTask;
        });
        foreach (bool dynamicProvider in new[] { false, true }) {
            await e.Scenario("sandbox/module-" + dynamicProvider, () => {
                var f = new ServerFixture(Path.Combine(output, "sandbox-module-" + dynamicProvider), package, 1);
                const string name = "SandboxModule";
                string directory = Path.Combine(f.Source(0), "plugins", name);
                string owner = Path.Combine(directory, name + ".dll");
                Directory.CreateDirectory(Path.Combine(directory, "lib"));
                // Define the attribute in a separate fixture assembly, as in the real module format.
                const string api = "SandboxFixtureApi";
                var assembly = new PersistedAssemblyBuilder(new AssemblyName(api), typeof(object).Assembly);
                string attribute = "UnifierTSL.Module." + (dynamicProvider ? "ModuleDependenciesAttribute" : "CoreModuleAttribute");
                var type = assembly.DefineDynamicModule(api).DefineType(attribute, TypeAttributes.Public | TypeAttributes.Sealed, typeof(Attribute));
                type.DefineDefaultConstructor(MethodAttributes.Public);
                type.CreateType();
                string apiPath = Path.Combine(f.Source(0), api + ".dll");
                assembly.Save(apiPath);
                var constructor = Assembly.Load(File.ReadAllBytes(apiPath)).GetType(attribute)!.GetConstructor(Type.EmptyTypes)!;
                var module = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
                module.DefineDynamicModule(name);
                module.SetCustomAttribute(new CustomAttributeBuilder(constructor, []));
                module.Save(owner);
                Json.Save(Path.Combine(directory, "dependencies.json"), new { Dependencies = new { } });
                string support = Path.Combine(directory, "lib", "fixture.json");
                File.WriteAllText(support, "{}");
                f.Select(0, f.Runtime.Import([owner]));
                f.Runtime.EnableNamedSandboxes(f.Profiles[0]);
                if (dynamicProvider) {
                    e.Check("sandbox/prepare-rejects-unknown-provider", Helpers.Rejected(() => f.Prepare(0), out string reason)
                        && reason.Contains("BLOCKED_OPEN_DYNAMIC_MODULE_DEPENDENCIES"), reason);
                } else {
                    var launch = f.Prepare(0);
                    var manifest = Json.Decode<RuntimeManifest>(File.ReadAllText(launch.ManifestPath));
                    e.Check("sandbox/private-bound-support", manifest.Files.Count(file =>
                        file.Path.StartsWith("plugins/" + name + "/") && file.Mode == "verified-copy") >= 2);
                    File.AppendAllText(owner, "changed");
                    e.Check("sandbox/recheck-bound-module-owner", Helpers.Rejected(() => f.Prepare(0), out string reason)
                        && reason.Contains("BLOCKED_FILE_SHA_OR_LENGTH") && reason.Contains(owner), reason);
                }
                return Task.CompletedTask;
            });
        }
        await e.Scenario("sandbox/legacy-previous", () => {
            var f = new ServerFixture(Path.Combine(output, "legacy-previous"), package, 1);
            var profile = f.Profiles[0];
            f.Select(0);
            var legacy = f.Prepare(0);
            var plan = f.Runtime.PlanLegacyRuntimeMigration(profile);
            f.Runtime.MigrateNamedSandboxes(profile, plan.PlanSha256);
            var current = f.Prepare(0);
            e.Check("sandbox/first-publish-retains-migrated-generation", Generation(plan.Previous) == legacy.GenerationId);
            f.Prepare(0);
            e.Check("sandbox/second-publish-retires-migrated-generation", Generation(plan.Previous) == current.GenerationId);
            return Task.CompletedTask;
        });
        foreach (string mode in new[] { "rollback", "cleanup", "occupied", "unknown", "rotate" }) {
            await e.Scenario("sandbox/" + mode, () => {
                var f = new ServerFixture(Path.Combine(output, "slots-" + mode), package, 1);
                var profile = f.Profiles[0];
                f.Select(0);
                f.Runtime.EnableNamedSandboxes(profile);
                var first = f.Prepare(0);
                var second = f.Prepare(0);
                string slots = Path.Combine(f.Workspace.Sandboxes, ".manager-slots", profile.Id);
                string index = Path.Combine(f.Workspace.Data, "runtime-slots", profile.Id + ".json");
                string previous = Path.Combine(slots, "previous"), retiring = Path.Combine(slots, "retiring");
                string intent = Path.Combine(slots, "publish-intent.json"), pending = Path.Combine(slots, "pending");
                string before = Hashes.FileSha(index);
                string original = Path.Combine(previous, profile.Executable);
                var identity = NativeFiles.Id(original);
                if (mode == "rotate") {
                    var third = f.Prepare(0);
                    var fourth = f.Prepare(0);
                    e.Check("sandbox/only-current-and-previous", Generation(fourth.Directory) == fourth.GenerationId
                        && Generation(previous) == third.GenerationId && Directory.GetFileSystemEntries(slots).SequenceEqual([previous]));
                } else if (mode == "cleanup") {
                    // A read-only private copy can be inspected and renamed, but cannot be unlinked.
                    File.SetAttributes(original, FileAttributes.ReadOnly);
                    e.Require("sandbox/cleanup-blocked", Helpers.Rejected(() => f.Prepare(0), out string reason), reason);
                    using var doc = JsonDocument.Parse(File.ReadAllText(index));
                    string current = Generation(second.Directory);
                    e.Check("sandbox/cleanup-keeps-committed-layout", current != second.GenerationId &&
                        doc.RootElement.GetProperty("Current").GetProperty("GenerationId").GetString() == current &&
                        doc.RootElement.GetProperty("Previous").GetProperty("GenerationId").GetString() == second.GenerationId &&
                        Generation(previous) == second.GenerationId && File.Exists(Path.Combine(retiring, profile.Executable)));
                    string report = Path.Combine(f.Workspace.Data, "runtime-failures", profile.Id, "prepare-failed.json");
                    e.Check("sandbox/cleanup-diagnostic", File.Exists(intent) && reason.Contains("BLOCKED_SANDBOX_AFTER_COMMIT")
                        && File.ReadAllText(report).Contains("BLOCKED_SANDBOX_AFTER_COMMIT"));
                } else {
                    string sentinel = Path.Combine(mode == "occupied" ? Directory.CreateDirectory(retiring).FullName : previous, "unknown.txt");
                    if (mode == "rollback") {
                        // Deny atomic replacement only. The index remains readable through preflight.
                        using var held = File.Open(index, FileMode.Open, FileAccess.Read, FileShare.Read);
                        e.Require("sandbox/index-replacement-blocked", Helpers.Rejected(() => f.Prepare(0), out string reason), reason);
                        e.Check("sandbox/rollback-evidence", File.Exists(intent) && File.Exists(Path.Combine(pending, "prepare-failed.json"))
                            && !Directory.Exists(retiring));
                    } else {
                        File.WriteAllText(sentinel, "keep");
                        e.Check("sandbox/" + mode + "-preserved", Helpers.Rejected(() => f.Prepare(0), out _)
                            && File.ReadAllText(sentinel) == "keep" && !Directory.Exists(pending));
                    }
                    e.Check("sandbox/" + mode + "-both-generations-intact", Hashes.FileSha(index) == before &&
                        Generation(second.Directory) == second.GenerationId && File.Exists(original) &&
                        NativeFiles.Id(original).SameFile(identity) && Generation(previous) == first.GenerationId);
                }
                if (mode is "rollback" or "cleanup")
                    e.Check("sandbox/" + mode + "-blocks-retry", Helpers.Rejected(() => f.Prepare(0), out string retry)
                        && retry.Contains("BLOCKED_SANDBOX_TRANSACTION_PRESERVED"), retry);
                e.Check("sandbox/" + mode + "-persistent-data", File.ReadAllText(Path.Combine(f.Source(0), "Data", "fixture-A.txt")) == "0");
                return Task.CompletedTask;
            });
        }
        await e.Scenario("sandbox/grouped", () => {
            string root = Path.Combine(output, "grouped-migration");
            EmptyPackage(root);
            var f = new ServerFixture(root, package);
            var p = f.Profiles[0];
            f.Select(0);
            string legacyCore = Directory.CreateDirectory(Path.Combine(f.Source(0), "Core")).FullName;
            var launch = f.Prepare(0);
            string home = f.Workspace.RuntimeRoot(p);
            string data = Path.Combine(home, "服数据");
            string current = Path.Combine(home, "运行环境");
            bool Grouped() => Directory.GetFileSystemEntries(home).Length == 2 &&
                Helpers.SamePath(new DirectoryInfo(data).LinkTarget!, f.Source(0)) &&
                Generation(current) == launch.GenerationId;
            e.Require("grouped/two-entries", Grouped() && Helpers.SamePath(current, launch.Directory));
            // Reproduce a 0.3.2 flat sandbox without copying hardlinks or traversing junctions.
            Directory.Delete(data, false);
            string temporary = Path.Combine(root, "flat");
            Directory.Move(current, temporary);
            Directory.Delete(home, false);
            Directory.Move(temporary, home);
            string extra = Path.Combine(home, "unknown.txt");
            File.WriteAllText(extra, "preserve");
            e.Require("grouped/reject-dirty-flat", Helpers.Rejected(() => f.Prepare(0), out _) && File.ReadAllText(extra) == "preserve");
            File.Delete(extra);
            e.Require("grouped/migrate-reuse", f.Prepare(0).GenerationId == launch.GenerationId && Grouped());
            File.WriteAllText(Path.Combine(data, "Data", "via-link.txt"), "sentinel");
            e.Require("grouped/persistent-link", File.ReadAllText(Path.Combine(f.Source(0), "Data", "via-link.txt")) == "sentinel"
                && !File.Exists(Path.Combine(f.Source(1), "Data", "via-link.txt")));
            string previous = Path.Combine(f.Workspace.Sandboxes, ".manager-slots", p.Id, "previous");
            File.AppendAllText(Path.Combine(f.Source(0), "FixtureServer.exe"), "change");
            var next = f.Prepare(0);
            e.Require("grouped/rotate-binary-only", next.GenerationId != launch.GenerationId &&
                Generation(previous) == launch.GenerationId && !Directory.Exists(Path.Combine(previous, "服数据")) &&
                File.ReadAllText(Path.Combine(data, "Data", "via-link.txt")) == "sentinel");
            Directory.Delete(legacyCore, false);
            File.WriteAllText(legacyCore, "preserve");
            e.Require("grouped/reject-file-in-place-of-core", Helpers.Rejected(() => f.Prepare(0), out _) &&
                File.ReadAllText(legacyCore) == "preserve");
            File.Delete(legacyCore);
            var fallback = Directory.CreateDirectory(Path.Combine(f.Workspace.Data, "persistent", p.Id, "Core")).FullName;
            e.Require("grouped/reject-ambiguous-core", Helpers.Rejected(() => f.Prepare(0), out _) &&
                !Directory.Exists(legacyCore));
            Directory.Delete(fallback, false);
            e.Require("grouped/restore-missing-core", f.Prepare(0).GenerationId == next.GenerationId &&
                Directory.Exists(legacyCore) && !Directory.Exists(fallback) && Generation(previous) == launch.GenerationId);
            File.WriteAllText(Path.Combine(legacyCore, "keep.txt"), "original");
            e.Require("grouped/reuse-restored-core", f.Prepare(0).GenerationId == next.GenerationId &&
                File.ReadAllText(Path.Combine(current, "Core", "keep.txt")) == "original");
            Directory.Delete(data, false);
            Directory.CreateDirectory(data);
            e.Require("grouped/reject-detached-data", Helpers.Rejected(() => f.Prepare(0), out _) &&
                Generation(current) == next.GenerationId && Generation(previous) == launch.GenerationId);
            return Task.CompletedTask;
        });
        await e.Scenario("sandbox/reuse", () => {
            string root = Path.Combine(output, "reuse-diagnostic");
            EmptyPackage(root);
            var f = new ServerFixture(root, package, 1);
            var profile = f.Profiles[0];
            f.Select(0);
            var launch = f.Prepare(0);
            string failures = Path.Combine(f.Workspace.Data, "runtime-failures", profile.Id);
            string diagnostic = Path.Combine(failures, "prepare-failed.json");
            string? last = null;
            for (int i = 0; i < 3; i++) {
                string input = Path.Combine(f.Source(0), $"unknown-{i}.txt");
                File.WriteAllText(input, "unexpected");
                e.Require("sandbox/reuse-failure-" + i, Helpers.Rejected(() => f.Prepare(0), out string reason)
                    && reason.Contains(Path.GetFileName(input)), reason);
                e.Require("sandbox/single-diagnostic-" + i, Directory.GetFileSystemEntries(failures).SequenceEqual([diagnostic]));
                using var doc = JsonDocument.Parse(File.ReadAllText(diagnostic));
                string? generation = doc.RootElement.GetProperty("generation").GetString();
                e.Check("sandbox/latest-diagnostic-" + i, generation != last &&
                    doc.RootElement.GetProperty("error").GetString()!.Contains(Path.GetFileName(input)));
                last = generation;
                File.Delete(input);
            }
            e.Check("sandbox/reuse-after-failure", f.Prepare(0).GenerationId == launch.GenerationId);
            byte[] executable = File.ReadAllBytes(launch.Executable);
            File.WriteAllBytes(launch.Executable, new byte[executable.Length]);
            e.Check("sandbox/reuse-rechecks-same-size-sha", Helpers.Rejected(() => f.Prepare(0), out string sha)
                && sha.Contains("BLOCKED_SANDBOX_FILE_SHA_OR_LENGTH"), sha);
            File.WriteAllBytes(launch.Executable, executable);
            string owner = Path.Combine(launch.Directory, ".manager-sandbox.json");
            string metadata = File.ReadAllText(owner);
            File.WriteAllText(owner, metadata.Replace(launch.GenerationId, Guid.NewGuid().ToString("N")));
            e.Check("sandbox/reuse-rechecks-owner", Helpers.Rejected(() => f.Prepare(0), out string mismatch)
                && mismatch.Contains("BLOCKED_SANDBOX_OWNER_MISMATCH"), mismatch);
            File.WriteAllText(owner, metadata);
            File.WriteAllText(Path.Combine(f.Source(0), "unknown.txt"), "bad");
            string pending = Path.Combine(failures, "prepare-failed.pending.json");
            string latest = Hashes.FileSha(diagnostic);
            File.WriteAllText(pending, "incomplete");
            e.Check("sandbox/no-overwrite-interrupted-diagnostic", Helpers.Rejected(() => f.Prepare(0), out _)
                && File.ReadAllText(pending) == "incomplete" && Hashes.FileSha(diagnostic) == latest);
            File.Delete(pending);
            File.WriteAllText(diagnostic, File.ReadAllText(diagnostic).Replace(profile.Id, "other-profile"));
            string foreign = Hashes.FileSha(diagnostic);
            e.Check("sandbox/no-overwrite-foreign-diagnostic", Helpers.Rejected(() => f.Prepare(0), out string foreignReason)
                && foreignReason.Contains("BLOCKED_FAILED_RUNTIME_PROFILE") && Hashes.FileSha(diagnostic) == foreign, foreignReason);
            File.WriteAllText(diagnostic, "unknown");
            e.Check("sandbox/no-overwrite-unknown-diagnostic", Helpers.Rejected(() => f.Prepare(0), out string failure)
                && failure.Contains("unknown.txt") && File.ReadAllText(diagnostic) == "unknown", failure);
            return Task.CompletedTask;
        });
        await e.Scenario("sandbox/migration-preflight", () => {
            string root = Path.Combine(output, "compact-migration");
            Directory.CreateDirectory(Path.Combine(root, "依赖"));
            var f = new ServerFixture(root, package, 1);
            File.WriteAllText(Path.Combine(f.Workspace.Library, "source.txt"), "must not be copied");
            foreach (string path in new[] { "Core/Engines", "Core/.store", "Library", "Library/Plugins" }) {
                var target = EmptyPackage(Path.Combine(output, "dirty-" + path.Replace('/', '-')));
                string file = Path.Combine(Directory.CreateDirectory(Path.Combine(target.Dependencies, path)).FullName, "keep.txt");
                File.WriteAllText(file, "unknown");
                e.Check("sandbox/migration-refuses-" + path, Helpers.Rejected(() => f.Runtime.CopyStoppedTo(target), out _)
                    && !File.Exists(Path.Combine(target.Data, "servers.json")) && !Directory.Exists(target.ServerDirectory(f.Profiles[0]))
                    && !Directory.EnumerateFileSystemEntries(target.Library).Any() && File.ReadAllText(file) == "unknown");
            }
            var empty = EmptyPackage(Path.Combine(output, "empty-target"));
            Directory.CreateDirectory(Path.Combine(empty.Dependencies, "Core/Engines"));
            Directory.CreateDirectory(Path.Combine(empty.Dependencies, "Library"));
            f.Runtime.CopyStoppedTo(empty);
            e.Check("sandbox/migration-accepts-empty-skeleton", empty.Load().Single().Id == f.Profiles[0].Id
                && File.Exists(Path.Combine(empty.Library, "source.txt")));
            return Task.CompletedTask;
        });
    }
}
