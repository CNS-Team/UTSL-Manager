using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UTSLManager;

public sealed partial class SharedRuntime {
    // The converter API uses only CLI primitives. Their signature blobs contain no
    // assembly-local type tokens, so compare the actual call shape, including return type.
    readonly record struct ConverterMethod(string Name, string Signature) {
        public static ConverterMethod Read(MetadataReader metadata, StringHandle name, BlobHandle signature) =>
            new(metadata.GetString(name), Convert.ToHexString(metadata.GetBlobBytes(signature)));
    }

    static ConverterMethod[]? ConverterReferences(MetadataReader reader) {
        var types = reader.TypeReferences.Where(handle => {
            var type = reader.GetTypeReference(handle);
            return reader.StringComparer.Equals(type.Name, "ChineseJson") &&
                reader.StringComparer.Equals(type.Namespace, "UnifierTSL.Plugins") &&
                type.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                reader.StringComparer.Equals(reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope).Name, "UnifierTSL");
        }).ToHashSet();
        if (types.Count == 0) return null;
        return reader.MemberReferences.Select(reader.GetMemberReference)
            .Where(member => member.Parent.Kind == HandleKind.TypeReference && types.Contains((TypeReferenceHandle)member.Parent))
            .Select(member => ConverterMethod.Read(reader, member.Name, member.Signature)).ToArray();
    }

    // Releases with different method sets share a version number. Inspect the selected
    // image without loading it or relying on the manager's own linked converter.
    static bool ReadsChinese(string path, PreparedPlugin[] plugins) {
        using var file = File.OpenRead(path);
        using var pe = new PEReader(file);
        if (!pe.HasMetadata) return false;
        var metadata = pe.GetMetadataReader();
        if (!metadata.IsAssembly || !metadata.StringComparer.Equals(metadata.GetAssemblyDefinition().Name, "UnifierTSL")) return false;
        foreach (var handle in metadata.TypeDefinitions) {
            var type = metadata.GetTypeDefinition(handle);
            if (!metadata.StringComparer.Equals(type.Namespace, "UnifierTSL.Plugins") ||
                !metadata.StringComparer.Equals(type.Name, "ChineseJson") ||
                (type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
            var exports = type.GetMethods().Select(metadata.GetMethodDefinition)
                .Where(method => (method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) ==
                    (MethodAttributes.Public | MethodAttributes.Static))
                .Select(method => ConverterMethod.Read(metadata, method.Name, method.Signature)).ToHashSet();
            foreach (var plugin in plugins)
                foreach (var call in plugin.Metadata.ConverterCalls ?? [])
                    if (!exports.Contains(call))
                        throw new IOException($"BLOCKED_ENGINE_CONFIG: {plugin.Artifact.Name} 需要当前引擎缺少的 ChineseJson.{call.Name} 方法签名。请恢复配套插件或引擎。");
            // ECMA-335: static, two arguments, string return and two string parameters.
            const string conversion = "00020E0E0E";
            return exports.Contains(new("Read", conversion)) && exports.Contains(new("Write", conversion));
        }
        return false;
    }

    static readonly string[] EngineAssemblies = ["lib/UnifierTSL.dll", "UnifierTSL.dll", "Core/bin/UnifierTSL.dll", "Core/app/UnifierTSL.dll"];

    bool LocalizedEngine(ServerProfile profile, SelectionDocument selection, PreparedPlugin[] plugins, bool checkProviders,
        (EngineArtifact Engine, EngineManifest Manifest)? verified) {
        if (selection.Enabled && selection.EngineRevision is { } revision) {
            var (engine, manifest) = verified ?? new EngineLibrary(workspace).ReadManifest(revision);
            if (!manifest.Executable.Equals(profile.Executable, StringComparison.OrdinalIgnoreCase))
                throw new IOException("BLOCKED_ENGINE_EXECUTABLE_MISMATCH: " + manifest.Executable);
            if (checkProviders && plugins.Any(p => p.Metadata.DynamicDependencies)) {
                // Use the same full manifest, owner and private support tuple as Prepare.
                // No additional directory discovery or independent fingerprint allowlist.
                var code = manifest.Files.Select(f => new CodeFile(f.Path, Path.Combine(engine.Directory, f.Path),
                    f.Bytes, f.Sha256, true)).ToList();
                ValidateDynamicProviders(plugins, selection, code);
            }
            var images = manifest.Files.Where(f => EngineAssemblies.Contains(f.Path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase)).ToArray();
            return images.Length != 0 && images.All(f => {
                string file = Workspace.Under(engine.Directory, f.Path);
                if (verified == null) Verify(file, f.Bytes, f.Sha256);
                return ReadsChinese(file, plugins);
            });
        }
        var source = workspace.ServerDirectory(profile);
        var paths = EngineAssemblies.Select(p => Workspace.Under(source, p)).Where(File.Exists).ToArray();
        return paths.Length != 0 && paths.All(path => ReadsChinese(path, selection.Enabled ? plugins : []));
    }

    // These are the fixed config locations read by the launcher and the engine's
    // FromConfig<T> formatters. Do not discover plugin folders or inspect player data.
    static readonly (string Path, string Schema, string? Owner)[] EngineConfigs = [
        ("config/config.json", "launcher", null),
        ("config/TShockAPI/sscconfig.json", "ssc", "TShockAPI"),
        ("config/PigeonCityPolicy/policy.json", "policy", "PigeonCityPolicy")
    ];

    static void CheckFormat(string raw, bool localized, string schema, string path) {
        try {
            if (!localized && schema == "ssc") {
                // Legacy SSC uses Newtonsoft. Normalize only for the in-memory comparison.
                raw = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions {
                    AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, AllowDuplicateProperties = false
                })?.ToJsonString() ?? throw new JsonException("SSC 配置为空。");
            }
            var decoded = UnifierTSL.Plugins.ChineseJson.Read(schema, raw);
            if (localized) return;
            // A localized enum or nested field is just as incompatible as a translated root.
            // The legacy loader matches English property names without regard to case.
            if (!string.Equals(JsonNode.Parse(raw)!.ToJsonString(Json.Options),
                JsonNode.Parse(decoded)!.ToJsonString(Json.Options), StringComparison.OrdinalIgnoreCase))
                throw new IOException($"BLOCKED_ENGINE_CONFIG: 该引擎不支持 {path} 中的中文配置。请恢复配套英文配置或选择支持中文的引擎。");
        } catch (JsonException e) {
            throw new IOException($"BLOCKED_ENGINE_CONFIG: {path} 配置无效。请检查字段冲突和格式。" + e.Message, e);
        }
    }

    bool CheckCompatibility(ServerProfile profile, SelectionDocument selection, PreparedPlugin[] plugins,
        string? original = null, string? incoming = null, bool checkProviders = true, string? backup = null,
        (EngineArtifact Engine, EngineManifest Manifest)? verified = null) {
        string root = backup ?? workspace.ServerDirectory(profile);
        bool localized = LocalizedEngine(profile, selection, plugins, checkProviders, verified);
        foreach (var (path, schema, owner) in EngineConfigs) {
            if (owner != null && selection.Enabled && !plugins.Any(p => p.Artifact.Name.Equals(owner, StringComparison.OrdinalIgnoreCase))) continue;
            if (owner == null && original != null) CheckFormat(original, localized, schema, path);
            else {
                var file = Workspace.Under(root, path);
                if (File.Exists(file)) CheckFormat(backup == null ? File.ReadAllText(file) : StorageText(file).TrimStart('\uFEFF'), localized, schema, path);
            }
            if (owner == null && incoming != null) CheckFormat(incoming, localized, schema, path);
        }
        if (!localized && selection.Enabled && plugins.FirstOrDefault(p => p.Metadata.ConverterCalls != null) is { } incompatible)
            throw new IOException("BLOCKED_ENGINE_CONFIG: " + incompatible.Artifact.Name +
                " 需要支持中文配置的引擎。请恢复配套插件选版。");
        return localized;
    }

    internal bool CheckLauncherEdit(ServerProfile profile, string original, string incoming) {
        lock (Gate) {
            var selection = ReadSelection(profile);
            return CheckCompatibility(profile, selection, selection.Enabled ? PlanPlugins(selection.Plugins) : [], original, incoming);
        }
    }
}
