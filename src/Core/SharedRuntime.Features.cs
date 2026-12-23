using UnifierTSL.Packaging;

namespace UTSLManager;

public sealed partial class SharedRuntime {
    const string SingleFileCustomPlayer = "014EFC630504E7B5CB62014CC53B8A393DF7392E48D3F06811C578618316D486";
    const string CustomSupport = "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79";

    // Only a verified, byte-identical CustomPlayer core can reuse its private
    // dependencies. Selections, records and support owners keep full DLL hashes.
    static string ProviderCore(PreparedPlugin plugin) {
        if (plugin.Metadata.Name == "CustomPlayer" && plugin.Artifact.Bytes <= 67108864 &&
            FeaturePackage.Read(File.ReadAllBytes(plugin.Source))?.CoreHash == SingleFileCustomPlayer)
            return SingleFileCustomPlayer;
        return plugin.Artifact.Sha256;
    }

    SupportFile[]? InheritSupport(SelectionDocument selection, PluginArtifact? previous, PreparedPlugin next) {
        if (previous?.Name != "CustomPlayer" || next.Metadata.Name != previous.Name ||
            !next.Metadata.DynamicDependencies || next.Metadata.Directory != previous.Name ||
            ProviderCore(next) != SingleFileCustomPlayer ||
            FeaturePackage.Read(File.ReadAllBytes(ResolvePlugin(previous)))?.CoreHash != SingleFileCustomPlayer)
            return null;
        var support = selection.Support ?? [];
        var files = support.Where(f => f.Module == previous.Name).ToArray();
        if (files.Any(f => f.OwnerSha256 != previous.Sha256) ||
            PayloadFingerprint(files.Select(f => (f.Path, f.Bytes, f.Sha256))) != CustomSupport)
            throw new IOException("CustomPlayer 私有依赖与已验证版本不符，拒绝在线交接。");
        foreach (var file in files) Verify(SupportObject(file), file.Bytes, file.Sha256);
        var expected = files.Select(f => f with { OwnerSha256 = next.Artifact.Sha256, Source = null }).ToArray();
        var path = BindingPath(next.Artifact.Sha256);
        if (File.Exists(path)) {
            var binding = Json.Decode<SupportBinding>(File.ReadAllText(path));
            if (binding.OwnerSha256 != next.Artifact.Sha256 || binding.Module != previous.Name ||
                !expected.SequenceEqual(binding.Files))
                throw new IOException("CustomPlayer 候选版本已绑定不同的私有依赖。");
        }
        return expected;
    }

    static void RequireCurrentFormat(PluginArtifact artifact) {
        if (FeaturePackage.Retired(artifact.Name))
            throw new IOException("已停用旧独立功能，请使用 " + artifact.Name[..^5] + ".dll");
    }

    // Run during migration after changing all startup selections. Reconcile
    // first verifies each archived DLL before removing a visible alias.
    public int ArchiveRetiredFeatures() {
        lock (Gate) {
            using var lease = LockPluginLibrary();
            if (File.Exists(LibraryPending) || File.Exists(LibraryImportPending))
                throw new IOException("请先完成插件库事务。");
            if (workspace.Load().SelectMany(p => ReadSelection(p).Plugins).Any(a => FeaturePackage.Retired(a.Name)))
                throw new IOException("仍有服务器选用旧独立模块。");
            ValidateManagedAliases();
            var old = Catalog().Where(a => FeaturePackage.Retired(a.Name)).ToArray();
            if (old.Length == 0) return 0;
            var current = ReadLibraryDocument(LibraryIndex).Current;
            Reconcile(current.Where(a => !FeaturePackage.Retired(a.Name)).ToArray());
            Json.Save(LibraryRejected, RejectedLibraryKeys().Concat(old.Select(PluginKey)).Distinct().ToArray());
            return old.Length;
        }
    }
}
