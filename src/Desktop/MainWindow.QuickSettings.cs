using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UTSLManager.Desktop;

public sealed partial class MainWindow {
    static string ConfigHash(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    async void ProfileClick(object? sender, RoutedEventArgs e) {
        if (CurrentServer is not { } server) return;
        try { await ShowProfile(server.Profile, server.Identity == null); }
        catch (Exception ex) { await Notice("服务器配置不可用", ex.Message); }
    }

    async Task ShowProfile(ServerProfile p, bool editable) {
        var body = new StackPanel { Margin = new(24), Spacing = 10 };
        TextBox Field(string label, string value, bool multi = false) {
            body.Children.Add(new TextBlock { Text = label, Foreground = Brush.Parse("#A4A7B7"), FontSize = 11 });
            var box = new TextBox { Text = value, IsReadOnly = !editable, AcceptsReturn = multi, Height = multi ? 105 : double.NaN };
            body.Children.Add(box);
            return box;
        }
        var name = Field("服务器名称", p.Name);
        var ports = Field("预检端口（主监听端口请在常用配置或高级 JSON 中修改）", string.Join(',', p.Ports));
        var arguments = Field("启动参数（每行一个参数）", string.Join('\n', p.Arguments), true);
        var headless = new CheckBox { Content = "世界控制台不另弹窗口", IsChecked = p.HeadlessWorlds, IsEnabled = editable };
        var autoStart = new CheckBox { Content = "管理后台启动时自动启动此服", IsChecked = p.AutoStart, IsEnabled = editable };
        var noSave = new CheckBox { Content = "停止时不保存世界", IsChecked = p.StopWithoutWorldSave, IsEnabled = editable };
        body.Children.Add(headless);
        body.Children.Add(autoStart);
        body.Children.Add(noSave);
        body.Children.Add(new TextBlock { Text = workspace.ServerDirectory(p), TextWrapping = TextWrapping.Wrap, FontSize = 10, Foreground = Brush.Parse("#9A9EAE") });

        var panel = new Grid { RowDefinitions = new("*,Auto,Auto"), MaxHeight = 640 };
        panel.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var status = new TextBlock { Text = editable ? "已停止" : "运行中 · 只读", TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#D7B27C"), Margin = new(24, 0, 24, 12) };
        Grid.SetRow(status, 1);
        panel.Children.Add(status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new(24, 0, 24, 20) };
        var basic = new Button { Content = "常用配置" };
        var native = new Button { Content = "高级 JSON…" };
        var cancel = new Button { Content = "关闭" };
        var save = new Button { Content = "保存启动配置", IsEnabled = editable };
        save.Classes.Add("primary");
        actions.Children.Add(basic);
        actions.Children.Add(native);
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        Grid.SetRow(actions, 2);
        panel.Children.Add(actions);
        var window = Dialog(p.Name + " · 服务器配置", panel, 660);
        window.Closing += (_, args) => args.Cancel = !panel.IsEnabled;
        cancel.Click += (_, _) => window.Close();

        async Task EditConfig(bool quick) {
            panel.IsEnabled = false;
            try {
                var saved = quick ? await QuickSettings(p, window) : await EditNativeConfig(p, window);
                if (saved == null) return;
                serverCards.GetValueOrDefault(p.Id)?.InvalidateMetrics();
                status.Text = saved.Message;
                // Both editors can update the profile. Keep unrelated unsaved fields intact.
                var servers = saved.Servers ?? (await client.Send(new("list"))).Servers;
                var current = servers?.SingleOrDefault(x => x.Profile.Id == p.Id)?.Profile;
                if (current == null) throw new IOException("配置已保存，未能刷新预检端口。请重新打开服务器配置。");
                if (!p.Ports.SequenceEqual(current.Ports)) {
                    p = p with { Ports = current.Ports };
                    ports.Text = string.Join(',', current.Ports);
                    status.Text = "已保存，预检端口已同步。下次启动生效。";
                }
                await RefreshState();
            } catch (Exception ex) { status.Text = ex.Message; }
            finally { panel.IsEnabled = true; }
        }
        basic.Click += async (_, _) => await EditConfig(true);
        native.Click += async (_, _) => await EditConfig(false);
        save.Click += async (_, _) => {
            panel.IsEnabled = false;
            try {
                int[] parsed = (ports.Text ?? "").Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
                if (parsed.Any(port => port is < 1 or > 65535)) throw new IOException("预检端口应为 1 到 65535 的整数。");
                var updated = p with {
                    Name = name.Text?.Trim() ?? p.Name, Ports = parsed,
                    Arguments = (arguments.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(a => a.TrimEnd('\r')).ToArray(),
                    HeadlessWorlds = headless.IsChecked == true, AutoStart = autoStart.IsChecked == true, StopWithoutWorldSave = noSave.IsChecked == true
                };
                var latest = await client.Send(new("list"));
                if (!latest.Ok) throw new IOException(latest.Message);
                var current = latest.Servers?.SingleOrDefault(x => x.Profile.Id == p.Id)?.Profile;
                if (current == null || Json.Encode(current) != Json.Encode(p))
                    throw new IOException("启动配置已变更，请重新打开服务器配置后再保存。");
                var config = await client.Send(new("read-config", p.Id));
                if (!config.Ok && !p.Ports.SequenceEqual(parsed))
                    throw new IOException("无法核对主监听端口，未修改预检端口。" + config.Message);
                if (config.Ok && JsonNode.Parse(LauncherSettings.Decode(config.Message))?["launcher"]?["listenPort"]?.GetValue<int>() is int mainPort && !parsed.Contains(mainPort))
                    throw new IOException($"预检端口须包含主监听端口 {mainPort}。请在常用配置或高级 JSON 中修改主监听端口。");
                var reply = await client.Send(new("save-profile", p.Id, Profile: updated));
                status.Text = reply.Message;
                if (reply.Ok) {
                    panel.IsEnabled = true;
                    window.Close();
                    await RefreshState();
                }
            } catch (Exception ex) { status.Text = ex.Message; }
            finally { panel.IsEnabled = true; }
        };
        await window.ShowDialog(this);
    }

    async Task<Reply?> QuickSettings(ServerProfile p, Window owner) {
        var response = await client.Send(new("read-config", p.Id));
        if (!response.Ok) throw new IOException(response.Message);
        var root = JsonNode.Parse(LauncherSettings.Decode(response.Message))!.AsObject();
        var launcher = root["launcher"]!.AsObject();
        var worlds = launcher["autoStartServers"]!.AsArray();
        var folder = workspace.ServerDirectory(p);
        bool edit = states.Single(x => x.Profile.Id == p.Id).Identity == null;
        var body = new StackPanel { Margin = new Thickness(22), Spacing = 12 };
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        void Link(string title, string path) {
            var button = new Button { Content = title, IsEnabled = Directory.Exists(path) };
            button.Click += (_, _) => Open(path);
            links.Children.Add(button);
        }
        Link("配置", Path.Combine(folder, "config"));
        Link("地图", workspace.SharedWorlds ? workspace.Worlds : Path.Combine(folder, "Worlds"));
        Link("日志", Path.Combine(folder, "logs"));
        Link("备份", workspace.Backups);
        body.Children.Add(links);
        body.Children.Add(new TextBlock { Text = edit ? "保存前自动备份。修改将在下次启动时生效。" : "服务正在运行，停服后可修改。", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = "游戏监听端口" });
        int oldPort = launcher["listenPort"]!.GetValue<int>();
        var port = new NumericUpDown { Minimum = 1, Maximum = 65535, Value = oldPort, Increment = 1, IsEnabled = edit, FormatString = "0" };
        body.Children.Add(port);
        body.Children.Add(new TextBlock { Text = "入服方式" });
        var modes = new[] { "none", "first", "random" };
        int current = Array.IndexOf(modes, launcher["joinServer"]?.GetValue<string>());
        var mode = new ComboBox { ItemsSource = new[] { "由现有规则分配", "进入首个世界", "随机进入世界" }, SelectedIndex = current, IsEnabled = edit, HorizontalAlignment = HorizontalAlignment.Stretch };
        body.Children.Add(mode);
        body.Children.Add(new TextBlock { Text = "启动世界和对应地图" });
        foreach (var item in worlds) {
            string map = item!["worldName"]!.GetValue<string>();
            string name = item["name"]!.GetValue<string>();
            bool missing = workspace.SharedWorlds && !File.Exists(Workspace.Under(workspace.Worlds, map + ".wld"));
            body.Children.Add(new TextBlock { Text = $"{name}    {map}.wld" + (missing ? "    缺少地图" : ""),
                Foreground = Brush.Parse(missing ? "#FFA58D" : "#B7D8C9"), TextWrapping = TextWrapping.Wrap });
        }
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#FFA58D"), IsVisible = false };
        body.Children.Add(error);
        var apply = new Button { Content = "备份并保存", IsEnabled = edit, HorizontalAlignment = HorizontalAlignment.Right };
        body.Children.Add(apply);
        var dialog = Dialog(p.Name + " · 常用配置", new ScrollViewer { Content = body, MaxHeight = 590 }, 500);
        dialog.Closing += (_, args) => args.Cancel = edit && !apply.IsEnabled;
        apply.Click += async (_, _) => {
            apply.IsEnabled = false;
            try {
                if (port.Value is not decimal value || value != decimal.Truncate(value) || value < 1 || value > 65535)
                    throw new IOException("请填写 1 到 65535 的整数端口");
                launcher["listenPort"] = (int)value;
                if (mode.SelectedIndex >= 0) launcher["joinServer"] = modes[mode.SelectedIndex];
                var saved = await client.Send(new("save-launcher", p.Id, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                    Files: [ConfigHash(response.Message)]));
                if (!saved.Ok) throw new IOException(saved.Message);
                apply.IsEnabled = true;
                dialog.Close(saved);
            } catch (Exception ex) { error.Text = ex.Message; error.IsVisible = true; error.BringIntoView(); }
            finally { apply.IsEnabled = true; }
        };
        return await dialog.ShowDialog<Reply?>(owner);
    }

    async Task<Reply?> EditNativeConfig(ServerProfile p, Window owner) {
        var original = await client.Send(new("read-config", p.Id));
        if (!original.Ok) throw new IOException(original.Message);
        var panel = new Grid { RowDefinitions = new("Auto,*,Auto"), Margin = new(20), RowSpacing = 12 };
        panel.Children.Add(new TextBlock { Text = "config/config.json", Foreground = Brush.Parse("#A8B0C8") });
        var text = new TextBox {
            Text = original.Message, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap,
            FontFamily = FontFamily.Parse("Cascadia Mono,Consolas"),
            IsReadOnly = states.Single(x => x.Profile.Id == p.Id).Identity != null
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        Grid.SetRow(text, 1);
        panel.Children.Add(text);
        var footer = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#D7B27C"), VerticalAlignment = VerticalAlignment.Center };
        footer.Children.Add(status);
        var save = new Button { Content = "备份并保存", IsEnabled = !text.IsReadOnly };
        Grid.SetColumn(save, 1);
        footer.Children.Add(save);
        Grid.SetRow(footer, 2);
        panel.Children.Add(footer);
        var dialog = new Window {
            Title = p.Name + " · 高级 JSON", Width = 860, Height = 620, MinWidth = 430, MinHeight = 300,
            Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = Icon
        };
        dialog.Closing += (_, args) => args.Cancel = !panel.IsEnabled;
        save.Click += async (_, _) => {
            panel.IsEnabled = false;
            try {
                // Older hosts ignore Files on save-config. Catch stale drafts there as well.
                var current = await client.Send(new("read-config", p.Id));
                if (!current.Ok) throw new IOException(current.Message);
                if (current.Message != original.Message)
                    throw new IOException("配置已被修改，未覆盖。请复制要保留的内容，重新打开后再编辑。");
                var saved = await client.Send(new("save-config", p.Id, text.Text, Files: [ConfigHash(original.Message)]));
                if (!saved.Ok) throw new IOException(saved.Message);
                panel.IsEnabled = true;
                dialog.Close(saved);
            } catch (Exception ex) { status.Text = ex.Message; }
            finally { panel.IsEnabled = true; }
        };
        return await dialog.ShowDialog<Reply?>(owner);
    }
}
