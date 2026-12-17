using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentEnv;

internal sealed class EnvironmentReportWindow : Window
{
    private static readonly (Health Status, string Title, string Palette)[] Groups = {
        (Health.Missing, "缺失", "Caution"), (Health.Changed, "本机有改动", "Caution"),
        (Health.Update, "有更新", ""), (Health.Attention, "需要关注", "Caution"),
        (Health.Unknown, "无法验证", ""), (Health.Good, "正常", "Success")
    };

    internal EnvironmentReportWindow(EnvironmentReport report, string root)
    {
        Title = "环境体检";
        Width = 700;
        Height = 570;
        MinWidth = 500;
        MinHeight = 390;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 14;
        Background = Brush("Surface");
        Foreground = Brush("Ink");
        UseLayoutRounding = true;

        var layout = new Grid();
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var heading = new StackPanel();
        heading.Children.Add(Text("环境体检", "TitleText"));
        heading.Children.Add(Text(report.Scope, "Secondary", new(0, 5, 0, 0)));
        heading.Children.Add(Text(root, "IdentifierText", new(0, 4, 0, 0)));
        heading.Children.Add(Text("只检查本地文件、注册与依赖线索；不会写配置或启动 MCP。", "Secondary", new(0, 4, 0, 0)));
        var headerBar = new Border
        {
            Background = Brush("Paper"),
            BorderBrush = Brush("Hairline"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(24, 16, 24, 14),
            Child = heading
        };
        layout.Children.Add(headerBar);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 0, 5, 0) };
        Grid.SetRow(scroll, 1);
        layout.Children.Add(scroll);
        var body = new StackPanel { Margin = new Thickness(24, 16, 19, 14) };
        scroll.Content = body;
        if (report.Rows.Count == 0) body.Children.Add(Text("没有可核对的部署记录或能力。", "Secondary"));
        foreach (var (status, title, palette) in Groups)
        {
            var rows = report.Rows.Where(r => r.Status == status).ToArray();
            if (rows.Length == 0) continue;
            var card = new Border { Style = StyleFor("CardShell"), Padding = new Thickness(14, 10, 14, 10),
                Margin = new Thickness(0, 0, 0, 10) };
            if (palette.Length != 0)
            {
                card.Background = Brush(palette + "Surface");
                card.BorderBrush = Brush(palette + "Outline");
            }
            var details = new StackPanel { Margin = new Thickness(9, 2, 9, 5) };
            foreach (var item in rows)
            {
                details.Children.Add(Text(item.Name, "IdentifierText", new(0, 8, 0, 1)));
                details.Children.Add(Text(item.Detail, "Secondary"));
            }
            card.Child = new Expander { Header = $"{title} · {rows.Length} 项", IsExpanded = status != Health.Good,
                Content = details };
            body.Children.Add(card);
        }

        var footer = new Border { Background = Brush("Paper"), BorderBrush = Brush("Hairline"),
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 10, 24, 10) };
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);
        var close = new Button { Content = "关闭", HorizontalAlignment = HorizontalAlignment.Right,
            Style = StyleFor("Primary"), IsCancel = true, IsDefault = true };
        close.Click += (_, _) => Close();
        footer.Child = close;
        Content = layout;
    }

    private Brush Brush(string key) => (Brush)FindResource(key);
    private Style StyleFor(string key) => (Style)FindResource(key);
    private TextBlock Text(string text, string style, Thickness margin = default) =>
        new() { Text = text, TextWrapping = TextWrapping.Wrap, Style = StyleFor(style), Margin = margin };
}