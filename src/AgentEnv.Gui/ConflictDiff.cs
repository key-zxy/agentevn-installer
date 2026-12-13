using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace AgentEnv;

internal static class ConflictDiff
{
    internal sealed record Line(char Sign, string Text);

    internal static IEnumerable<Line> Lines(byte[] before, byte[] after)
    {
        static string[] Decode(byte[] data) => new UTF8Encoding(false, true).GetString(data)
            .TrimStart('\uFEFF').Replace("\r\n", "\n").Split('\n');
        if (before.Length > 512_000 || after.Length > 512_000 ||
            Array.IndexOf(before, (byte)0) >= 0 || Array.IndexOf(after, (byte)0) >= 0)
            return new[] { new Line(' ', $"文件太大或不是文本，无法内嵌展示。现有版 {before.Length} 字节；新版 {after.Length} 字节。") };
        try
        {
            var a = Decode(before);
            var b = Decode(after);
            if (a.SequenceEqual(b))
                return new[] { new Line(' ', "文本内容相同，只存在换行符或编码标记差异。") };
            int head = 0, tail = 0;
            while (head < a.Length && head < b.Length && a[head] == b[head]) head++;
            while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
            var result = new List<Line>();
            if (head > 3) result.Add(new(' ', $"… 省略 {head - 3} 行未修改内容 …"));
            for (int x = Math.Max(0, head - 3); x < head; x++) result.Add(new(' ', a[x]));
            int m = a.Length - head - tail, n = b.Length - head - tail;
            if ((long)(m + 1) * (n + 1) > 1_000_000 || m + n > 1600)
            {
                for (int x = 0; x < Math.Min(300,m); x++) result.Add(new('-', a[head+x]));
                if (m > 300) result.Add(new(' ', $"… 省略 {m - 300} 行旧内容 …"));
                for (int y = 0; y < Math.Min(300,n); y++) result.Add(new('+', b[head+y]));
                if (n > 300) result.Add(new(' ', $"… 省略 {n - 300} 行新内容 …"));
            }
            else
            {
                var lengths = new int[m + 1, n + 1];
                for (int x = m - 1; x >= 0; x--)
                    for (int y = n - 1; y >= 0; y--)
                        lengths[x,y] = a[head+x] == b[head+y] ? 1 + lengths[x+1,y+1] : Math.Max(lengths[x+1,y], lengths[x,y+1]);
                int x0 = 0, y0 = 0;
                while (x0 < m || y0 < n)
                {
                    if (x0 < m && y0 < n && a[head+x0] == b[head+y0])
                        { result.Add(new(' ', a[head+x0])); x0++; y0++; }
                    else if (x0 < m && (y0 == n || lengths[x0+1,y0] >= lengths[x0,y0+1]))
                        result.Add(new('-', a[head+x0++]));
                    else result.Add(new('+', b[head+y0++]));
                }
            }
            for (int x = 0; x < Math.Min(3,tail); x++) result.Add(new(' ', a[a.Length-tail+x]));
            if (tail > 3) result.Add(new(' ', $"… 省略 {tail - 3} 行未修改内容 …"));
            return result;
        }
        catch (DecoderFallbackException)
        {
            return new[] { new Line(' ', "文件不是 UTF-8 文本，无法内嵌展示。") };
        }
    }

    internal static FrameworkElement Preview(FileEdit edit)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
        var mono = (FontFamily)Application.Current.FindResource("MonoFont");
        var muted = (Brush)Application.Current.FindResource("InkMuted");
        var red = new SolidColorBrush(Color.FromRgb(255,236,236));
        var green = new SolidColorBrush(Color.FromRgb(229,247,235));
        var darkRed = new SolidColorBrush(Color.FromRgb(135,27,36));
        var darkGreen = new SolidColorBrush(Color.FromRgb(21,92,45));
        foreach (var line in Lines(edit.Before!, edit.After!))
        {
            var text = line.Text.Length > 2400 ? line.Text[..2400] + " …（此行已截断）" : line.Text;
            panel.Children.Add(new TextBlock { Text = $"{line.Sign} {text}",
                FontFamily = mono, FontSize = 12,
                Padding = new Thickness(9,2,9,2), TextWrapping = TextWrapping.Wrap,
                Background = line.Sign == '-' ? red : line.Sign == '+' ? green : Brushes.Transparent,
                Foreground = line.Sign == '-' ? darkRed : line.Sign == '+' ? darkGreen : muted });
        }
        var frame = new Border { Style = (Style)Application.Current.FindResource("CardShell"),
            Background = (Brush)Application.Current.FindResource("Surface"),
            CornerRadius = (CornerRadius)Application.Current.FindResource("InsetRadius"),
            Padding = new Thickness(3, 1, 3, 1), Margin = new Thickness(0, 3, 0, 0) };
        frame.Child = new ScrollViewer { Content = panel, MaxHeight = 290, PanningMode = PanningMode.VerticalOnly,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        return frame;
    }
}
