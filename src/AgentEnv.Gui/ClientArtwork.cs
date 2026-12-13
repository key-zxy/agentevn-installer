using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace AgentEnv;

internal static class ClientArtwork
{
    internal static FrameworkElement Create(ClientAdapter adapter)
    {
        var frame = new Border { Width = 42, Height = 42, Margin = new Thickness(0, 0, 9, 0) };
        BitmapImage? bitmap = null;
        if (adapter.BuiltIn)
        {
            using var stream = typeof(ClientAdapters).Assembly.GetManifestResourceStream(adapter.Logo!)
                ?? throw new InvalidOperationException($"模块缺少官方图标：{adapter.Id}");
            bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            if (bitmap.PixelWidth == 0 || bitmap.PixelHeight == 0)
                throw new InvalidOperationException($"无法加载客户端的官方图标：{adapter.Id}");
        }
        else if (adapter.Logo is { } logo)
        {
            try
            {
                using var stream = File.OpenRead(logo);
                if (stream.Length is > 0 and <= 2_000_000 && stream.ReadByte() == 137 && stream.ReadByte() == 80 &&
                    stream.ReadByte() == 78 && stream.ReadByte() == 71)
                {
                    stream.Position = 0;
                    var local = new BitmapImage();
                    local.BeginInit();
                    local.CacheOption = BitmapCacheOption.OnLoad;
                    local.DecodePixelWidth = 96;
                    local.StreamSource = stream;
                    local.EndInit();
                    if (local.PixelWidth > 0 && local.PixelHeight > 0) bitmap = local;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
            { /* an optional local image must not block deployment */ }
        }
        if (bitmap == null)
        {
            frame.SetResourceReference(Border.BackgroundProperty, "Surface");
            frame.CornerRadius = new CornerRadius(9);
            frame.Child = new TextBlock { Text = adapter.Label[..1].ToUpperInvariant(), FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            return frame;
        }
        bitmap.Freeze();
        var icon = new Image {
            Source = bitmap, Width = 32, Height = 32, Stretch = System.Windows.Media.Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(icon, adapter.Label + " 图标");
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(icon, System.Windows.Media.BitmapScalingMode.HighQuality);
        frame.Child = icon;
        return frame;
    }
}