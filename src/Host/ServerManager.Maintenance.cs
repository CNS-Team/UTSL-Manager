namespace UTSLManager.Host;

sealed partial class ServerManager {
    // Handle holds the profile gate, checks RequireStopped and takes filesGate.
    Reply Maintenance(ServerProfile profile, Request request) {
        if (request.Id != profile.Id || request.Profile != null || request.Identity != null
            || request.World != null || request.Cursor != 0) return new(false, "无效的维护请求。");
        var runtime = new SharedRuntime(workspace);
        try {
            return request switch {
                { Action: "storage-list", Value: null, Files: null } =>
                    new(true, Json.Encode(runtime.ListStorage(profile))),
                { Action: "storage-backup", Value: null, Files: null } =>
                    new(true, Json.Encode(runtime.CreateStorageBackup(profile))),
                { Action: "storage-preview", Value: string id, Files: null } =>
                    new(true, Json.Encode(runtime.PreviewStorageRestore(profile, id))),
                { Action: "storage-restore", Value: string id, Files: [string confirmed] } =>
                    new(true, Json.Encode(runtime.RestoreStorageBackup(profile, id, confirmed))),
                _ => new(false, "缺少备份 ID 或恢复预览确认，或维护参数无效。")
            };
        } catch (Exception error) { return new(false, error.Message); }
    }
}
