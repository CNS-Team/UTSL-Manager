using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace UTSLManager;

public sealed partial class SharedRuntime {
    // Production packages retrieved read-only on 2026-10-23 use these exact code
    // subdirectories. Core as a whole is not code: its other known data stays per server.
    static readonly HashSet<string> CoreCodeDirectories = new(StringComparer.OrdinalIgnoreCase) { "bin", "app", "i18n", "runtimes", "x64" };
    static bool HasCoreCode(string core) => Directory.EnumerateFileSystemEntries(core).Any(p => CoreCodeDirectories.Contains(Path.GetFileName(p)));
    static bool IsRuntimeCodePath(string relative) {
        if (EngineLibrary.IsEngineDataPath(relative)) return false;
        string[] parts = relative.Split('/', '\\');
        return parts.Length == 1 ? EngineLibrary.IsCodeFile(parts[0]) : EngineLibrary.IsCodeDirectory(parts[0])
            || (parts.Length > 2 && parts[0].Equals("Core", StringComparison.OrdinalIgnoreCase) && CoreCodeDirectories.Contains(parts[1]));
    }
    void PlanCoreDirectory(string serverCore, string engineRoot, bool selectedEngine, List<CodeFile> code, List<(string Name, string Target)> persistent) {
        NoLinks(serverCore);
        foreach (string entry in Directory.EnumerateFileSystemEntries(serverCore)) {
            NoLinks(entry); string name = Path.GetFileName(entry);
            if (Directory.Exists(entry)) {
                if (CoreCodeDirectories.Contains(name)) {
                    string relative = "Core/" + name;
                    if (code.Any(f => f.Path.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase))) continue;
                    // File manifests do not index empty directories. Prove emptiness;
                    // enumeration/access failures must propagate, never imply empty.
                    if (!Directory.EnumerateFileSystemEntries(entry).Any()) continue;
                    if (selectedEngine) throw new IOException("BLOCKED_ENGINE_MISSING_LEGACY_CORE_CODE: " + relative + "；所选核心清单未包含此代码目录，不混入原服代码");
                    // Legacy Core code is copied and hashed; it never remains behind
                    // a whole-Core junction and cannot silently supplement a selected engine.
                    AddCodeTree(entry, relative, code);
                } else if (PersistentDirectories.Contains(name)) {
                    ValidatePersistentTree(entry); persistent.Add(("Core/" + name, WorldTarget(name, entry)));
                } else throw new IOException("BLOCKED_OPEN_CORE_DIRECTORY_POLICY: " + name);
            } else if (EngineLibrary.IsCodeFile(name)) {
                string relative = "Core/" + name;
                throw new IOException("BLOCKED_OPEN_CORE_ROOT_CODE_POLICY: " + relative);
            } else if (!IgnoredRoot(name)) throw new IOException("BLOCKED_OPEN_CORE_MUTABLE_FILE_POLICY: " + name);
        }
        foreach (string name in new[] { "config", "Data", "Worlds", "world", "logs" }) {
            string relative = "Core/" + name;
            if (persistent.Any(p => p.Name.Equals(relative, StringComparison.OrdinalIgnoreCase))) continue;
            string target = CreateDirectory(WorldTarget(name, Safe(serverCore, name)));
            persistent.Add((relative, target));
        }
    }
    static string PayloadFingerprint(IEnumerable<(string Path, long Bytes, string Sha256)> entries) {
        var content = new StringBuilder();
        foreach (var file in entries.OrderBy(e => e.Path, StringComparer.Ordinal))
            content.Append(file.Path.Replace('\\', '/')).Append('\0').Append(file.Bytes.ToString(CultureInfo.InvariantCulture)).Append('\0').Append(file.Sha256).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content.ToString())));
    }
    sealed record VerifiedProvider(string Name, string OwnerSha256, string SupportFingerprint);
    static readonly VerifiedProvider[] OriginalProviders = [
        new("TShockAPI", "5A443304C68C97F2ABAD251DA1688EF5EB62D1F36B515582DEC19E21A5F31794", "BF65DB0922BAF0EF1141181525F93D5ED48889D3E3CA3961BE4C105E73376284"),
        new("CustomPlayer", "1553B4B3BFD332A79148B53EEDCBB8B8E8EC6301AE51F921B8E4D3666BBF67F3", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
    ];
    sealed record VerifiedProviderCombination(string CodeFingerprint, VerifiedProvider[] Providers);
    const string CityNoSaveOwner = "719260782145BBDAB5592F2465CF1D22F94A0CECB0DD546B2D6C66C2892D45F8";
    const string CustomPlayerSqliteOwner = "F82B048BC4BE4352D1F7B8AE31527D296899D908581E00D50426E6A9A1260203";
    const string LoggedInTitleOwner = "FD3ABC370B1D5FEEE058FA655D8AC8DDDE20176A68CC6E883806244DF6728126";
    const string DualTitleMySqlOwner = "D5E652B71A6313CDB6111C2F27B7DECB4E8E06341C4CEF67393D9B0F5BAFC1D2";
    const string CityCustomPlayerMySqlOwner = "8EC91C0E86D2F86CA27200D5C8D84666FEC0E8C442BC1C0D5B0544825E2CE9E8";
    // Each complete code/owner/support tuple is verified through the actual
    // ModuleAssemblyLoader in an independent process. Never cross-pair a provider
    // revision with a different engine unless that exact tuple was independently
    // verified. Unknown code, owner and support combinations remain rejected.
    const string City1462Owner = "8B52A0A30782A8C7E7D062ACFC4D0CFBEEA66693B1CEA84B15EF3F2BAA806949";
    const string GuardedDisconnectOwner = "A61BB50C24D317C7F157B9DDDFEC74CE2E179FE6FA0FBA264B582E02C7FB5F98";
    const string NativePasswordPromptOwner = "9CE2A726E03BA5C333F5142B8FDA54D5B660A4845DD47A61102EF10143B77403";
    const string WorldRefreshOwner = "6883E78784A218742FF209CDD8595BD8DC98D411C8CD783318F5C5C852DB7A14";
    const string VerifiedAdmissionOwner = "4CC867E5C70684E7BBAC8CE22A36BE57AF2FD2A7CE1F17D7A4FF79D630D0D8CB";
    const string CityLoginOwner = "B9EA9EDFF73D9CE46A58514A4A029AC46FDF81F3C24ADEAA419C66A8435DECF3";
    static readonly VerifiedProviderCombination[] VerifiedProviderCombinations = [
        // Terraria 1.4.6.2, OTAPI.USP 1.2.1. Both private providers were
        // exercised together with the actual module loader on this payload.
        new("A5CCEF98F8509E1AEAC5F993151D31EA7AB4109977FCD9A9F5CF4FA71E21DA7E", [
            new("TShockAPI", GuardedDisconnectOwner, "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", LoggedInTitleOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r160: Verified incremental world backup. Same private dependency sets.
        new("B0FC73D36C267932B6C5050B7ED49B6A4E8DB1961B94CE0D22B5E76ED486F064", [
            new("TShockAPI", "6C3C8B3433CDBF07101B2E6ADDBE88CBB20AFCD0F554CC74352948F2F220C56C", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "A98B1EBEC2545D3423BBB5BA449B101071D8D71F6F2DA1CA611096FCBE143E7D", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r159: Runtime plugin maintenance. Same private dependency sets.
        new("B0FC73D36C267932B6C5050B7ED49B6A4E8DB1961B94CE0D22B5E76ED486F064", [
            new("TShockAPI", "6C3C8B3433CDBF07101B2E6ADDBE88CBB20AFCD0F554CC74352948F2F220C56C", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "A93E623082D940863EC90F7106149926FB72FAA6CC6BB289D243EE8DC1C61EFE", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r158: Relay session authorization. Same private dependency sets.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "6C3C8B3433CDBF07101B2E6ADDBE88CBB20AFCD0F554CC74352948F2F220C56C", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "A93E623082D940863EC90F7106149926FB72FAA6CC6BB289D243EE8DC1C61EFE", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r157: Destination binding policy. Same private dependency sets.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "8994C2826275B2EA607DE7EDE875408CA0D96EE68763C20DF8079B323083E20F", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "A93E623082D940863EC90F7106149926FB72FAA6CC6BB289D243EE8DC1C61EFE", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r155: Server build plans and per-world backups. Same private dependency sets.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "23CF76E6D8A651C4FC19314234A00A800D8D2BBF45F6FEE5EF029AC8A2C291DC", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "A93E623082D940863EC90F7106149926FB72FAA6CC6BB289D243EE8DC1C61EFE", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r154: Setup notice and builder map tools. Same private dependency sets.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "23CF76E6D8A651C4FC19314234A00A800D8D2BBF45F6FEE5EF029AC8A2C291DC", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "3D5072842F34A032F28F2053C02611CE3FC63D7A090EA64C38A73CE5CA80BA6A", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r151: Per-server title palette and group chat colors. Private dependencies unchanged.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "FAB64ECC861A38A39EB3A8367F8C4B2DAA836D6D78D3C02556500B2E7151C594", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "C185C9B2AE783DADEE499A059B793B137BEB7EA0F69EB74DEDB5E92B8EF77240", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r148: Role labels and sponsor fallback. Private dependencies unchanged.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "FAB64ECC861A38A39EB3A8367F8C4B2DAA836D6D78D3C02556500B2E7151C594", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "C448260D4E03A0E3298A3AB08F494F5D61690F79B94949AB08541F0BC2FF6DF1", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r147: Verified enrollment, access policy and administrator tools. Private dependencies unchanged.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "FAB64ECC861A38A39EB3A8367F8C4B2DAA836D6D78D3C02556500B2E7151C594", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "79C803CC1D1039DF34F5644A7BE83BD54F747778198A3E5C14AB60E3F0A194FA", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r146: Role-based building and per-server nameplates. Private dependencies unchanged.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "D6295EF4C97FE0480F1F6B5F15F0E91A2E28B6566BDBE48F88B1D6AB8F566348", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "94FB3D67FD753D80DDE29B641D7D0508D940025E4A29B9BA87BE2F92A4A555BD", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r145: Five-tier client roles, unchanged r144 TShockAPI and private dependencies.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "7546722E060DFF2E87700E55F97978C9AE8F59002941D3D6F88C357BBBB30071", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "20C34CF18D8D0FB785DDB8185C86D80B2EB7315ED54A73C17F5EFEA2C4BAB92C", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r144: Verified SSC arrival and bounded target preflight with r132 CustomPlayer and the unchanged private dependencies.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "7546722E060DFF2E87700E55F97978C9AE8F59002941D3D6F88C357BBBB30071", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "59E4A00488DE7B110E8C07DEF045854E286CD1BDA47763064743F602C0C9C11D", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r141: Silent SSC policy with r132 CustomPlayer and the unchanged private dependencies.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "ACEAB84862054037C0061C2FFB4F9329BEF0B24D7744C4516F2BDC2E65C69EB4", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "59E4A00488DE7B110E8C07DEF045854E286CD1BDA47763064743F602C0C9C11D", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r140: Verified three-server SSC transfer and critter handling with r132 CustomPlayer.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "6B64E488A41F4732FA5B0045965CF8FC0E8C5A0967297C91CCD0258F46BD1F6B", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "59E4A00488DE7B110E8C07DEF045854E286CD1BDA47763064743F602C0C9C11D", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r138: SSC disconnect handling and net capture checks with the r132 CustomPlayer.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "5B9DFD10F955DDD1BAF53B57BF78C3F2F8A28BC90D95AC8E3066176855AC4CED", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "59E4A00488DE7B110E8C07DEF045854E286CD1BDA47763064743F602C0C9C11D", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r132: Verified character roles and sponsor management with the r122 engine.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "153C8113F12BC0A63B7C0BF94B3BEC8CC1E5FF35953F4AD783B2B3A15C9E7DBD", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "59E4A00488DE7B110E8C07DEF045854E286CD1BDA47763064743F602C0C9C11D", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r122: RPG uses server ID 2 for sponsor and title records.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "153C8113F12BC0A63B7C0BF94B3BEC8CC1E5FF35953F4AD783B2B3A15C9E7DBD", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "5A7AF895AEA478700330919AE5FFB823CA287F0041DA432C3AE7874139E4D3B7", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r122: Explicit transfer peers with the shared sponsor policy.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "153C8113F12BC0A63B7C0BF94B3BEC8CC1E5FF35953F4AD783B2B3A15C9E7DBD", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "1E529EF54A6F88713FB5C78DD2975C66C3B7F75E7D5A16E47C44461AD85A3692", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r120: Scoped mainland TP and Warp. Keep the previous profile for the city and rollback.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "6F91076D8D520864A8A7BDDE2E263D48C55F8777BE3A377A3EDABDCFF9545EF4", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "355227717B6BA0B5FD86E576BFC73A3CE435D1F3B3A0BD2EC7A137B7AE004DFC", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r117: Complete interrupted TShock socket reads before releasing the player slot.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "222A5838497C011CDEB65C2720964D54F9A9397CE40DAF4061661CB7B6CDC53A", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "355227717B6BA0B5FD86E576BFC73A3CE435D1F3B3A0BD2EC7A137B7AE004DFC", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r115: Scope build permissions to regions on the active world.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "7EE286C049E6414DDBC43B44A29186A041F40C0175CC625BD8E30507C13C66FA", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "355227717B6BA0B5FD86E576BFC73A3CE435D1F3B3A0BD2EC7A137B7AE004DFC", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r114: World-owned command updates and per-request save completion.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "61FD9B29858D6D6B4E8739B959A26733162FDB78D4E921B8DC9AB0DEFBA5C494", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "355227717B6BA0B5FD86E576BFC73A3CE435D1F3B3A0BD2EC7A137B7AE004DFC", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r113: TShock mainline sync and password-verified devices. Keep r112 available for rollback.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "BB4030CB4288882BCE883F9CFC092525D44BCF364621D5DEC60435CC624DBF39", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "355227717B6BA0B5FD86E576BFC73A3CE435D1F3B3A0BD2EC7A137B7AE004DFC", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r112: protocol 329 projectile keys and world-bound maintenance. Pin the complete engine and both providers.
        new("0E86D315989DBC886889D45A489544056B1F43BEC7081085D4576E3DF6A30D35", [
            new("TShockAPI", "BE9EF1A6399DE8888106A2ACBF0AB90C01BDAB0D2C356B6E3CD7F5D5AF5C2269", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "355227717B6BA0B5FD86E576BFC73A3CE435D1F3B3A0BD2EC7A137B7AE004DFC", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r108: per-server titles and display roles, same runtime and MySQL dependencies.
        new("BA312ED986E05B368AB7C1551E53EB6AB342A1E7B02C8473F4A54B60D17CBB6C", [
            new("TShockAPI", "E0A9DB2C0FC2D9032418285ED1E7C81F77F72C555DE2ED0845962B6F3C681DD0", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", "3F33CA8880F0717B6C97CAB579FA8C431C570ADAD78BE8FBD7DB539B5C756BA0", "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r105: 329 strike targets use separate NPC slot and generation bytes.
        // Keep the r103 payload and both support trees pinned, with r103 still available for rollback.
        new("BA312ED986E05B368AB7C1551E53EB6AB342A1E7B02C8473F4A54B60D17CBB6C", [
            new("TShockAPI", "E0A9DB2C0FC2D9032418285ED1E7C81F77F72C555DE2ED0845962B6F3C681DD0", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", LoggedInTitleOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r103: Terraria 1.4.6.2, OTAPI.USP 1.2.1. Both private providers were
        // exercised together with the actual module loader on this payload.
        new("BA312ED986E05B368AB7C1551E53EB6AB342A1E7B02C8473F4A54B60D17CBB6C", [
            new("TShockAPI", "A179CD0E2E9480585A9DF71D5EBDD113F0CFD0267DE4B6BF2C4708A51CA19FC4", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", LoggedInTitleOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r102: Terraria 1.4.6.2, OTAPI.USP 1.2.1. Both private providers were
        // exercised together with the actual module loader on this payload.
        new("0BD2AB4E3BD189B70D20E2643A2D567FD4557337BC6159C9D6326ACEE99E2DCA", [
            new("TShockAPI", "A179CD0E2E9480585A9DF71D5EBDD113F0CFD0267DE4B6BF2C4708A51CA19FC4", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", LoggedInTitleOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r97: Terraria 1.4.6.2, OTAPI.USP 1.2.1. Both private providers were
        // exercised together with the actual module loader on this payload.
        new("0BD2AB4E3BD189B70D20E2643A2D567FD4557337BC6159C9D6326ACEE99E2DCA", [
            new("TShockAPI", "F1589AA06D3A5170859010501A1A60CF212491178D2813555539E51B3130235F", "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", LoggedInTitleOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r89: opt-in permissions for authenticated players.
        new("DA5AD21DC2DE58F8FF550FB479B9BFEEAF19BFE83567BE005AC80E13D8FBB1A3", [
            new("TShockAPI", NativePasswordPromptOwner, "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", LoggedInTitleOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r88: verified dual-server titles and MySQL provider.
        new("DA5AD21DC2DE58F8FF550FB479B9BFEEAF19BFE83567BE005AC80E13D8FBB1A3", [
            new("TShockAPI", NativePasswordPromptOwner, "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", DualTitleMySqlOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r86: preserve the native saved-password retry key.
        new("DA5AD21DC2DE58F8FF550FB479B9BFEEAF19BFE83567BE005AC80E13D8FBB1A3", [
            new("TShockAPI", NativePasswordPromptOwner, "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", CityCustomPlayerMySqlOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r85: UTSL login, transfer and world refresh.
        new("DA5AD21DC2DE58F8FF550FB479B9BFEEAF19BFE83567BE005AC80E13D8FBB1A3", [
            new("TShockAPI", WorldRefreshOwner, "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", CityCustomPlayerMySqlOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r77: verified city and survival admission.
        new("DA5AD21DC2DE58F8FF550FB479B9BFEEAF19BFE83567BE005AC80E13D8FBB1A3", [
            new("TShockAPI", VerifiedAdmissionOwner, "FED975646784E24069D1DD7019EB0EC536AC74B299608202AA82638B0B5CA06C"),
            new("CustomPlayer", CityCustomPlayerMySqlOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r74: synchronize after spawn and normalize TileData scratch member signatures.
        new("DA5AD21DC2DE58F8FF550FB479B9BFEEAF19BFE83567BE005AC80E13D8FBB1A3", [
            new("TShockAPI", CityLoginOwner, "6DB985515CD2B8E5E98E751AE4655643F1CF401FC9DA2B18BB698C7963A2513A"),
            new("CustomPlayer", CityCustomPlayerMySqlOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // r70: three-world round trip, login gate and MySQL CustomPlayer.
        new("904C127019E3B7ED98AE78D05B6716431FE75BF6572EBEFB4DBEC9C3207845D4", [
            new("TShockAPI", CityLoginOwner, "6DB985515CD2B8E5E98E751AE4655643F1CF401FC9DA2B18BB698C7963A2513A"),
            new("CustomPlayer", CityCustomPlayerMySqlOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        // Terraria 1.4.6.2, run101. Both modules loaded together in the r40 three-world host.
        new("2B0FBC4F6F9B1DE197AA2928BAEBE31FBC45DFB63BE174047F29BB91CF0E4DAE", [
            new("TShockAPI", City1462Owner, "6DB985515CD2B8E5E98E751AE4655643F1CF401FC9DA2B18BB698C7963A2513A"),
            new("CustomPlayer", CityCustomPlayerMySqlOwner, "16A5E82F7179D8D4AE4AB54121EABF3E58C8156BF19089CB4933D0802B445A79")
        ]),
        new("8671696C08B0567DDD60F1798D7E0D0305F8820DA1D56394449E0DC6E01CA606", OriginalProviders),
        // PigeonGame: no-save TShock, unchanged CustomPlayer, and all three city worlds.
        new("8671696C08B0567DDD60F1798D7E0D0305F8820DA1D56394449E0DC6E01CA606", [
            OriginalProviders[0] with { OwnerSha256 = CityNoSaveOwner },
            OriginalProviders[1]
        ]),
        new("8671696C08B0567DDD60F1798D7E0D0305F8820DA1D56394449E0DC6E01CA606", [
            OriginalProviders[0] with { OwnerSha256 = CityNoSaveOwner },
            OriginalProviders[1] with { OwnerSha256 = CustomPlayerSqliteOwner }
        ]),
        // PigeonGame MySQL candidate. The real loader verified both providers
        // with this engine and the original support fingerprints.
        new("8671696C08B0567DDD60F1798D7E0D0305F8820DA1D56394449E0DC6E01CA606", [
            OriginalProviders[0] with { OwnerSha256 = CityNoSaveOwner },
            OriginalProviders[1] with { OwnerSha256 = CityCustomPlayerMySqlOwner }
        ]),
        // ConsoleClient ConPTY candidate with the main-city MySQL provider.
        new("12908E100C41E29FDAF36947B34A8F25B63AF6CC9D57DD34949C091C7827CD7C", [
            OriginalProviders[0] with { OwnerSha256 = CityNoSaveOwner },
            OriginalProviders[1] with { OwnerSha256 = CityCustomPlayerMySqlOwner }
        ]),
        new("A0D5C4D653E701A06FBE6A73D4412D0D52277E17750E69B7D990D9435B592F14", OriginalProviders),
        new("447AFF38BE391386125290A130597502792EFCE983EA5EEDF97ECD0215BD7ED7", [
            new("TShockAPI", "045B13ED39F4F7D0D8E891E1EDC523E09AD58E43DEB4E15BD476FB552A8A030E", "419FA9BFE466C697022B259AB6DBF1F8CC29063FDF27F9FE81415B3A61DE331F"),
            OriginalProviders[1]
        ]),
        new("447AFF38BE391386125290A130597502792EFCE983EA5EEDF97ECD0215BD7ED7", [
            new("TShockAPI", "045B13ED39F4F7D0D8E891E1EDC523E09AD58E43DEB4E15BD476FB552A8A030E", "419FA9BFE466C697022B259AB6DBF1F8CC29063FDF27F9FE81415B3A61DE331F"),
            new("CustomPlayer", "08C41902A04ED967D9C49FA6517E774457C09D0BA52E5B6C8F527297D043F0EB", "50D1772B00EFADF9B0EE919B7202FD9DA6862ACB365E3047F2471ED19E968281")
        ]),
        new("2F23014A107D07DD3DEFBC84AA4B45FF3EFEE22F5A60FEB907F0D49E299A31E1", [
            new("TShockAPI", "781A83BC49508CF568528303759E2990426443C56CC5665647BB0590C249A48F", "02F6FC2ADAC769F1841B2BE806E6A5532E50781940978FAD72B939467E5F1F8B"),
            OriginalProviders[1]
        ]),
        new("2F23014A107D07DD3DEFBC84AA4B45FF3EFEE22F5A60FEB907F0D49E299A31E1", [
            new("TShockAPI", "045B13ED39F4F7D0D8E891E1EDC523E09AD58E43DEB4E15BD476FB552A8A030E", "419FA9BFE466C697022B259AB6DBF1F8CC29063FDF27F9FE81415B3A61DE331F"),
            new("CustomPlayer", "08C41902A04ED967D9C49FA6517E774457C09D0BA52E5B6C8F527297D043F0EB", "50D1772B00EFADF9B0EE919B7202FD9DA6862ACB365E3047F2471ED19E968281")
        ]),
        new("2F23014A107D07DD3DEFBC84AA4B45FF3EFEE22F5A60FEB907F0D49E299A31E1", [
            new("TShockAPI", "781A83BC49508CF568528303759E2990426443C56CC5665647BB0590C249A48F", "02F6FC2ADAC769F1841B2BE806E6A5532E50781940978FAD72B939467E5F1F8B"),
            new("CustomPlayer", "08C41902A04ED967D9C49FA6517E774457C09D0BA52E5B6C8F527297D043F0EB", "50D1772B00EFADF9B0EE919B7202FD9DA6862ACB365E3047F2471ED19E968281")
        ]),
        // Common TShockAPI binary: actual DB47 loader/provider checks and native
        // 100-check matrix passed offline on 2026-10-24; complete Prepare is tested
        // against this exact tuple, including private physical support copies.
        new("2F23014A107D07DD3DEFBC84AA4B45FF3EFEE22F5A60FEB907F0D49E299A31E1", [
            new("TShockAPI", "045B13ED39F4F7D0D8E891E1EDC523E09AD58E43DEB4E15BD476FB552A8A030E", "419FA9BFE466C697022B259AB6DBF1F8CC29063FDF27F9FE81415B3A61DE331F"),
            OriginalProviders[1]
        ])
    ];
    static VerifiedProviderCombination? ValidateDynamicProviders(PreparedPlugin[] plugins, SelectionDocument selection, List<CodeFile> code) {
        var providers = plugins.Where(p => p.Metadata.DynamicDependencies).Select(plugin => {
            var support = (selection.Support ?? []).Where(f => f.Module == plugin.Metadata.Directory && f.OwnerSha256 == plugin.Artifact.Sha256);
            string fingerprint = PayloadFingerprint(support.Select(f => (f.Path, f.Bytes, f.Sha256)));
            return new VerifiedProvider(plugin.Artifact.Name, plugin.Artifact.Sha256, fingerprint);
        }).ToArray();
        if (providers.Length == 0) return null;
        string codeFingerprint = PayloadFingerprint(code.Select(f => (f.Path, f.Bytes, f.Sha256)));
        return MatchVerifiedProviders(codeFingerprint, providers)
            ?? throw new IOException("BLOCKED_OPEN_DYNAMIC_MODULE_DEPENDENCIES: code=" + codeFingerprint + "; "
                + string.Join("; ", providers.Select(p => p.Name + " owner=" + p.OwnerSha256 + " support=" + p.SupportFingerprint)));
    }

    // Selection already enforces unique assembly names. Match the entire row,
    // including support, so two revisions cannot lend each other exceptions.
    static VerifiedProviderCombination? MatchVerifiedProviders(string codeFingerprint, VerifiedProvider[] providers) =>
        VerifiedProviderCombinations.SingleOrDefault(c => c.CodeFingerprint == codeFingerprint
            && c.Providers.Length == providers.Length && c.Providers.All(providers.Contains));
}
