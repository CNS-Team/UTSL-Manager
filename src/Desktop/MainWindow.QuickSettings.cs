using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace UTSLManager.Desktop;

public sealed partial class MainWindow {
    async Task QuickSettings(ServerProfile p) {
        try {
            var response = await client.Send(new("read-config", p.Id));
            if (!response.Ok) throw new IOException(response.Message);
            var root = JsonNode.Parse(response.Message)!.AsObject();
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
            var apply = new Button { Content = "备份并保存", IsEnabled = edit, HorizontalAlignment = HorizontalAlignment.Right };
            body.Children.Add(apply);
            var dialog = Dialog(p.Name + " · 常用配置", new ScrollViewer { Content = body, MaxHeight = 590 }, 500);
            apply.Click += async (_, _) => {
                apply.IsEnabled = false;
                try {
                    if (port.Value is not decimal value || value != decimal.Truncate(value) || value < 1 || value > 65535)
                        throw new IOException("请填写 1 到 65535 的整数端口");
                    launcher["listenPort"] = (int)value;
                    if (mode.SelectedIndex >= 0) launcher["joinServer"] = modes[mode.SelectedIndex];
                    var saved = await client.Send(new("save-launcher", p.Id, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
                        Files: [Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(response.Message)))]));
                    if (!saved.Ok) throw new IOException(saved.Message);
                    dialog.Close();
                    await RefreshState();
                } catch (Exception ex) { await Notice("未保存", ex.Message); }
                finally { apply.IsEnabled = true; }
            };
            await dialog.ShowDialog(this);
        } catch (Exception ex) { await Notice("常用配置不可用", ex.Message); }
    }
}
