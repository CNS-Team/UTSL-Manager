using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace UTSLManager.Desktop;

public sealed partial class MainWindow {
    static string StorageSize(long bytes) => bytes switch {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.##} GiB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.##} MiB",
        >= 1024 => $"{bytes / 1024d:0.##} KiB",
        _ => $"{bytes} B"
    };

    async Task ShowMaintenance(ServerProfile? p) {
        if (p is null) { await Notice("储存与备份", "请先选择服务器。"); return; }
        if (p.ExistingDirectory != null) { await Notice("储存与备份", "原地登记的外部目录不支持此操作。"); return; }
        if (busy || startupQueue?.Active == true || stopQueue?.Active == true ||
            states.Any(s => s.Profile.Id == p.Id && s.Identity != null)) {
            await Notice("储存与备份", "请先停止目标服并等待启停队列结束。");
            return;
        }

        static TextBlock Note(string text) => new() {
            Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#B1B5C6"), FontSize = 12
        };
        var body = new StackPanel { Spacing = 10, Margin = new(24) };
        var totals = new TextBlock { FontWeight = FontWeight.SemiBold, FontSize = 16, TextWrapping = TextWrapping.Wrap };
        body.Children.Add(totals);
        body.Children.Add(Note("本服配置、数据、日志及独立地图。共享地图、程序、插件、运行沙箱及旧备份不参与恢复。"));
        var history = new ListBox { Height = 160, Background = Brush.Parse("#1D1E23") };
        var caption = new TextBlock { FontWeight = FontWeight.SemiBold };
        body.Children.Add(caption);
        body.Children.Add(history);
        var engines = new StackPanel { Spacing = 5 };
        var library = new Expander {
            Header = "共享引擎 · 只读", HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new ScrollViewer { Content = engines, MaxHeight = 105 }
        };
        body.Children.Add(library);
        var notes = Note("");
        body.Children.Add(notes);
        var status = Note("正在读取储存信息…");
        status.Foreground = Brush.Parse("#E0BD87");
        body.Children.Add(new ScrollViewer { Content = status, MaxHeight = 72 });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var refresh = new Button { Content = "刷新" };
        var preview = new Button { Content = "预览恢复…", IsEnabled = false };
        var backup = new Button { Content = "创建备份" };
        backup.Classes.Add("primary");
        var close = new Button { Content = "关闭" };
        foreach (var button in new[] { refresh, preview, backup, close }) actions.Children.Add(button);
        body.Children.Add(actions);
        var window = Dialog(p.Name + " · 储存与备份", body, 660);
        window.Closing += (_, args) => args.Cancel = !body.IsEnabled;
        close.Click += (_, _) => window.Close();
        history.SelectionChanged += (_, _) => preview.IsEnabled = history.SelectedItem is ListBoxItem { Tag: StorageBackup };

        async Task<T> Send<T>(string action, string? id = null, string? confirmation = null) {
            var reply = await client.Send(new(action, p.Id, id, Files: confirmation == null ? null : [confirmation]), 600_000);
            if (!reply.Ok) throw new IOException(reply.Message);
            return Json.Decode<T>(reply.Message);
        }
        async Task Load() {
            var data = await Send<StorageReport>("storage-list");
            totals.Text = $"本服持久文件   {StorageSize(data.Bytes)}   ·   {data.Files:N0} 个文件";
            caption.Text = data.Backups.Length == 0 ? "暂无本服备份" :
                $"历史备份   {data.Backups.Length} 份   ·   {StorageSize(data.Backups.Sum(b => b.Bytes))}";
            history.Items.Clear();
            preview.IsEnabled = false;
            foreach (var item in data.Backups) {
                string kind = item.Kind == "manual" ? "手动备份" : "恢复前备份";
                var row = new ListBoxItem {
                    Tag = item,
                    Content = $"{item.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}     {kind}     {item.Files:N0} 文件     {StorageSize(item.Bytes)}     {item.Id[..10]}"
                };
                ToolTip.SetTip(row, "清单 SHA256  " + item.Id);
                history.Items.Add(row);
            }
            library.Header = $"共享引擎 · {data.Engines.Length} 个版本 · 全部只读";
            engines.Children.Clear();
            engines.Children.Add(Note("版本选择、沙箱、诊断或回退记录可能仍在引用，所有版本均保留。"));
            foreach (var engine in data.Engines)
                engines.Children.Add(Note($"{engine.Label}   {engine.Revision[..12]}   {StorageSize(engine.Bytes)}   ·   {engine.Protection}"));
            notes.Text = string.Join("\n", data.Notes);
            notes.IsVisible = data.Notes.Length != 0;
        }
        async Task<bool> ConfirmRestore(StorageBackup item, StoragePreview plan) {
            var panel = new StackPanel { Margin = new(24), Spacing = 12 };
            panel.Children.Add(new TextBlock { Text = $"{p.Name}   ·   {item.Created.LocalDateTime:yyyy-MM-dd HH:mm:ss}",
                FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(Note($"备份 {item.Id[..12]} 已核验。新增 {plan.Add}，替换 {plan.Replace}，移入归档 {plan.Archive}。写入 {StorageSize(plan.RestoreBytes)}。"));
            panel.Children.Add(new ScrollViewer { MaxHeight = 235, Content = Note(string.Join("\n", plan.Changes)) });
            if (plan.Add + plan.Replace + plan.Archive > plan.Changes.Length)
                panel.Children.Add(Note($"仅显示前 {plan.Changes.Length} 项，确认将应用全部变化。"));
            panel.Children.Add(Note("将先备份并校验本服当前持久文件。仅当前存在的文件会移入归档。恢复后保持停服。"));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            var no = new Button { Content = "取消" };
            var yes = new Button { Content = "备份并确认恢复" };
            row.Children.Add(no); row.Children.Add(yes); panel.Children.Add(row);
            var confirm = Dialog("确认恢复本服文件", panel, 570);
            no.Click += (_, _) => confirm.Close(false);
            yes.Click += (_, _) => confirm.Close(true);
            return await confirm.ShowDialog<bool>(window);
        }
        async Task Run(string pending, Func<Task<string>> execute) {
            if (!body.IsEnabled) return;
            body.IsEnabled = false;
            status.Text = pending;
            try { status.Text = await execute(); }
            catch (OperationCanceledException) { status.Text = "请求超时，后台可能仍在执行。请保持停服，刷新核对结果后再操作。"; }
            catch (Exception error) { status.Text = error.Message; }
            finally { body.IsEnabled = true; }
        }
        async Task<string> Reload(string message) {
            try { await Load(); return message; }
            catch (Exception error) { return message + "  列表刷新失败。" + error.Message; }
        }
        async Task<string> ReadList() {
            await Load();
            return "选择一份备份可校验内容并预览恢复。";
        }
        window.Opened += async (_, _) => await Run("正在读取储存信息…", ReadList);
        refresh.Click += async (_, _) => await Run("正在刷新…", ReadList);
        backup.Click += async (_, _) => await Run("正在备份并核验文件…", async () => {
            var saved = await Send<StorageBackup>("storage-backup");
            return await Reload($"已创建并核验备份 {saved.Id[..12]}。");
        });
        preview.Click += async (_, _) => {
            if (history.SelectedItem is not ListBoxItem { Tag: StorageBackup item }) return;
            await Run("正在核验备份和当前文件…", async () => {
                var plan = await Send<StoragePreview>("storage-preview", item.Id);
                if (plan.Changes.Length == 0) return "当前文件与备份一致，无需恢复。";
                if (!await ConfirmRestore(item, plan)) return "已取消恢复。";
                status.Text = "正在备份当前文件并恢复，请保持停服…";
                var restored = await Send<StorageRestore>("storage-restore", item.Id, plan.PlanSha256);
                serverCards.GetValueOrDefault(p.Id)?.InvalidateMetrics();
                return await Reload($"恢复已完成，服务仍停止。恢复前备份 {restored.SafetyBackup.Id[..12]}。");
            });
        };
        await window.ShowDialog(this);
    }
}
