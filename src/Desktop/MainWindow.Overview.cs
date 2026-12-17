using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace UTSLManager.Desktop;

public sealed partial class MainWindow {
    sealed record CardMetrics(int? Online, int? Port, int? Running, int? Total, int? PluginCount);

    sealed class ServerCard : ListBoxItem {
        protected override Type StyleKeyOverride => typeof(ListBoxItem);
        readonly TextBlock online, port, worlds, plugins;
        readonly ServerState snapshot;
        public long RefreshAfter { get; set; }
        public int Generation { get; private set; }

        public ServerCard(ServerState state) {
            snapshot = state;
            Tag = state.Profile.Id;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var panel = new StackPanel { Spacing = 5 };
            string title = state.Profile.Folder.Split('.')[0] + ". " + state.Profile.Name;
            panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            ToolTip.SetTip(this, title + "\n" + StateName(state.State));
            panel.Children.Add(new TextBlock {
                Text = StateName(state.State), FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brush.Parse(state.Identity != null ? "#8CCFB4" : "#A1A6B5")
            });
            var metrics = new Grid { ColumnDefinitions = new("Auto,*,Auto,*"), RowDefinitions = new("Auto,Auto"), ColumnSpacing = 6, RowSpacing = 4, Margin = new Thickness(0, 3, 0, 0) };
            TextBlock Metric(string label, int row, int column) {
                var caption = new TextBlock { Text = label, Foreground = Brush.Parse("#A1A6B5"), FontSize = 11 };
                var value = new TextBlock { FontSize = 11, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
                Grid.SetRow(caption, row); Grid.SetColumn(caption, column); metrics.Children.Add(caption);
                Grid.SetRow(value, row); Grid.SetColumn(value, column + 1); metrics.Children.Add(value);
                return value;
            }
            online = Metric("在线人数", 0, 0);
            port = Metric("监听端口", 0, 2);
            worlds = Metric("就绪世界", 1, 0);
            plugins = Metric("已选插件", 1, 2);
            panel.Children.Add(metrics);
            Content = panel;
            Display(null);
        }
        public bool Matches(ServerState state) => snapshot.State == state.State && snapshot.Identity == state.Identity
            && snapshot.Profile.Name == state.Profile.Name && snapshot.Profile.Folder == state.Profile.Folder;

        public void InvalidateMetrics() {
            Generation++;
            RefreshAfter = 0;
            Display(null);
        }
        public void Display(CardMetrics? metrics) {
            online.Text = metrics?.Online?.ToString() ?? "未知";
            port.Text = metrics?.Port?.ToString() ?? "未知";
            worlds.Text = metrics?.Running == null && metrics?.Total == null ? "未知"
                : $"{metrics?.Running?.ToString() ?? "—"}/{metrics?.Total?.ToString() ?? "—"}";
            plugins.Text = metrics?.PluginCount?.ToString() ?? "未知";
        }
    }

    Dictionary<string, ServerCard> serverCards = [];
    int pendingOverviews;

    void RefreshVisibleCards() {
        if (!IsVisible || !ServersPage.IsVisible || WindowState == WindowState.Minimized) return;
        long now = Environment.TickCount64;
        // Reuse the list heartbeat, with at most two outstanding requests across all servers.
        var due = ServerList.GetRealizedContainers().OfType<ServerCard>()
            .Where(card => card.RefreshAfter <= now)
            .OrderBy(card => card.RefreshAfter).Take(2 - pendingOverviews).ToArray();
        foreach (var card in due) _ = RefreshCard(card);
    }

    async Task RefreshCard(ServerCard card) {
        int generation = card.Generation;
        string id = (string)card.Tag!;
        card.RefreshAfter = long.MaxValue;
        pendingOverviews++;
        CardMetrics? metrics = null;
        try {
            metrics = await Task.Run(async () => {
                var reply = await client.Send(new("overview", id)).ConfigureAwait(false);
                return reply.Ok ? Json.Decode<CardMetrics>(reply.Message) : null;
            });
        } catch (Exception) {
            // An unavailable overview must not change the connection status or show old counts.
        } finally { pendingOverviews--; }
        if (!IsVisible || card.Generation != generation || serverCards.GetValueOrDefault(id) != card) return;
        card.Display(metrics);
        card.RefreshAfter = Environment.TickCount64 + 10_000;
    }
}
