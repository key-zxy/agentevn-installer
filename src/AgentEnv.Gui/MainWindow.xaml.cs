
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace AgentEnv;

public partial class MainWindow : Window
{
    private IReadOnlyDictionary<string, ClientAdapter> _adapters = ClientAdapters.BuiltIns;
    private bool _clientReady;
    private readonly WizardState _wizard = new();
    private SourceCatalog? _sourceCatalog;
    internal Task Initialization { get; }

    private static readonly string[] Steps = { "岗位", "客户端", "公共能力", "岗位能力", "可选能力", "检查与确认", "安装结果" };
    private sealed record CapabilitySection(CapabilityKind Kind, string Title, string Subtitle, string Icon,
        string Ink, string Tint, string Outline, int Count, Capability[] Items)
    {
        public bool IsExpanded { get; set; } = true;
        public bool UseCompactCard { get; init; }

        internal static CapabilitySection Create(CapabilityKind kind, Capability[] items, int? count = null) => kind switch
        {
            CapabilityKind.Spec => new(kind, "Spec · 规范", "项目约定、流程和验收标准",
                "M3,1 H10 L14,5 V15 H3 Z M10,1 V5 H14 M5,8 H11 M5,11 H11",
                "#1D4ED8", "#EFF6FF", "#DBEAFE", count ?? items.Length, items),
            CapabilityKind.Skill => new(kind, "Skill · 技能", "让 AI 按既定步骤完成一类工作",
                "M8,1 L9.8,6.2 L15,8 L9.8,9.8 L8,15 L6.2,9.8 L1,8 L6.2,6.2 Z",
                "#6D28D9", "#F5F3FF", "#E9D5FF", count ?? items.Length, items),
            CapabilityKind.Mcp => new(kind, "MCP · 工具服务", "给 AI 客户端接入可调用的外部工具",
                "M5,1 V5 M11,1 V5 M3,5 H13 V8 C13,11 10,12 8,12 C6,12 3,11 3,8 Z M8,12 V15",
                "#047857", "#ECFDF5", "#D1FAE5", count ?? items.Length, items),
            CapabilityKind.Tool => new(kind, "Tool · 项目工具", "项目提供的脚本或 CLI，由使用者另行准备和运行",
                "M1,3 H15 V13 H1 Z M4,6 L6,8 L4,10 M8,10 H12",
                "#B45309", "#FFFBEB", "#FDE68A", count ?? items.Length, items),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }
    private sealed record InventoryRowItem(string Title, string Id, string Action, string Ink, string Tint, string Outline);
    private sealed record LogRowItem(string Tag, string Text, string Ink, string TextInk, string BadgeBg, string BadgeBorder, string RowBg);
    private sealed record ToolSetupRowItem(
        string Id, string StatusTag, string Title, string Detail,
        string BadgeBg, string BadgeBorder, string BadgeInk,
        string RowBg, string RowBorder, string TitleInk, string DetailInk)
    {
        public Visibility DetailVisibility => string.IsNullOrWhiteSpace(Detail) ? Visibility.Collapsed : Visibility.Visible;
    }

    private readonly List<ToolSetupRowItem> _setupRows = new();

    private static string CleanSetupTitle(string label)
    {
        var trimmed = (label ?? "").Trim();
        return trimmed.StartsWith("初始化 ", StringComparison.Ordinal) ? trimmed["初始化 ".Length..].Trim() : trimmed;
    }

    private static string CompactSuccessDetail(string? message)
    {
        var text = (message ?? "").Trim();
        if (text.Length == 0 || text is "初始化完成。" or "初始化完成") return "已完成";
        if (text.StartsWith("初始化完成。", StringComparison.Ordinal))
            text = text["初始化完成。".Length..].Trim();
        else if (text.StartsWith("初始化完成", StringComparison.Ordinal))
            text = text["初始化完成".Length..].Trim('：', ':', ' ', '。');
        return text.TrimEnd('。');
    }

    private static ToolSetupRowItem MakeToolSetupRow(string id, string label, string state, string detail)
    {
        var title = CleanSetupTitle(label);
        return state switch
        {
            "ok" => new(id, "成功", title, CompactSuccessDetail(detail),
                "#ECFDF5", "#A7F3D0", "#047857",
                "#F4FDF9", "#D1FAE5", "#065F46", "#047857"),
            "running" => new(id, "进行中", title, string.IsNullOrWhiteSpace(detail) ? "正在初始化…" : detail,
                "#EFF6FF", "#93C5FD", "#2563EB",
                "#F4F8FF", "#DBEAFE", "#1E3A8A", "#2563EB"),
            _ => new(id, "失败", title, string.IsNullOrWhiteSpace(detail) ? "初始化失败，请查看详细日志。" : detail.Trim(),
                "#FEF2F2", "#FCA5A5", "#B91C1C",
                "#FFF5F5", "#FECACA", "#991B1B", "#991B1B")
        };
    }

    private void UpsertToolSetupRow(ToolSetupRowItem item)
    {
        var idx = _setupRows.FindIndex(r => r.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _setupRows[idx] = item;
        else _setupRows.Add(item);
        RefreshToolSetupView();
    }

    private void ClearToolSetupRows()
    {
        _setupRows.Clear();
        RefreshToolSetupView();
    }

    private void RefreshToolSetupView()
    {
        ToolSetupRows.ItemsSource = _setupRows.ToArray();
        ToolSetupStatus.Text = string.Join(Environment.NewLine, _setupRows.Select(r =>
            string.IsNullOrWhiteSpace(r.Detail) ? $"[{r.StatusTag}] {r.Title}" : $"[{r.StatusTag}] {r.Title}：{r.Detail}"));
    }

    private void SetLogLines(IEnumerable<string> lines, bool isError = false)
    {
        var items = new List<LogRowItem>();
        foreach (var raw in lines)
        {
            var line = raw?.Trim() ?? "";
            if (line.Length == 0) continue;
            if (isError || line.StartsWith("移除 ", StringComparison.Ordinal) || line.StartsWith("删除 ", StringComparison.Ordinal) ||
                line.Contains("失败", StringComparison.Ordinal) || line.Contains("错误", StringComparison.Ordinal))
            {
                var (tag, body) = SplitLog(line, isError ? "错误" : "移除");
                items.Add(new(tag, body, "#B91C1C", "#991B1B", "#FEF2F2", "#FECACA", "#FFF7F7"));
            }
            else if (line.StartsWith("新增 ", StringComparison.Ordinal) || line.StartsWith("恢复 ", StringComparison.Ordinal) ||
                line.StartsWith("通过", StringComparison.Ordinal))
            {
                var (tag, body) = SplitLog(line, "新增");
                items.Add(new(tag, body, "#047857", "#065F46", "#ECFDF5", "#A7F3D0", "#F4FDF9"));
            }
            else if (line.StartsWith("更新 ", StringComparison.Ordinal) || line.StartsWith("修改 ", StringComparison.Ordinal) ||
                line.StartsWith("保留", StringComparison.Ordinal) || line.StartsWith("跳过", StringComparison.Ordinal) ||
                line.StartsWith("需手工处理", StringComparison.Ordinal))
            {
                var (tag, body) = SplitLog(line, "更新");
                items.Add(new(tag, body, "#B45309", "#92400E", "#FFFBEB", "#FDE68A", "#FFFDF4"));
            }
            else
            {
                items.Add(new("信息", line, "#475569", "#334155", "#F1F5F9", "#E2E8F0", "Transparent"));
            }
        }
        LogRows.ItemsSource = items;
    }

    private static (string Tag, string Body) SplitLog(string line, string fallback)
    {
        foreach (var prefix in new[] { "新增", "更新", "修改", "移除", "删除", "恢复", "保留", "跳过" })
        {
            if (line.StartsWith(prefix + " ", StringComparison.Ordinal))
                return (prefix, line[(prefix.Length + 1)..].TrimStart());
        }
        if (line.StartsWith("需手工处理：", StringComparison.Ordinal))
            return ("提示", line["需手工处理：".Length..].TrimStart());
        return (fallback, line);
    }
    private Capability[] _common = Array.Empty<Capability>();
    private Capability[] _domain = Array.Empty<Capability>();
    private CapabilitySection[] _commonSections = Array.Empty<CapabilitySection>();
    private CapabilitySection[] _domainSections = Array.Empty<CapabilitySection>();

    private static CapabilitySection[] GroupCapabilities(Capability[] capabilities, bool compact = false) =>
        capabilities.GroupBy(item => item.Kind).OrderBy(group => group.Key)
            .Select(group =>
            {
                var section = CapabilitySection.Create(group.Key, group.ToArray());
                if (!compact) return section;
                var (title, subtitle) = group.Key switch
                {
                    CapabilityKind.Spec => ("团队规范", "让 AI 按团队的约定做事"),
                    CapabilityKind.Skill => ("工作技能", "让 AI 按固定步骤完成常见工作"),
                    CapabilityKind.Mcp => ("工具服务（MCP）", "让 AI 能调用项目或外部服务"),
                    CapabilityKind.Tool => ("项目工具", "随项目提供的辅助脚本和命令"),
                    _ => (section.Title, section.Subtitle)
                };
                return section with { Title = title, Subtitle = subtitle, IsExpanded = false, UseCompactCard = true };
            }).ToArray();
    private readonly Dictionary<string, CheckBox> _tools = new();
    private readonly Dictionary<(CapabilityKind Kind, string Id), (CheckBox Box, string Title)> _optional = new();
    private readonly string? _root;
    private readonly string? _localSource;
    private SharedEnvironment? _shared;
    private string SourceRoot => _shared?.Snapshot ?? _localSource ?? throw new InvalidOperationException("尚未选择环境来源。");
    private IReadOnlyDictionary<string,string> _copy = new Dictionary<string,string>();
    private string Copy(string key,string fallback) => _copy.TryGetValue(key,out var text) ? text : fallback;
    private readonly InstallState _previous = new();
    private string? _error;
    private bool _loaded, _readyToApply;
    private string _targetVersion = "";
    private string _commonVersion = "";
    private DeploymentPlan? _plan;
    private string? _previewPlanId;
    private bool _partialResult;
    private enum DeploymentOutcome { Running, Complete, Attention, Failed }
    private DeploymentOutcome _resultOutcome = DeploymentOutcome.Running;
    private int _appliedChanges, _resultFollowups;
    private SkillDeploySummary? _resultSkillSummary;
    private string? _resultError;
    private PortableTransaction? _shownReview;
    private sealed record ReviewChange(string Action, string Name);
    private static ToolSetupPlan[] AutomaticSetups(PortableTransaction plan) =>
        plan.ToolSetups.Where(setup => plan.Inventory.Any(item => item.Kind == CapabilityKind.Tool &&
            item.Id.Equals(setup.Id, StringComparison.OrdinalIgnoreCase) &&
            item.Dependencies.Any(dependency => dependency.Action is "install" or "install-if-missing"))).ToArray();
    private ToolSetupPlan[] _attemptedSetups = Array.Empty<ToolSetupPlan>();
    private ToolSetupPlan[] _failedSetups = Array.Empty<ToolSetupPlan>();
    private CancellationTokenSource? _toolSetupCts;
    private Action<string>? _sendToolSetupInput;
    private string? _activePromptUrl;
    private readonly List<(string Id, string Label, Func<string> Read)> _activeFormFields = new();
    private readonly Dictionary<string, CheckBox> _mcpChoices = new(StringComparer.OrdinalIgnoreCase);
    private string[] SelectedMcpOverrides() => _mcpChoices.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToArray();
    private bool McpChoicesChanged() => _plan != null &&
        !SelectedMcpOverrides().ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(_plan.OverrideMcp);
    private readonly Dictionary<string, CheckBox> _conflictChoices = new(StringComparer.OrdinalIgnoreCase);

    public MainWindow()
    {
        InitializeComponent();
        try
        {
            var origin = new DirectoryInfo(App.OriginDirectory);
            if (SharedEnvironment.IsNetworkPath(origin.FullName))
                throw new InvalidOperationException("请先把 EXE 放到本地项目，再在界面输入共享路径。不能直接在网络盘上部署。");
            _localSource = PortableEngine.FindRoot(origin.FullName);
            _root = _localSource ?? (origin.Name.Equals("agentenv", StringComparison.OrdinalIgnoreCase)
                ? origin.Parent?.FullName : origin.FullName);
            if (_root == null) throw new InvalidOperationException("没有识别到本地项目目录。");
            _adapters = ClientAdapters.Load(_root);
            _previous = PortableEngine.GetState(_root, _adapters);
            BuildClientCards();
            _clientReady = true;
            var preferred = _adapters.Values.FirstOrDefault(a => a.Preferred)?.Id ?? _adapters.Values.FirstOrDefault()?.Id;
            var remembered = _previous.Tools.Where(_tools.ContainsKey).ToArray();
            var configured = _adapters.Values.Where(a => a.Mcp.Length > 0 && File.Exists(Path.Combine(_root, a.Mcp)) ||
                a.Skills.Length > 0 && Directory.Exists(Path.Combine(_root, a.Skills))).Select(a => a.Id).ToArray();
            foreach (var tool in _tools)
                tool.Value.IsChecked = remembered.Length > 0 ? remembered.Contains(tool.Key) :
                    configured.Length == 1 ? tool.Key == configured[0] : tool.Key == preferred;
            if (_localSource == null)
            {
                _error = "没有找到随附环境包。填写局域网共享路径后即可继续。";

                SourcePanel.SelectedIndex = 1;
                RoleDetails.IsExpanded = true;
            }
        }
        catch (Exception ex) { _error = ex.Message; }
        _loaded = true;
        ShowStep(Step.Role);
        Initialization = _clientReady && _localSource != null ? LoadLocalAsync(initial: true) : Task.CompletedTask;
    }

    private void BuildClientCards()
    {
        foreach (var client in _adapters.Values.OrderByDescending(item => item.Preferred))
        {
            var row = new DockPanel();
            row.Children.Add(ClientArtwork.Create(client));
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock { Text = client.Label, FontWeight = FontWeights.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap });
            var caption = client.Mcp.Length > 0 ? client.Mcp : "可配置规则和技能";
            labels.Children.Add(new TextBlock { Text = caption,
                Style = (Style)FindResource(client.Mcp.Length > 0 ? "IdentifierText" : "Secondary"), FontSize = 11, Margin = new Thickness(0, 2, 0, 0) });
            row.Children.Add(labels);
            var select = new CheckBox { Style = (Style)FindResource("OptionCard"), Content = row };
            System.Windows.Automation.AutomationProperties.SetName(select, client.Label);
            select.Checked += Changed;
            select.Unchecked += Changed;
            _tools.Add(client.Id, select);
            ToolsPanel.Children.Add(select);
        }
    }

    // Apply a fully validated catalog on the UI thread; invalid sources never replace the active source.
    private void SetSource(SharedEnvironment? shared, SourceCatalog catalog)
    {
        var selected = _wizard.Role?.Id ?? _previous.Role;
        var previousShare = _shared;
        _shared = shared;
        _sourceCatalog = catalog;
        _copy = catalog.Labels;
        Title = BrandTitle.Text = Copy("title", "AgentEnv 环境部署器");
        LoadBrandLogo();
        RolesPanel.Children.Clear();
        foreach (var role in catalog.Roles)
        {
            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            label.Children.Add(new TextBlock { Text = role.Label, FontWeight = FontWeights.SemiBold, FontSize = 15, TextWrapping = TextWrapping.Wrap });
            if (_copy.TryGetValue($"roleHint.{role.Id}", out var hint))
                label.Children.Add(new TextBlock { Text = hint, FontSize = 12, TextWrapping = TextWrapping.Wrap,
                    Style = (Style)FindResource("Secondary"), Margin = new Thickness(0, 4, 0, 0) });
            var radio = new RadioButton {
                Content = label, GroupName = "DeploymentRole", Tag = role, Style = (Style)FindResource("OptionCard"), Margin = new Thickness(0, 0, 0, 10)
            };
            System.Windows.Automation.AutomationProperties.SetName(radio, role.Label);
            radio.Checked += RoleSelected;
            RolesPanel.Children.Add(radio);
        }
        var nextRole = RolesPanel.Children.OfType<RadioButton>()
            .FirstOrDefault(r => ((RoleDefinition)r.Tag).Id == selected) ?? (RadioButton)RolesPanel.Children[0];
        nextRole.IsChecked = true;
        if (!ReferenceEquals(previousShare, shared)) previousShare?.Dispose();
    }

    private bool SourceTabMatches => SourcePanel.SelectedIndex == (_shared == null ? 0 : 1);

    private void SelectSourceTab(object sender, SelectionChangedEventArgs e)
    {
        if (!_loaded || _wizard.Step != Step.Role || !ReferenceEquals(e.Source, SourcePanel)) return;
        if (!SourceTabMatches)
            SourceMessage.Text = SourcePanel.SelectedIndex == 1 ? "读取并校验成功后才会切换到远端。" :
                _localSource == null ? "此项目没有随附环境包。" : "点击「使用本地环境」后切回随附环境。";
        else SourceMessage.Text = "";
        Render();
    }

    private async void ReadShared(object sender, RoutedEventArgs e)
    {
        if (_wizard.IsBusy || !_clientReady || _root == null || _wizard.Step != Step.Role || SourcePanel.SelectedIndex != 1) return;
        var path = SharedPath.Text;
        var owner = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        _wizard.IsBusy = true;
        SourceMessage.Text = "正在读取共享环境并校验文件…";
        Render();
        SharedEnvironment? staged = null;
        try
        {
            staged = await Task.Run(() => SharedEnvironment.Read(path, owner));
            var snapshot = staged.Snapshot;
            var catalog = await Task.Run(() => SourceCatalog.Load(snapshot, _root, _adapters, local: false));
            SetSource(staged, catalog);
            SourceMessage.Text = "已读取。后续检查使用本次本地副本；网盘更新后，可再次读取刷新。";
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_shared, staged)) staged?.Dispose();
            SourceMessage.Text = ex is OperationCanceledException ? ex.Message : "读取失败，未切换来源：" + ex.Message +
                (ex is IOException or UnauthorizedAccessException ? "。请先在资源管理器确认共享路径和当前 Windows 账号有读取权限。" : "");
        }
        finally { _wizard.IsBusy = false; Render(); }
    }

    private async void UseLocal(object sender, RoutedEventArgs e)
    {
        if (_clientReady && _wizard.Step == Step.Role && SourcePanel.SelectedIndex == 0) await LoadLocalAsync();
    }

    private async Task LoadLocalAsync(bool initial = false)
    {
        if (_wizard.IsBusy || _localSource == null || _root == null) return;
        _wizard.IsBusy = true;
        SourceMessage.Text = "正在校验随附环境…";
        Render();
        try
        {
            var catalog = await Task.Run(() => SourceCatalog.Load(_localSource, _root, _adapters));
            SetSource(null, catalog);
            SourceMessage.Text = initial ? "" : "已切回本地环境。";
        }
        catch (Exception ex)
        {
            if (initial)
            {
                _error = ex.Message;
                RoleDetails.IsExpanded = true;

            }
            SourceMessage.Text = "未切换来源：" + ex.Message;
        }
        finally { _wizard.IsBusy = false; Render(); }
    }

    private async void CheckEnvironment(object sender, RoutedEventArgs e)
    {
        if (_wizard.IsBusy || _root == null) return;
        _wizard.IsBusy = true;
        var root = _root;

        var source = _shared?.Snapshot;
        var role = _wizard.Role?.Id;
        var clients = SelectedTools();
        var oldStatus = Status.Text;
        EnvironmentReport report;
        Status.Text = "正在检查当前环境（只读）…";
        Render();
        try { report = await CliBridge.DoctorAsync(root, source, role, clients); }
        catch (Exception)
        {
            report = new("本地项目", new[] { new HealthRow(Health.Unknown, "没有完成体检",
                "无法安全读取本地部署记录或项目文件。没有修改项目。") });
        }
        finally
        {
            _wizard.IsBusy = false;
            Status.Text = oldStatus;
            Render();
        }
        new EnvironmentReportWindow(report, root) { Owner = this }.ShowDialog();
    }

    private bool _brandIntroPlayed;

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        if (_brandIntroPlayed) return;
        _brandIntroPlayed = true;
        if (DefaultBrandGlyph.Visibility != Visibility.Visible || !SystemParameters.ClientAreaAnimation)
            return;

        var duration = new Duration(TimeSpan.FromMilliseconds(320));
        BrandPromptOffset.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty,
            new DoubleAnimation(-13, 0, duration) { DecelerationRatio = 0.85, FillBehavior = FillBehavior.Stop });
        BrandPrompt.BeginAnimation(OpacityProperty,
            new DoubleAnimation(0.12, 1, duration) { DecelerationRatio = 0.55, FillBehavior = FillBehavior.Stop });
    }

    private static bool IsDefaultBrandLogo(Stream stream)
    {
        var embedded = Application.GetResourceStream(new Uri("Branding/AgentEnv.png", UriKind.Relative));
        if (embedded == null) return false;
        using var reference = embedded.Stream;
        if (stream.Length != reference.Length) return false;
        // If the project ships the stock PNG, keep the animated vector glyph instead.
        try
        {
            Span<byte> current = stackalloc byte[512];
            Span<byte> expected = stackalloc byte[512];
            long remaining = stream.Length;
            while (remaining > 0)
            {
                int length = (int)Math.Min(current.Length, remaining);
                stream.ReadExactly(current[..length]);
                reference.ReadExactly(expected[..length]);
                if (!current[..length].SequenceEqual(expected[..length])) return false;
                remaining -= length;
            }
            return true;
        }
        finally { stream.Position = 0; }
    }

    private void LoadBrandLogo()
    {
        try
        {
            BrandLogo.Source = null;
            BrandLogo.Visibility = Visibility.Collapsed;
            DefaultBrandGlyph.Visibility = Visibility.Visible;
            var logo = PortableEngine.FindInstallerLogo(SourceRoot);
            if (logo == null) return;
            using var stream = File.OpenRead(logo);
            if (stream.Length == 0 || stream.Length > 2_000_000 || IsDefaultBrandLogo(stream)) return;
            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.DecodePixelWidth = 124;
            bitmap.EndInit();
            bitmap.Freeze();
            BrandLogo.Source = bitmap;
            BrandLogo.Visibility = Visibility.Visible;
            DefaultBrandGlyph.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            // Optional project branding must never block deployment.
        }
    }

    private void RoleSelected(object sender, RoutedEventArgs e)
    {
        if (_root == null || sender is not RadioButton { Tag: RoleDefinition r }) return;
        _wizard.Role = r;
        try
        {
            _error = null;
            var catalog = _sourceCatalog ?? throw new InvalidOperationException("尚未读取环境来源。");
            var info = catalog.Capabilities[r.Id];
            _targetVersion = r.Version;
            _commonVersion = catalog.CommonVersion;
            (_common, _domain) = (info.Common, info.Domain);
            _commonSections = GroupCapabilities(_common, compact: true);
            _domainSections = GroupCapabilities(_domain, compact: true).Select(section => section.Kind == CapabilityKind.Spec
                ? section with { Title = "岗位规范", Subtitle = "当前岗位的工作约定和验收标准" } : section).ToArray();
            _optional.Clear();
            SkillsPanel.Children.Clear();
            var selectedClients = SelectedTools();
            foreach (var section in GroupCapabilities(info.Optional.Select(item => item.Card).ToArray(), compact: true))
            {
                var cards = info.Optional.Where(item => item.Card.Kind == section.Kind);
                var groupBlock = new StackPanel { Margin = new Thickness(0, 0, 0, 8), Tag = section.Kind };
                groupBlock.Children.Add(new ContentControl {
                    Content = section, ContentTemplate = (DataTemplate)FindResource("FlatCategoryHeader"),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false
                });
                var choices = new StackPanel();
                groupBlock.Children.Add(choices);
                SkillsPanel.Children.Add(groupBlock);
                foreach (var option in cards)
                {
                    var (id, card) = option;
                    var row = new StackPanel();
                    var titleLine = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                    titleLine.Children.Add(new TextBlock { Text = card.Title, FontWeight = FontWeights.SemiBold, FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
                    titleLine.Children.Add(new Border {
                        Background = (System.Windows.Media.Brush)FindResource("Paper"),
                        BorderBrush = (System.Windows.Media.Brush)FindResource("Hairline"),
                        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4),
                        Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock { Text = card.OriginalName ?? id, FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"),
                            Foreground = (System.Windows.Media.Brush)FindResource("InkMuted"), FontSize = 10.5 }
                    });
                    row.Children.Add(titleLine);
                    row.Children.Add(new TextBlock { Text = card.Description, Style = (Style)FindResource("Secondary"),
                        FontSize = 12, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap });
                    var detailContent = new StackPanel { Margin = new Thickness(28, 4, 6, 2) };
                    detailContent.Children.Add(new TextBlock { Text = card.OriginalName ?? id,
                        Style = (Style)FindResource("IdentifierText"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed });
                    detailContent.Children.Add(new ContentControl { Content = card,
                        ContentTemplate = (DataTemplate)FindResource("CapabilityAccessories"),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false });
                    var hasExtra = (card.Dependencies is { Length: > 0 }) || card.SetupDescription != null;
                    var remembered = card.Kind switch
                    {
                        CapabilityKind.Tool => _previous.OptionalTools,
                        CapabilityKind.Mcp => _previous.OptionalMcp,
                        _ => _previous.Optional
                    };
                    var existing = (_previous.Role == r.Id && remembered.Contains(id, StringComparer.OrdinalIgnoreCase)) ||
                        (card.Kind == CapabilityKind.Skill && selectedClients.Any(client => catalog.InstalledSkills.Contains((client, id))));
                    var box = new CheckBox { Content = row, IsChecked = existing,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Center };
                    var details = new Expander { Header = box, Content = detailContent, Tag = hasExtra ? id : null,
                        Style = (Style)FindResource("CapabilityDetailsArrow") };
                    System.Windows.Automation.AutomationProperties.SetName(details, $"展开或收起 {card.Title} 的详情");
                    choices.Children.Add(new Border {
                        Background = (System.Windows.Media.Brush)FindResource("SubSurface"),
                        BorderBrush = (System.Windows.Media.Brush)FindResource("Hairline"),
                        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7),
                        Margin = new Thickness(0, 0, 0, 6), Padding = new Thickness(8, 5, 8, 6), Child = details });
                    System.Windows.Automation.AutomationProperties.SetName(box, card.Title);
                    System.Windows.Automation.AutomationProperties.SetHelpText(box, $"{id}。{card.Description}");
                    box.Checked += Changed;
                    box.Unchecked += Changed;
                    _optional.Add((card.Kind, id), (box, card.Title));

                }
            }
        }
        catch (Exception ex) { _error = ex.Message; }
        if (_loaded) Render();
    }

    private void Changed(object sender, RoutedEventArgs e) { if (_loaded) Render(); }

    private string[] SelectedTools() => _tools.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToArray();

    private void ShowStep(Step number)
    {
        _wizard.Step = number;
        Status.Text = "";
        Render();
        BodyScroll.ScrollToTop();
    }

    private void Render()
    {
        StepLabel.Text = _wizard.Step switch {
            Step.Role => "1 / 2 · 选择环境",
            Step.Review => "2 / 2 · 确认安装",
            Step.Result => _wizard.IsBusy ? "安装中" : "安装结果",
            _ => Steps[(int)_wizard.Step]
        };
        UpdateHeaderStepper();
        StepDots.Visibility = Visibility.Collapsed;
        ConfigurePage.Visibility = _wizard.Step < Step.Review ? Visibility.Visible : Visibility.Collapsed;
        RolePage.Visibility = _wizard.Step == Step.Role ? Visibility.Visible : Visibility.Collapsed;
        RoleDetailsCard.Visibility = _wizard.Step == Step.Role ? Visibility.Visible : Visibility.Collapsed;
        ClientOptionsCard.Visibility = _wizard.Step is Step.Role or Step.Client && _clientReady ? Visibility.Visible : Visibility.Collapsed;
        ClientPage.Visibility = ClientOptionsCard.Visibility;
        CorePage.Visibility = _wizard.Step is Step.Common or Step.Domain ? Visibility.Visible : Visibility.Collapsed;
        CustomOptionsCard.Visibility = (_wizard.Step == Step.Role && _optional.Count > 0) || _wizard.Step == Step.Optional
            ? Visibility.Visible : Visibility.Collapsed;
        SkillPage.Visibility = CustomOptionsCard.Visibility;
        ClientPage.IsEnabled = SkillPage.IsEnabled = !_wizard.IsBusy && SourceTabMatches;
        ReportPage.Visibility = _wizard.Step >= Step.Review ? Visibility.Visible : Visibility.Collapsed;
        AdvancedReview.Visibility = _wizard.Step == Step.Review ? Visibility.Visible : Visibility.Collapsed;
        AdvancedReviewDetails.Header = "部署变更";
        var capabilities = _wizard.Step == Step.Common ? _common : _domain;
        var sections = _wizard.Step == Step.Common ? _commonSections : _domainSections;
        if (!ReferenceEquals(CoreCapabilities.ItemsSource, sections)) CoreCapabilities.ItemsSource = sections;
        var isDomain = _wizard.Step == Step.Domain;
        DomainRoleBadge.Visibility = isDomain && _wizard.Role != null ? Visibility.Visible : Visibility.Collapsed;
        DomainRoleText.Text = _wizard.Role == null ? "" : $"当前岗位：{_wizard.Role.Label}";
        CoreCount.Visibility = capabilities.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        CoreCount.Text = isDomain ? "这个岗位没有额外能力，可以直接继续。" : "没有公共能力，可以直接继续。";
        (PageTitle.Text, PageDescription.Text) = _wizard.Step switch {
            Step.Role => (Copy("roleTitle","选择你的岗位"), Copy("roleDescription","选择岗位，安装器会准备对应的团队环境。")),
            Step.Client => (Copy("clientTitle","选择 AI 客户端"), Copy("clientDescription","勾选你平时用的工具，可以多选。")),
            Step.Common => (Copy("commonTitle","公共能力"), Copy("commonDescription","所有岗位都会配置这些能力，不用勾选。")),
            Step.Domain => (Copy("domainTitle","岗位专属能力"), Copy("domainDescription","这里只显示当前岗位独有的能力，不重复列出公共能力。").Replace("{role}",_wizard.Role?.Label ?? "",StringComparison.Ordinal)),
            _ => (Copy("optionalTitle","可选能力"), Copy("optionalDescription","按需勾选，不选也可以继续。"))
        };
        var roleVersion = _wizard.Role == null ? "" : PortableEngine.InstalledRoleVersion(_previous,_wizard.Role.Id);
        var installedCommon = PortableEngine.InstalledCommonVersion(_previous);
        var upgrade = PortableEngine.IsUpgrade(roleVersion, _targetVersion) ||
            PortableEngine.IsUpgrade(installedCommon, _commonVersion);
        var switchingRole = _wizard.Role != null && _previous.Role.Length != 0 && _previous.Role != _wizard.Role.Id;
        static string Unknown(string value, string label) => value.Length == 0 ? label : value;
        var roleLocal = Unknown(roleVersion, "未部署") + (switchingRole && roleVersion.Length > 0 ? "（上次部署）" : "");
        var sourceLabel = _shared == null ? (_localSource == null ? "未选择" : "随附环境") : _shared.DisplayPath;
        SourcePanel.IsEnabled = !_wizard.IsBusy && _clientReady;
        LocalSourceHint.Text = _localSource == null ? "未发现随附环境。可以切到远端读取团队共享。" :
            "从本项目随附的 env-* 目录读取。";
        if (!SourceTabMatches) sourceLabel += "（尚未切换）";
        CurrentSource.Text = _shared == null ? "" : "当前远端：" + _shared.DisplayPath;
        CurrentSource.Visibility = _shared == null ? Visibility.Collapsed : Visibility.Visible;
        RoleSourceBadge.Text = _wizard.IsBusy ? "读取中" : !SourceTabMatches ? "尚未切换" :
            _shared != null ? "远端" : _sourceCatalog != null ? "本地" : "未读取";
        RoleProblem.Text = _error == null ? "" : _localSource == null && _clientReady
            ? "未找到本地环境，请在「来源与版本」读取团队共享。" : _error;
        RoleProblem.Visibility = RoleProblem.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SharedPath.IsEnabled = !_wizard.IsBusy && _clientReady;
        ReadSharedButton.IsEnabled = !_wizard.IsBusy && _clientReady;
        UseLocalButton.Visibility = _shared != null && _localSource != null ? Visibility.Visible : Visibility.Collapsed;
        UseLocalButton.IsEnabled = !_wizard.IsBusy;
        RolesPanel.IsEnabled = !_wizard.IsBusy && SourceTabMatches;
        DoctorButton.IsEnabled = !_wizard.IsBusy && _root != null;
        ResultDoctorButton.IsEnabled = !_wizard.IsBusy && _root != null;
        RenderResult();
        RoleProjectInfo.Text = _error == null ? $"{_root}\n" +
            $"岗位环境　{roleLocal} → {Unknown(_targetVersion,"未指定")}\n" +
            $"公共环境　{Unknown(installedCommon,"未部署")} → {Unknown(_commonVersion,"未指定")}\n" +

            (_previous.Incomplete ? "\n上次只部署了部分内容；版本显示为最近一次完整部署。" : "") : 
            (_root == null ? _error : $"本地部署目标：{_root}\n{_error}");


        var selected = SelectedTools();
        ClientCount.Text = selected.Length == 0 ? "请至少选一个" : $"已选 {selected.Length} 个";
        var clientNames = string.Join("、", selected.Select(id => _adapters[id].Label));
        ClientOptionsHeader.Text = selected.Length == 0 ? "AI 客户端" : $"AI 客户端 · {clientNames}";
        CustomOptionsHeader.Text = "可选能力";
        OptionalSummary.Visibility = OptionalNote.Visibility = _optional.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OptionalEmpty.Visibility = _optional.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SkillCount.Text = $"已选 {_optional.Count(s => s.Value.Box.IsChecked == true)} / {_optional.Count} 项";
        if (_plan != null)
            Summary.Text = $"岗位  {_wizard.Role?.Label ?? _plan.Role}\n项目  {_plan.Root}\n来源  {sourceLabel}\n客户端  {string.Join("、", _adapters.Values.Where(c => _plan.Tools.Contains(c.Id)).Select(c => c.Label))}" ;
        ReviewAtGlance.Visibility = _wizard.Step == Step.Review && _plan != null ? Visibility.Visible : Visibility.Collapsed;
        ReviewTarget.Text = $"{_wizard.Role?.Label ?? _plan?.Role}  ·  {clientNames}";
        ReviewProject.Text = _plan == null ? "" : $"部署到 {_plan.Root}";
        CapabilityInventoryCard.Visibility = _wizard.Step >= Step.Review && CapabilityInventoryRows.Children.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ReviewVersions.Text = $"岗位环境：{roleLocal} → {Unknown(_targetVersion,"未指定")}\n公共环境：{Unknown(installedCommon,"未部署")} → {Unknown(_commonVersion,"未指定")}";
        Impact.Text = "只配置此项目。MCP 不会启动，也不会提交 SVN。";
        BackButton.Visibility = _wizard.Step == Step.Role ? Visibility.Collapsed : Visibility.Visible;
        BackButton.IsEnabled = !_wizard.IsBusy;
        BackButton.Content = _wizard.Step == Step.Result ? "修改选择" : "返回";
        InventoryPanel.Visibility = _wizard.Step == Step.Review && InventoryGroups.Children.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ToolSetupPanel.Visibility = _wizard.Step == Step.Result && _attemptedSetups.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        RetryToolSetupButton.Visibility = _wizard.Step == Step.Result && _failedSetups.Length > 0 && !_wizard.IsBusy
            ? Visibility.Visible : Visibility.Collapsed;
        McpOverridePanel.Visibility = _wizard.Step == Step.Review && _mcpChoices.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        OnlineNotice.Visibility = Visibility.Collapsed;
        SafeArea.Visibility = _wizard.Step == Step.Review && SafeRows.HasItems ? Visibility.Visible : Visibility.Collapsed;
        NoReviewChanges.Visibility = _wizard.Step == Step.Review && _shownReview is { } reviewState &&
            !SafeRows.HasItems && InventoryGroups.Children.Count == 0 && reviewState.Conflicts.Count == 0 &&
            reviewState.Manual.Count == 0 && reviewState.McpOverrides.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ConflictArea.Visibility = _wizard.Step == Step.Review && _conflictChoices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ManualArea.Visibility = ManualRows.Children.Count > 0 &&
            (_wizard.Step == Step.Review || (_wizard.Step == Step.Result && _partialResult))
            ? Visibility.Visible : Visibility.Collapsed;
        LogCard.Visibility = _wizard.Step == Step.Result || (_wizard.Step == Step.Review && !_readyToApply && !_wizard.IsBusy)
            ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.Visibility = _wizard.Step == Step.Result && !_wizard.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        ProgressCard.Visibility = _wizard.IsBusy && _wizard.Step >= Step.Review ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = ProgressCard.Visibility;
        NextButton.Content = _wizard.Step switch {
            Step.Role or Step.Optional => "检查并继续", Step.Review when _wizard.IsBusy => "检查中",
            Step.Review when McpChoicesChanged() => "检查所选 MCP 替换",
            Step.Review when _readyToApply && _shownReview is { } review &&
                (review.Manual.Count > 0 || _conflictChoices.Values.Any(x => x.IsChecked != true)) =>
                    ReadyCount(review) > 0 ? $"部署可用的 {ReadyCount(review)} 项" :
                        "保留本机并完成",
            Step.Review when _readyToApply => switchingRole ? "切换岗位部署" : upgrade ? "开始升级" : "开始部署",
            Step.Review => "重新检查",
            Step.Result when _wizard.IsBusy => _resultOutcome == DeploymentOutcome.Running ? "部署中" : "请稍候",
            Step.Result when _resultOutcome == DeploymentOutcome.Failed => "重新检查",
            Step.Result => "关闭", _ => "继续"
        };
        NextButton.IsEnabled = !_wizard.IsBusy && (_wizard.Step >= Step.Review || (_error == null && _wizard.Role != null && _root != null)) &&
            (_wizard.Step is not (Step.Role or Step.Client) || selected.Length > 0) &&
            (_wizard.Step != Step.Role || SourceTabMatches);
        NextButton.IsDefault = _wizard.Step != Step.Review || !_readyToApply || McpChoicesChanged();
    }

    private void RenderResult()
    {
        var show = _wizard.Step == Step.Result;
        ResultBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ResultNextPanel.Visibility = show && _resultOutcome != DeploymentOutcome.Running
            ? Visibility.Visible : Visibility.Collapsed;
        ResultDiagnosticsPanel.Visibility = Visibility.Collapsed;
        McpHealthButton.Visibility = Visibility.Collapsed;
        if (!show) return;
        var (badge, bg, ink, title) = _resultOutcome switch
        {
            DeploymentOutcome.Complete => ("✓  已完成", "SuccessSurface", "#047857", "部署完成"),
            DeploymentOutcome.Attention => ("!  有待处理项", "CautionSurface", "#B45309", "部分部署完成"),
            DeploymentOutcome.Failed => ("×  未完成", "", "#B91C1C", "部署未完成"),
            _ => ("正在部署", "SelectedSurface", "#2563EB", "正在部署项目环境")
        };
        ResultBadgeLabel.Text = badge;
        ResultBadge.Background = bg.Length > 0 ? (System.Windows.Media.Brush)FindResource(bg) :
            (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#FDEEEB")!;
        ResultBadgeLabel.Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString(ink)!;
        ReportTitle.Text = title;
        if (_resultOutcome == DeploymentOutcome.Running) return;
        if (_resultOutcome == DeploymentOutcome.Failed)
        {
            ReportDescription.Text = _resultError ?? "未能完成部署。";
            ResultNextHint.Text = "处理上面的报错后，点「重新检查」生成新计划，不会直接再次安装。";
            return;
        }
        var details = new List<string> { _appliedChanges == 0 ? "没有文件需要改动" : $"已处理 {_appliedChanges} 项文件或配置" };
        if (_resultFollowups > 0) details.Add($"保留或跳过 {_resultFollowups} 项");
        if (_failedSetups.Length > 0) details.Add($"{_failedSetups.Length} 个工具未初始化");
        else if (_attemptedSetups.Length > 0) details.Add($"已初始化 {_attemptedSetups.Length} 个工具");
        var summaryLine = string.Join("  ·  ", details);
        if (_resultSkillSummary is { } skills)
        {
            summaryLine += $"\n新增技能 {skills.Added} 个 · 更新技能 {skills.Updated} 个 · 清理历史版本 {skills.Cleaned} 个 · 存在本地修改，已跳过 {skills.SkippedModified} 个 · 同名技能冲突 {skills.DuplicateConflicts} 个";
        }
        ReportDescription.Text = summaryLine;
        var clients = _plan == null ? "" : string.Join("、", _adapters.Values
            .Where(client => _plan.Tools.Contains(client.Id)).Select(client => client.Label));
        var use = clients.Length > 0 ? $"重新打开 {clients}，在此项目中使用新配置。" : "重新打开 AI 客户端，在此项目中使用新配置。";
        ResultNextHint.Text = _failedSetups.Length > 0 ? "先重试未完成的工具初始化；其余已部署的配置可以先使用。" :
            _partialResult ? "可先使用已部署的配置。保留或跳过的项目见上方清单。" : use;
    }

    private int ReadyCount(PortableTransaction plan) => plan.SafeFileCount + plan.Recoveries.Count +
        _conflictChoices.Values.Count(x => x.IsChecked == true);

    private void RefreshConflictConsent()
    {
        if (_shownReview is not { } plan) return;
        var kept = _conflictChoices.Values.Count(x => x.IsChecked != true);
        ConflictTitle.Text = $"文件冲突 · {plan.Conflicts.Count} 项";
        ReportTitle.Text = "确认安装";
        var totals = new List<string>();
        foreach (var group in SafeRows.Items.Cast<ReviewChange>().GroupBy(x => x.Action))
            totals.Add($"{group.Key} {group.Count()} 项");
        var overwrite = _conflictChoices.Values.Count(x => x.IsChecked == true);
        if (overwrite > 0) totals.Add($"覆盖 {overwrite} 项");
        if (kept > 0) totals.Add($"保留本机 {kept} 项");
        if (plan.SkillSummary is { Cleaned: > 0 } cleanedSummary) totals.Add($"清理历史版本 {cleanedSummary.Cleaned} 个");
        if (plan.SkillSummary is { DuplicateConflicts: > 0 } dupSummary) totals.Add($"同名技能冲突 {dupSummary.DuplicateConflicts} 个");
        if (plan.Manual.Count > 0) totals.Add($"需手工处理 {plan.Manual.Count} 项");

        ReportDescription.Text = string.Join("  ·  ", totals);
        Status.Text = "尚未改动项目";
        _readyToApply = true;
        Render();
    }

    private void ShowReview(PortableTransaction? plan)
    {
        _shownReview = plan;
        InventoryGroups.Children.Clear();
        CapabilityInventoryRows.Children.Clear();
        AdvancedReviewDetails.IsExpanded = false;
        ProbeRows.Children.Clear();
        ProbePanel.Visibility = Visibility.Collapsed;

        OnlineEntries.ItemsSource = plan?.OnlineMcp.Select(item => item.Id + " · " + item.Url +
            (item.CredentialName is { } name ? "\n凭据引用：" + name : "") +
            "\n" + (item.Clients.Length == 0 ? "所选客户端不会自动注册此项" : "适用客户端：" + string.Join("、", item.Clients))).ToArray();
        _conflictChoices.Clear();

        ClearToolSetupRows();
        _attemptedSetups = Array.Empty<ToolSetupPlan>();
        _failedSetups = Array.Empty<ToolSetupPlan>();
        _mcpChoices.Clear();
        McpOverrideRows.Children.Clear();
        foreach (var candidate in plan?.McpOverrides ?? Array.Empty<McpOverride>())
        {
            var checkbox = new CheckBox
            {
                Content = $"{candidate.Key} · {candidate.Path}",
                IsChecked = _plan?.OverrideMcp.Contains(candidate.Key, StringComparer.OrdinalIgnoreCase) == true,
                Margin = new Thickness(0, 4, 0, 0)
            };
            checkbox.Checked += (_, _) => Render();
            checkbox.Unchecked += (_, _) => Render();
            _mcpChoices.Add(candidate.Key, checkbox);
            McpOverrideRows.Children.Add(checkbox);
        }
        ConflictRows.Children.Clear();
        SafeRows.ItemsSource = null;
        ShowManual(Array.Empty<ManualIssue>(), false);
        if (plan == null) { Render(); return; }
        foreach (var group in plan.Inventory.GroupBy(item => item.Kind).OrderBy(group => group.Key))
        {
            var heading = CapabilitySection.Create(group.Key, Array.Empty<Capability>(), group.Count());
            var rows = group.Select(item => new InventoryRowItem(
                item.Title, item.Id, item.Action, heading.Ink, heading.Tint, heading.Outline)).ToArray();
            var list = new ItemsControl {
                ItemsSource = rows,
                ItemTemplate = (DataTemplate)FindResource("InventoryItemRow"),
                Margin = new Thickness(0, 2, 0, 4)
            };
            CapabilityInventoryRows.Children.Add(new Expander {
                Header = heading, HeaderTemplate = (DataTemplate)FindResource("CapabilityHeading"),
                Style = (Style)FindResource("CapabilityExpander"), IsExpanded = false, Content = list
            });
        }
        ShowProbeTools(plan);
        var installs = ShowInventory(plan);
        var titles = plan.Inventory.ToLookup(x => (x.Kind, x.Id));
        string Display(CapabilityChange change)
        {
            var kind = change.Kind switch {
                "技能" => CapabilityKind.Skill, "工具" => CapabilityKind.Tool,
                "MCP" => CapabilityKind.Mcp, _ => CapabilityKind.Spec };
            var title = titles[(kind, change.Id)].FirstOrDefault()?.Title;
            return $"{change.Kind} · {title ?? change.Id}";
        }
        var safe = plan.CapabilityChanges.Select(x => new ReviewChange(x.Action, Display(x)))
            .Concat(installs)
            .OrderBy(x => x.Action switch { "新增" => 0, "更新" => 1, "移除" => 2, _ => 3 })
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        SafeChangesTitle.Text = $"能力变更（{safe.Length} 项）";
        SafeRows.ItemsSource = safe;
        foreach (var edit in plan.Conflicts)
        {
            var box = new CheckBox { Content = new TextBlock { Text = "用环境包版本替换（不勾选则保留本机）",
                TextWrapping = TextWrapping.Wrap }, Margin = new Thickness(0, 6, 0, 0) };
            System.Windows.Automation.AutomationProperties.SetName(box, $"替换 {edit.Relative}；未勾选时保留本机");
            box.Checked += (_, _) => RefreshConflictConsent();
            box.Unchecked += (_, _) => RefreshConflictConsent();
            _conflictChoices.Add(edit.Relative, box);
            var diff = new Expander { Header = "查看差异", Margin = new Thickness(0, 5, 0, 0) };
            diff.Expanded += (_, _) => diff.Content ??= ConflictDiff.Preview(edit);
            var row = new StackPanel();
            row.Children.Add(new TextBlock { Text = edit.Relative, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            row.Children.Add(diff);
            row.Children.Add(box);
            ConflictRows.Children.Add(new Border { Child = row, Style = (Style)FindResource("CardShell"),
                Margin = new Thickness(0, 0, 0, 8) });
        }
        ShowManual(plan.Manual, false);
        RefreshConflictConsent();
    }



    private List<ReviewChange> ShowInventory(PortableTransaction plan)
    {
        var installs = new List<ReviewChange>();
        var automatic = AutomaticSetups(plan);
        foreach (var setup in automatic.Where(s => s.SkillTargets is { Length: > 0 }))
            installs.Add(new("分发技能", $"{setup.Label} → {string.Join("、", setup.SkillTargets!)}（保留同名项）"));
        foreach (var item in plan.Inventory.Where(i => i.Kind == CapabilityKind.Tool &&
            automatic.Any(x => x.Id.Equals(i.Id, StringComparison.OrdinalIgnoreCase))))
        {
            var includesNodeChange = item.Dependencies.Any(d => d.Detector == "node" && !DependencyVersions.CanReuse(d));
            foreach (var dependency in item.Dependencies.Where(d => DependencyVersions.NeedsInstall(d, includesNodeChange)))
            {
                var current = dependency.CurrentVersion ?? "未检测到";
                var target = dependency.TargetVersion ?? dependency.Version ?? "由初始化脚本决定";
                var version = dependency.TargetVersion ?? dependency.Version;
                var label = version == null ? dependency.Name : $"{dependency.Name} {version}";
                installs.Add(new("安装", item.Title == dependency.Name ? $"工具 · {label}" : $"{item.Title} · {label}"));
                var row = new StackPanel();
                row.Children.Add(new TextBlock { Text = dependency.Name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                row.Children.Add(new TextBlock { Text = $"当前 {current} → 安装后 {target}",
                    Style = (Style)FindResource("Secondary"), FontSize = 12, Margin = new Thickness(0, 2, 0, 0) });
                InventoryGroups.Children.Add(new Border { Child = row, Style = (Style)FindResource("CardShell"),
                    ToolTip = $"{item.Title} · {dependency.Detail ?? dependency.BadgeLabel}",
                    Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(0, 3, 0, 3) });
            }
        }
        InventoryTitle.Text = $"环境依赖 · 待安装 {InventoryGroups.Children.Count} 项";
        return installs;
    }

    private void ShowProbeTools(PortableTransaction plan)
    {
        foreach (var tool in plan.Inventory.Where(item => item.Kind == CapabilityKind.Tool &&
            item.Dependencies.Any(dep => dep.Probe != null)))
        {
            var row = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            row.Children.Add(new TextBlock { Text = tool.Title, FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap });
            AddProbeControl(row, tool.Id);
            ProbeRows.Children.Add(row);
        }
        ProbePanel.Visibility = ProbeRows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddProbeControl(StackPanel row, string tool)
    {
        var output = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0),
            Style = (Style)FindResource("Secondary") };
        var plan = _plan;
        if (plan == null || plan.EnvironmentSource != null)
        {
            output.Text = "包含自定义检测；外部环境不会执行脚本。";
            row.Children.Add(output);
            return;
        }
        var button = new Button { Content = "运行自定义检测", HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)FindResource("CompactButton"), Margin = new Thickness(0, 5, 0, 0) };
        output.Text = "尚未运行自定义检测。";
        row.Children.Add(button);
        row.Children.Add(output);
        button.Click += async (_, _) =>
        {
            if (_wizard.IsBusy || !ReferenceEquals(plan, _plan)) return;
            _wizard.IsBusy = true;
            button.IsEnabled = false;
            Render();
            try
            {
                var probe = await CliBridge.DescribeToolProbesAsync(plan, tool);
                if (probe.Entries.Length == 0) { output.Text = "该工具当前没有自定义探针。"; return; }
                var paths = string.Join("\n", probe.Entries.Select(p => p.Path).Distinct());
                if (MessageBox.Show(this, "以下脚本会以当前账号运行，没有沙箱隔离。只运行你信任的本地代码。\n\n" +
                    paths, "运行自定义检测", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                    return;
                output.Text = "正在检测……";
                var results = await CliBridge.RunToolProbesAsync(plan, probe);
                output.Text = string.Join("\n", results.Select(result => $"{result.Name}：{(result.Status switch
                {
                    "installed" when result.Satisfies == false => "已安装，但不满足版本要求",
                    "installed" when result.Satisfies == null => "已安装，但无法确认版本要求",
                    "installed" => "已安装",
                    "missing" => "未安装",
                    _ => "无法检测"
                })}{(result.Version is { } v ? " · " + v : "")}{(result.Detail is { } d ? " · " + d : "")}"));
            }
            catch (Exception ex) { output.Text = "无法检测：" + ex.Message; }
            finally { _wizard.IsBusy = false; button.IsEnabled = true; Render(); }
        };
    }

    private void ShowManual(IEnumerable<ManualIssue> items, bool result)
    {
        ManualRows.Children.Clear();
        var issues = items.ToArray();
        ManualTitle.Text = result ? $"已保留或跳过 · {issues.Length} 项" : $"需手工处理 · {issues.Length} 项";
        ManualHint.Text = result ? "下列本机内容保持原样。" : "不会阻止其他文件或注册部署。";
        foreach (var issue in issues)
        {
            var row = new StackPanel { Margin = new Thickness(0, 5, 0, 5) };
            row.Children.Add(new TextBlock { Text = issue.Item == null ? issue.Path : $"{issue.Path} · {issue.Item}",
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            row.Children.Add(new TextBlock { Text = issue.Reason + (issue.Help.Length == 0 ? "" : "\n" + issue.Help),
                FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (_root != null)
            {
                var open = new Button { Content = "打开所在文件夹", HorizontalAlignment = HorizontalAlignment.Left,
                    Style = (Style)FindResource("CompactButton"), Margin = new Thickness(0, 5, 0, 2) };
                open.Click += (_, _) =>
                {
                    try
                    {
                        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_root));
                        var folder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(root, issue.Path)));
                        if (folder == null || (folder != root && !folder.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                            return;
                        if (!Directory.Exists(folder)) { Status.Text = "本地配置目录尚不存在。"; return; }
                        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(explorer)
                        { UseShellExecute = false, ArgumentList = { folder } });
                    }
                    catch (SystemException) { Status.Text = "无法打开目录，请按上方路径查找。"; }
                };
                row.Children.Add(open);
            }
            ManualRows.Children.Add(row);
        }
    }

    private void Back(object sender, RoutedEventArgs e)
    {
        if (_wizard.IsBusy) return;
        _plan = null;
        _partialResult = false;
        ShowReview(null);
        _readyToApply = false;
        ShowStep(Step.Role);
    }

    private void CopySummary(object sender, RoutedEventArgs e)
    {
        try
        {
            var report = $"{ReportTitle.Text}\n{ReportDescription.Text}\n{Summary.Text}";
            if (_wizard.Step == Step.Result && _attemptedSetups.Length > 0)
                report += "\n\n工具初始化\n" + ToolSetupStatus.Text;
            Clipboard.SetText(report);
            Status.Text = "已复制结果";
        }
        catch (System.Runtime.InteropServices.COMException) { Status.Text += "（剪贴板暂不可用）"; }
    }

    private async void Next(object sender, RoutedEventArgs e) => await AdvanceAsync();

    private async Task AdvanceAsync()
    {
        if (_wizard.IsBusy || !NextButton.IsEnabled) return;
        if (_wizard.Step == Step.Role)
        {
            string[] Selection(CapabilityKind kind) => _optional
                .Where(s => s.Key.Kind == kind && s.Value.Box.IsChecked == true).Select(s => s.Key.Id).ToArray();
            _plan = new(_root!, _wizard.Role!.Id, SelectedTools(), Selection(CapabilityKind.Skill)) {
                EnvironmentSource = _shared?.Snapshot, AdapterCatalog = _adapters,
                OptionalTools = Selection(CapabilityKind.Tool), OptionalMcp = Selection(CapabilityKind.Mcp)
            };
            ShowStep(Step.Review);
            await Execute(false);
        }
        else if (_wizard.Step == Step.Review)
        {
            var apply = _readyToApply && !McpChoicesChanged();
            if (apply) ShowStep(Step.Result);
            await Execute(apply);
        }
        else if (_resultOutcome == DeploymentOutcome.Failed)
        {
            ShowStep(Step.Review);
            await Execute(false);
        }
        else Close();
    }

    private async Task Execute(bool apply)
    {
        if (_plan == null) return;
        _wizard.IsBusy = true;
        _readyToApply = false;
        var plan = _plan;
        if (!apply)
        {
            var selection = SelectedMcpOverrides();
            plan = _plan = plan with { OverrideMcp = selection };
        }
        var approved = _conflictChoices.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToArray();
        _partialResult = false;
        if (!apply) { plan.Checked = null; _previewPlanId = null; ShowReview(null); }
        _resultOutcome = DeploymentOutcome.Running;
        _appliedChanges = _resultFollowups = 0;
        _resultSkillSummary = null;
        _resultError = null;
        McpHealthText.Text = "";
        McpHealthText.Visibility = Visibility.Collapsed;
        ReportTitle.Text = apply ? "正在部署项目环境" : "检查部署计划";
        ReportDescription.Text = apply ? "正在按已选范围写入；未选覆盖的文件保持原样。" : "检查配置和文件；会区分可直接部署、需要决定和需手工处理。";
        LogRows.ItemsSource = null;
        LogExpander.IsExpanded = false;
        if (!apply) SetProgress("正在分析环境包并检查本地变更…", percent: null, detail: "只读检查，不会修改任何项目文件。", phase: 0);
        else SetProgress("正在校验部署计划…", percent: 15, detail: $"目标项目：{plan.Root}", phase: 1);
        Render();
        try
        {
            var lines = new List<string>();
            if (!apply)
            {
                var (preview, log) = await CliBridge.PreviewAsync(plan);
                _previewPlanId = preview.PlanId;
                lines.AddRange(log);
                plan.Checked = CliBridge.ToUiTransaction(preview);
                ShowReview(plan.Checked);
            }
            else
            {
                var snapshot = plan.Checked ?? throw new InvalidOperationException("找不到已确认计划。");
                var planId = _previewPlanId ?? throw new InvalidOperationException("缺少已确认的计划 ID，请重新检查。");
                var changeTotal = snapshot.SafeFileCount + snapshot.Recoveries.Count + approved.Length;
                SetProgress("正在写入规则、技能与客户端配置…", percent: 38,
                    detail: changeTotal > 0 ? $"正在应用 {changeTotal} 项配置与文件变更…" : "正在校验并记录本地部署状态…", phase: 2);
                var result = await CliBridge.ApplyAsync(plan, planId, approved);
                lines.AddRange(result.Log);
                _resultSkillSummary = result.SkillSummary;
                _attemptedSetups = AutomaticSetups(snapshot);
                if (_attemptedSetups.Length > 0)
                {
                    SetProgress($"配置写入完成，准备初始化 {_attemptedSetups.Length} 个工具…", percent: 65,
                        detail: string.Join("、", _attemptedSetups.Select(s => s.Label)), phase: 3);
                    Render();
                    await RunToolSetups(plan.Root, _attemptedSetups);
                }
                else
                {
                    SetProgress("正在完成部署校验与状态记录…", percent: 95, detail: "即将完成。", phase: 3);
                }
                var selected = approved.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var kept = snapshot.Conflicts.Where(x => !selected.Contains(x.Relative))
                    .Select(x => new ManualIssue(x.Relative, null, "按你的选择保留本机版本。", ""));
                var followups = snapshot.Manual.Concat(kept).ToArray();
                _partialResult = followups.Length != 0;
                ShowManual(followups, true);
                _appliedChanges = snapshot.SafeFileCount + snapshot.Recoveries.Count + selected.Count;
                _resultFollowups = followups.Length;
                SetProgress("部署完成", percent: 100, detail: null, phase: 4);
                UpdateSetupResultTitle();
            }
            SetLogLines(lines);
        }
        catch (Exception ex)
        {
            ReportTitle.Text = apply ? "部署未完成" : "检查未通过";
            ReportDescription.Text = ex.Message;
            if (apply)
            {
                _resultOutcome = DeploymentOutcome.Failed;
                _resultError = ex.Message;
            }
            LogExpander.IsExpanded = !apply;
            SetLogLines(new[] { ex.Message }, isError: true);
            Status.Text = "有问题，请先处理";
        }
        finally { _wizard.IsBusy = false; Render(); }
    }

    private async Task RunToolSetups(string root, ToolSetupPlan[] steps, bool preserveExisting = false)
    {
        if (!preserveExisting) ClearToolSetupRows();
        var failed = new List<ToolSetupPlan>();
        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            var pct = 65.0 + 30.0 * i / Math.Max(1, steps.Length);
            SetProgress($"正在初始化工具：{step.Label}（{i + 1} / {steps.Length}）", percent: pct,
                detail: step.Description ?? "执行工具初始化脚本中…", phase: 3);
            UpsertToolSetupRow(MakeToolSetupRow(step.Id, step.Label, "running", "正在初始化…"));
            using var cts = new CancellationTokenSource();
            _toolSetupCts = cts;
            HideToolSetupPrompt();
            CancelToolSetupBar.Visibility = Visibility.Visible;
            try
            {
                var outcome = await CliBridge.SetupToolAsync(
                    root, step,
                    onPrompt: prompt => Dispatcher.Invoke(() => ApplyToolSetupPrompt(step, prompt)),
                    bindInput: writer => _sendToolSetupInput = writer,
                    cts.Token);
                UpsertToolSetupRow(MakeToolSetupRow(step.Id, step.Label, outcome.Ok ? "ok" : "error", outcome.Message));
                if (!outcome.Ok) failed.Add(step);
            }
            catch (Exception ex)
            {
                failed.Add(step);
                UpsertToolSetupRow(MakeToolSetupRow(step.Id, step.Label, "error", ex.Message));
            }
            finally
            {
                _toolSetupCts = null;
                _sendToolSetupInput = null;
                HideToolSetupPrompt();
                CancelToolSetupBar.Visibility = Visibility.Collapsed;
            }
        }
        _failedSetups = failed.ToArray();
        RefreshToolSetupView();
    }

    private void ApplyToolSetupPrompt(ToolSetupPlan step, ToolSetupPrompt prompt)
    {
        if (prompt.Type == "clear")
        {
            HideToolSetupPrompt();
            if (_toolSetupCts != null) CancelToolSetupBar.Visibility = Visibility.Visible;
            return;
        }
        HideToolSetupPrompt();
        SetupPromptTitle.Text = string.IsNullOrWhiteSpace(prompt.Title) ? $"{step.Label} · 需要交互配置" : prompt.Title;
        SetupPromptHint.Text = prompt.Hint ?? "";
        SetupPromptHint.Visibility = string.IsNullOrWhiteSpace(prompt.Hint) ? Visibility.Collapsed : Visibility.Visible;

        if (prompt.Type == "browser_auth")
        {
            _activePromptUrl = prompt.Url;
            if (string.IsNullOrWhiteSpace(prompt.Hint))
            {
                SetupPromptHint.Text = "请在浏览器中完成确认；如未自动打开，可复制链接手动打开。";
                SetupPromptHint.Visibility = Visibility.Visible;
            }
            SetupPromptUrl.Text = prompt.Url ?? "";
            SetupPromptBrowserSection.Visibility = Visibility.Visible;
            if (!string.IsNullOrWhiteSpace(prompt.InputPlaceholder))
            {
                SetupPromptInputLabel.Text = prompt.InputPlaceholder;
                SetupPromptInputRow.Visibility = Visibility.Visible;
            }
            if (prompt.AutoOpen && !string.IsNullOrWhiteSpace(prompt.Url))
                TryOpenExternalUrl(prompt.Url, silentSuccess: true);
        }
        else if (prompt.Type == "choice" && prompt.Options != null)
        {
            var panel = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var option in prompt.Options)
            {
                var btn = new Button
                {
                    Content = option.Label,
                    Style = (Style)FindResource("CompactButton"),
                    Margin = new Thickness(0, 0, 8, 6)
                };
                var chosenId = option.Id;
                btn.Click += (_, _) =>
                {
                    _sendToolSetupInput?.Invoke(chosenId);
                    SetupPromptChoiceSection.IsEnabled = false;
                    SetupPromptFeedback.Text = "正在继续…";
                    SetupPromptFeedback.Visibility = Visibility.Visible;
                };
                panel.Children.Add(btn);
            }
            SetupPromptChoiceSection.IsEnabled = true;
            SetupPromptChoiceSection.Children.Add(panel);
            SetupPromptChoiceSection.Visibility = Visibility.Visible;
        }
        else if (prompt.Type == "form" && prompt.Fields != null)
        {
            foreach (var field in prompt.Fields)
            {
                SetupPromptFormSection.Children.Add(new TextBlock
                {
                    Text = field.Label,
                    Style = (Style)FindResource("Secondary"),
                    FontSize = 12,
                    Margin = new Thickness(0, _activeFormFields.Count == 0 ? 0 : 8, 0, 4)
                });
                if (field.Secret)
                {
                    var pwd = new PasswordBox
                    {
                        Padding = new Thickness(8, 6, 8, 6),
                        Background = (System.Windows.Media.Brush)FindResource("Paper"),
                        BorderBrush = (System.Windows.Media.Brush)FindResource("Hairline"),
                        BorderThickness = new Thickness(1)
                    };
                    if (!string.IsNullOrEmpty(field.DefaultValue)) pwd.Password = field.DefaultValue;
                    System.Windows.Automation.AutomationProperties.SetName(pwd, field.Label);
                    SetupPromptFormSection.Children.Add(pwd);
                    _activeFormFields.Add((field.Id, field.Label, () => pwd.Password.Trim()));
                }
                else
                {
                    var box = new TextBox
                    {
                        Style = (Style)FindResource("LogSurface"),
                        Padding = new Thickness(8, 6, 8, 6),
                        TextWrapping = TextWrapping.NoWrap,
                        Text = field.DefaultValue ?? "",
                        ToolTip = field.Placeholder
                    };
                    System.Windows.Automation.AutomationProperties.SetName(box, field.Label);
                    SetupPromptFormSection.Children.Add(box);
                    _activeFormFields.Add((field.Id, field.Label, () => box.Text.Trim()));
                }
            }
            SetupPromptFormSection.IsEnabled = true;
            SetupPromptFormSection.Visibility = Visibility.Visible;
            SubmitPromptFormButton.Content = string.IsNullOrWhiteSpace(prompt.SubmitLabel) ? "确认提交" : prompt.SubmitLabel;
            SubmitPromptFormButton.IsEnabled = true;
            SubmitPromptFormButton.Visibility = Visibility.Visible;
        }

        CancelToolSetupBar.Visibility = Visibility.Collapsed;
        SetupPromptCard.Visibility = Visibility.Visible;
    }

    private void HideToolSetupPrompt()
    {
        _activePromptUrl = null;
        _activeFormFields.Clear();
        SetupPromptCard.Visibility = Visibility.Collapsed;
        SetupPromptBrowserSection.Visibility = Visibility.Collapsed;
        SetupPromptChoiceSection.Visibility = Visibility.Collapsed;
        SetupPromptChoiceSection.Children.Clear();
        SetupPromptFormSection.Visibility = Visibility.Collapsed;
        SetupPromptFormSection.Children.Clear();
        SubmitPromptFormButton.Visibility = Visibility.Collapsed;
        SetupPromptInputRow.Visibility = Visibility.Collapsed;
        SetupPromptFeedback.Visibility = Visibility.Collapsed;
        SetupPromptUrl.Text = "";
        SetupPromptInput.Text = "";
    }

    private void SubmitPromptForm(object sender, RoutedEventArgs e)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (id, label, read) in _activeFormFields)
        {
            var value = read();
            if (value.Length == 0)
            {
                SetupPromptFeedback.Text = $"请填写 {label}。";
                SetupPromptFeedback.Visibility = Visibility.Visible;
                return;
            }
            values[id] = value;
        }
        var payload = System.Text.Json.JsonSerializer.Serialize(values);
        _sendToolSetupInput?.Invoke(payload);
        SetupPromptFormSection.IsEnabled = false;
        SubmitPromptFormButton.IsEnabled = false;
        SetupPromptFeedback.Text = "已提交配置，正在校验…";
        SetupPromptFeedback.Visibility = Visibility.Visible;
    }

    private void TryOpenExternalUrl(string url, bool silentSuccess = false)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            if (!silentSuccess)
            {
                SetupPromptFeedback.Text = "已尝试唤起默认浏览器，如未弹出请点击「复制链接」手动打开。";
                SetupPromptFeedback.Visibility = Visibility.Visible;
            }
        }
        catch
        {
            SetupPromptFeedback.Text = "未能自动打开默认浏览器，请点击「复制链接」粘贴到浏览器打开。";
            SetupPromptFeedback.Visibility = Visibility.Visible;
        }
    }

    private void OpenPromptUrl(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_activePromptUrl))
            TryOpenExternalUrl(_activePromptUrl);
    }

    private void CopyPromptUrl(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_activePromptUrl)) return;
        try
        {
            Clipboard.SetText(_activePromptUrl);
            SetupPromptFeedback.Text = "授权链接已复制到剪贴板，请粘贴到浏览器打开。";
            SetupPromptFeedback.Visibility = Visibility.Visible;
        }
        catch
        {
            SetupPromptFeedback.Text = "复制失败，请手动选中上方链接复制。";
            SetupPromptFeedback.Visibility = Visibility.Visible;
        }
    }

    private void SubmitPromptInput(object sender, RoutedEventArgs e)
    {
        var value = SetupPromptInput.Text.Trim();
        if (value.Length == 0)
        {
            SetupPromptFeedback.Text = "请先粘贴回调地址或授权码再提交。";
            SetupPromptFeedback.Visibility = Visibility.Visible;
            return;
        }
        _sendToolSetupInput?.Invoke(value);
        SetupPromptFeedback.Text = "已提交回调内容，正在等待工具完成校验…";
        SetupPromptFeedback.Visibility = Visibility.Visible;
    }

    private void SkipCurrentToolSetup(object sender, RoutedEventArgs e)
    {
        SetupPromptFeedback.Text = "正在取消当前工具初始化…";
        SetupPromptFeedback.Visibility = Visibility.Visible;
        _toolSetupCts?.Cancel();
    }

    private void UpdateHeaderStepper()
    {
        var accent = (System.Windows.Media.Brush)FindResource("Accent");
        var soft = (System.Windows.Media.Brush)FindResource("SelectedSurface");
        var idleBg = (System.Windows.Media.Brush)FindResource("HoverSurface");
        var paper = (System.Windows.Media.Brush)FindResource("Paper");
        var ink = (System.Windows.Media.Brush)FindResource("Ink");
        var muted = (System.Windows.Media.Brush)FindResource("InkMuted");
        var lineIdle = (System.Windows.Media.Brush)FindResource("Hairline");

        void Paint(Border dot, TextBlock num, TextBlock label, string index, int state)
        {
            // state: 0 = pending, 1 = current, 2 = done, 3 = success, 4 = caution, 5 = failed
            dot.Background = state switch
            {
                1 => accent,
                2 => soft,
                3 => (System.Windows.Media.Brush)FindResource("SuccessInk"),
                4 => (System.Windows.Media.Brush)FindResource("CautionInk"),
                5 => (System.Windows.Media.Brush)FindResource("DangerInk"),
                _ => idleBg
            };
            num.Text = state is 2 or 3 ? "✓" : state == 4 ? "!" : state == 5 ? "×" : index;
            num.Foreground = state is 1 or 3 or 4 or 5 ? paper : state == 2 ? accent : muted;
            label.Foreground = state is 1 or 2 or 3 or 4 or 5 ? ink : muted;
            label.FontWeight = state is 1 or 3 or 4 or 5 ? FontWeights.SemiBold : FontWeights.Normal;
        }

        if (_wizard.Step < Step.Review)
        {
            Paint(NavStep1Dot, NavStep1Num, NavStep1Text, "1", 1);
            Paint(NavStep2Dot, NavStep2Num, NavStep2Text, "2", 0);
            Paint(NavStep3Dot, NavStep3Num, NavStep3Text, "3", 0);
            NavLine1.Background = NavLine2.Background = lineIdle;
        }
        else if (_wizard.Step == Step.Review)
        {
            Paint(NavStep1Dot, NavStep1Num, NavStep1Text, "1", 2);
            Paint(NavStep2Dot, NavStep2Num, NavStep2Text, "2", 1);
            Paint(NavStep3Dot, NavStep3Num, NavStep3Text, "3", 0);
            NavLine1.Background = accent;
            NavLine2.Background = lineIdle;
        }
        else
        {
            Paint(NavStep1Dot, NavStep1Num, NavStep1Text, "1", 2);
            Paint(NavStep2Dot, NavStep2Num, NavStep2Text, "2", 2);
            var step3State = _wizard.IsBusy ? 1 : _resultOutcome switch
            {
                DeploymentOutcome.Complete => 3,
                DeploymentOutcome.Attention => 4,
                DeploymentOutcome.Failed => 5,
                _ => 1
            };
            Paint(NavStep3Dot, NavStep3Num, NavStep3Text, "3", step3State);
            NavLine1.Background = NavLine2.Background = accent;
        }
    }

    private void SetProgress(string stage, double? percent, string? detail, int phase)
    {
        ProgressStageText.Text = stage;
        ProgressDetailText.Text = detail ?? "";
        ProgressDetailText.Visibility = string.IsNullOrWhiteSpace(detail) ? Visibility.Collapsed : Visibility.Visible;
        if (percent is { } value)
        {
            var clamped = Math.Clamp(value, 0, 100);
            Progress.IsIndeterminate = false;
            if (SystemParameters.ClientAreaAnimation)
            {
                Progress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty,
                    new DoubleAnimation(clamped, new Duration(TimeSpan.FromMilliseconds(240)))
                    { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            }
            else
            {
                Progress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
                Progress.Value = clamped;
            }
            ProgressPercentText.Text = $"{(int)Math.Round(clamped)}%";
        }
        else
        {
            Progress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
            Progress.IsIndeterminate = true;
            ProgressPercentText.Text = "进行中";
        }
        ProgressPhases.Visibility = phase > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (phase <= 0) return;

        var accent = (System.Windows.Media.Brush)FindResource("Accent");
        var soft = (System.Windows.Media.Brush)FindResource("SelectedSurface");
        var idleBg = (System.Windows.Media.Brush)FindResource("HoverSurface");
        var paper = (System.Windows.Media.Brush)FindResource("Paper");
        var ink = (System.Windows.Media.Brush)FindResource("Ink");
        var muted = (System.Windows.Media.Brush)FindResource("InkMuted");

        void PaintPhase(Border dot, TextBlock icon, TextBlock label, int order)
        {
            if (phase > order)
            {
                dot.Background = soft;
                icon.Text = "✓";
                icon.Foreground = accent;
                label.Foreground = ink;
                label.FontWeight = FontWeights.Normal;
            }
            else if (phase == order)
            {
                dot.Background = accent;
                icon.Text = order.ToString();
                icon.Foreground = paper;
                label.Foreground = ink;
                label.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                dot.Background = idleBg;
                icon.Text = order.ToString();
                icon.Foreground = muted;
                label.Foreground = muted;
                label.FontWeight = FontWeights.Normal;
            }
        }
        PaintPhase(Phase1Dot, Phase1Icon, Phase1Label, 1);
        PaintPhase(Phase2Dot, Phase2Icon, Phase2Label, 2);
        PaintPhase(Phase3Dot, Phase3Icon, Phase3Label, 3);
    }

    internal void ShowProgressPageForPreview()
    {
        _wizard.IsBusy = true;
        _resultOutcome = DeploymentOutcome.Running;
        ShowStep(Step.Result);
        ReportTitle.Text = "正在部署项目环境";
        ReportDescription.Text = "正在按已选范围写入；未选覆盖的文件保持原样。";
        SetProgress("正在写入规则、技能与客户端配置…", percent: 62, detail: "正在同步 Skill 与客户端 MCP 配置（6 / 10）", phase: 2);
        Progress.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty, null);
        Progress.Value = 62;
        Render();
        UpdateLayout();
        _wizard.IsBusy = false;
    }

    private void UpdateSetupResultTitle()
    {
        _resultOutcome = _partialResult || _failedSetups.Length > 0
            ? DeploymentOutcome.Attention : DeploymentOutcome.Complete;
        ResultSetupTitle.Text = _failedSetups.Length > 0
            ? $"工具初始化 · {_failedSetups.Length} 项需要重试"
            : "工具初始化";
        Status.Text = "";
    }

    private async void RetryToolSetup(object sender, RoutedEventArgs e)
    {
        if (_plan == null || _wizard.IsBusy || _failedSetups.Length == 0) return;
        _wizard.IsBusy = true;
        SetProgress($"正在重试 {_failedSetups.Length} 项工具初始化…", percent: 25,
            detail: string.Join("、", _failedSetups.Select(s => s.Label)), phase: 3);
        Render();
        try
        {
            await RunToolSetups(_plan.Root, _failedSetups, preserveExisting: true);
            UpdateSetupResultTitle();
        }
        finally { _wizard.IsBusy = false; Render(); }
    }

    private async void CheckDeployedMcp(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } plan || _wizard.IsBusy) return;
        _wizard.IsBusy = true;
        McpHealthButton.IsEnabled = false;
        McpHealthText.Text = "正在验证 MCP 握手和工具列表……";
        McpHealthText.Visibility = Visibility.Visible;
        SetProgress("正在验证 MCP 服务连通性…", percent: null, detail: "检查握手与工具列表，不会修改客户端配置。", phase: 0);
        Render();
        try
        {
            var report = await CliBridge.CheckMcpAsync(plan);
            McpHealthText.Text = report.Servers.Length == 0 ? "此环境没有需要检查的 MCP。"
                : string.Join(Environment.NewLine, report.Servers.Select(row =>
                    row.Ok ? $"通过 · {row.Id}（{row.ToolCount} 个工具）" : $"未通过 · {row.Id}：{row.Detail}"));
        }
        catch (Exception ex) { McpHealthText.Text = $"无法完成 MCP 验证：{ex.Message}"; }
        finally
        {
            _wizard.IsBusy = false;
            McpHealthButton.IsEnabled = true;
            Render();
        }
    }

    internal async Task VerifyCliBridgeAsync()
    {
        if (_root == null || _wizard.Role == null) throw new InvalidOperationException("没有可用于 IPC 自测的岗位。");
        var plan = new DeploymentPlan(_root, _wizard.Role.Id, SelectedTools(), Array.Empty<string>());
        var preview = await CliBridge.PreviewAsync(plan).ConfigureAwait(false);
        if (preview.Preview.PlanId.Length != 64 || !string.Equals(preview.Preview.Root, _root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("GUI 未获得 CLI 生成的部署预览。");
        _ = await CliBridge.DoctorAsync(_root, null, _wizard.Role.Id, plan.Tools).ConfigureAwait(false);
    }

    internal void ShowClientPageForPreview()
    {
        ShowStep(Step.Client);
    }

    internal async Task VerifyTwoStepAsync()
    {
        ShowStep(Step.Role);
        if (StepLabel.Text != "1 / 2 · 选择环境" || !ClientPage.IsVisible ||
            !NextButton.IsEnabled || _wizard.Role == null)
            throw new InvalidOperationException("环境首页应直接展示 AI 客户端并可直接进入确认页。");
        await AdvanceAsync();
        if (_wizard.Step != Step.Review || StepLabel.Text != "2 / 2 · 确认安装" || !_readyToApply ||
            _shownReview == null || !CapabilityInventoryCard.IsVisible ||
            CapabilityInventoryRows.Children.OfType<Expander>().Any(group => group.IsExpanded) ||
            AdvancedReviewDetails.IsExpanded)
            throw new InvalidOperationException("两步流程未直接进入精简确认页：" + ReportDescription.Text);
        if (_conflictChoices.Values.Any(choice => choice.IsChecked == true))
            throw new InvalidOperationException("不能默认覆盖本地配置。");
        Back(this, new RoutedEventArgs());
        if (_wizard.Step != Step.Role || _plan != null || _readyToApply)
            throw new InvalidOperationException("返回首页应清除旧计划。");
    }

    internal void ShowDomainPageForPreview(bool alternate)
    {
        if (alternate && RolesPanel.Children.OfType<RadioButton>().Skip(1).FirstOrDefault() is { } second)
            second.IsChecked = true;
        ShowStep(Step.Domain);
    }

    internal void ShowOptionalPageForPreview(bool expand)
    {
        ShowStep(Step.Optional);
        if (expand && _optional.Count > 0)
        {
            var (box, _) = _optional.Values.First();
            box.IsChecked = true;
        }
    }

    internal void ShowDependencyCardForPreview()
    {
        var demo = new Capability(CapabilityKind.Tool, "资源检查工具", "核对项目资源的命名和目录是否符合规范。",
            "asset-check", "必装",
            [new("Python", ">=3.10", "install-if-missing", null, Detector: "python"),
             new("项目资源检查包", "2.0.0", "install-if-missing", null, Detector: "json")],
            "准备检查包，并注册项目内的资源检查命令。");
        var card = SourceCatalog.AssessDependencies(demo, true, false, dep => dep.Detector == "python" ? "3.13.17" : "1.0.0");
        _commonSections = GroupCapabilities(_common.Where(item => item.Kind != CapabilityKind.Tool).Append(card).ToArray(), compact: true);
        ShowStep(Step.Common);
        UpdateLayout();
        var index = Array.FindIndex(_commonSections, group => group.Kind == CapabilityKind.Tool);
        if (CoreCapabilities.ItemContainerGenerator.ContainerFromIndex(index) is not ContentPresenter presenter ||
            presenter.ContentTemplate?.FindName("CapabilityGroup", presenter) is not Expander group)
            throw new InvalidOperationException("截图预览未找到工具组。");
        group.SetCurrentValue(Expander.IsExpandedProperty, true);
        UpdateLayout();
        static IEnumerable<DependencyObject> Descendants(DependencyObject node)
        {
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
                yield return child;
                foreach (var descendant in Descendants(child)) yield return descendant;
            }
        }
        Descendants(group).OfType<Expander>().Single(detail => detail.Tag as string == "asset-check").IsExpanded = true;
        UpdateLayout();
        BodyScroll.ScrollToBottom();
        UpdateLayout();
    }

    internal void ShowCommonPageForPreview(bool expand)
    {
        ShowStep(Step.Common);
        UpdateLayout();
        if (!expand || CoreCapabilities.Items.Count < 2) return;
        if (CoreCapabilities.ItemContainerGenerator.ContainerFromIndex(1) is ContentPresenter presenter &&
            presenter.ContentTemplate?.FindName("CapabilityGroup", presenter) is Expander group)
            group.SetCurrentValue(Expander.IsExpandedProperty, true);
    }

    internal void VerifyCapabilityLayout(string? expectedLocalClient = null, int? expectedBundledCount = null)
    {
        if (Icon == null || BrandPrompt.Data == null ||
            (DefaultBrandGlyph.Visibility != Visibility.Visible &&
             (BrandLogo.Visibility != Visibility.Visible || BrandLogo.Source == null)))
            throw new InvalidOperationException("应用图标或页眉标识未加载。");
        if (!DoctorButton.IsEnabled || RoleDetails.IsExpanded || StepDots.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("首页应默认折叠来源与版本，并保留体检入口。");
        RoleDetails.IsExpanded = true;
        UpdateLayout();
        if (!SourcePanel.IsVisible || !RoleProjectInfo.IsVisible)
            throw new InvalidOperationException("展开详情后应显示来源页签与版本。");
        RoleDetails.IsExpanded = false;
        if (SourcePanel.SelectedIndex != 0 || !SourceTabMatches || _shared != null)
            throw new InvalidOperationException("默认来源应为本地。");
        SourcePanel.SelectedIndex = 1;
        if (_shared != null || NextButton.IsEnabled)
            throw new InvalidOperationException("打开远端页签不能读取网络或继续部署本地环境。");
        SourcePanel.SelectedIndex = 0;
        if (!SourceTabMatches || !NextButton.IsEnabled)
            throw new InvalidOperationException("切回本地页签后应可继续。");
        var sample = new EnvironmentReport("体检演示", new[] {
            new HealthRow(Health.Missing, "样例 · 未注册", "本机缺少 MCP 注册"),
            new HealthRow(Health.Good, "样例 · 文件", "未启动 MCP")
        });
        var healthWindow = new EnvironmentReportWindow(sample, _root!) {
            ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Width = 500
        };
        healthWindow.Show();
        healthWindow.UpdateLayout();
        if (healthWindow.Content is not Grid reportGrid || reportGrid.Children.OfType<ScrollViewer>().Count() != 1)
            throw new InvalidOperationException("体检报告未加载滚动内容。");
        healthWindow.Close();
        if (_error != null) throw new InvalidOperationException(_error);
        if (!RoleProjectInfo.Text.Contains("岗位环境") || !RoleProjectInfo.Text.Contains("公共环境"))
            throw new InvalidOperationException("首页未显示岗位或公共环境版本。");
        var originalChoices = SelectedTools();
        ShowStep(Step.Client);
        UpdateLayout();
        if (StepDots.Visibility != Visibility.Collapsed || SourcePanel.IsVisible || !ToolsPanel.IsVisible)
            throw new InvalidOperationException("客户端页应只显示客户端选择，不重复显示来源。");
        foreach (var option in _tools.Values) option.IsChecked = false;
        if (NextButton.IsEnabled || ClientCount.Text != "请至少选一个")
            throw new InvalidOperationException("未选客户端时不能继续。");
        foreach (var option in _tools.Values.Take(2)) option.IsChecked = true;
        if (!NextButton.IsEnabled || SelectedTools().Length != Math.Min(2, _tools.Count))
            throw new InvalidOperationException("客户端页应支持多选。");
        foreach (var pair in _tools) pair.Value.IsChecked = originalChoices.Contains(pair.Key);
        ShowStep(Step.Role);
        if (_tools.Count != _adapters.Count || (expectedBundledCount is int count && _adapters.Values.Count(a => a.BuiltIn) != count) ||
            _tools.Where(pair => _adapters[pair.Key].BuiltIn).Select(pair => pair.Value)
                .Any(t => t.Content is not DockPanel panel ||
            panel.Children.OfType<Border>().SingleOrDefault()?.Child is not Image { Source: System.Windows.Media.Imaging.BitmapImage { PixelWidth: > 0 } }))
            throw new InvalidOperationException("客户端图标没有全部加载。");
        if (_root == null || _wizard.Role == null || _error != null) throw new InvalidOperationException(_error ?? "没有可用的环境。");
        if (expectedLocalClient != null &&
            (!_adapters.TryGetValue(expectedLocalClient, out var ext) || ext.BuiltIn || ext.Logo == null ||
             !_tools.TryGetValue(expectedLocalClient, out var box) || box.Content is not DockPanel row ||
             row.Children.OfType<Border>().SingleOrDefault()?.Child is not Image { Source: System.Windows.Media.Imaging.BitmapImage { PixelWidth: > 0 } }))
            throw new InvalidOperationException("安装向导没有识别指定的本地客户端清单和 PNG 图标。");
        if (RolesPanel.Children.OfType<RadioButton>().Any(r => r.Style != FindResource("OptionCard")))
            throw new InvalidOperationException("岗位没有复用客户端卡片样式。");
        foreach (var role in RolesPanel.Children.OfType<RadioButton>())
        {
            role.IsChecked = true;
            if (_error != null) throw new InvalidOperationException(_error);
            ShowStep(Step.Common);
            UpdateLayout();
            if (PageTitle.Text != Copy("commonTitle","公共能力") || CoreCapabilities.Items.Cast<CapabilitySection>().Sum(g => g.Items.Length) != _common.Length)
                throw new InvalidOperationException("公共能力页未正确加载。");
            if (CoreCapabilities.Items.Cast<CapabilitySection>().Any(g => g.IsExpanded || !g.UseCompactCard))
                throw new InvalidOperationException("公共能力首次进入时默认折叠，展开后使用精简卡片。");
            VerifyCoreGroupFolding();
            ShowStep(Step.Domain);
            UpdateLayout();
            if (PageTitle.Text != Copy("domainTitle","岗位专属能力") || CoreCapabilities.Items.Cast<CapabilitySection>().Sum(g => g.Items.Length) != _domain.Length)
                throw new InvalidOperationException("岗位能力页没有正确区分来源。");
            var selectedRole = (RoleDefinition)role.Tag;
            if (DomainRoleBadge.Visibility != Visibility.Visible || DomainRoleText.Text != $"当前岗位：{selectedRole.Label}" ||
                StepDots.Visibility != Visibility.Collapsed ||
                CoreCapabilities.Items.Cast<CapabilitySection>().Any(g => g.IsExpanded || !g.UseCompactCard) ||
                (CoreCount.Visibility == Visibility.Visible) != (_domain.Length == 0))
                throw new InvalidOperationException("岗位能力页没有正确显示岗位、折叠分组或空状态。");
            foreach (var group in CoreCapabilities.Items.OfType<CapabilitySection>())
            {
                if (group.Items.Length == 0 || group.Items.Any(item => item.Kind != group.Kind ||
                    (item.Kind == CapabilityKind.Tool && item.Badge == "必装") ||
                    (item.Kind != CapabilityKind.Spec && string.IsNullOrWhiteSpace(item.OriginalName))))
                    throw new InvalidOperationException("能力分组或原名不正确。");
            }
            VerifyCoreGroupFolding();
            ShowStep(Step.Optional);
            UpdateLayout();
            var groups = SkillsPanel.Children.OfType<StackPanel>().ToArray();
            static IEnumerable<Expander> Cards(StackPanel group) =>
                ((StackPanel)group.Children[1]).Children.OfType<Border>().Select(card => (Expander)card.Child);
            var cards = groups.SelectMany(Cards).ToArray();
            if (PageTitle.Text != Copy("optionalTitle","可选能力") || cards.Length != _optional.Count ||
                StepDots.Visibility != Visibility.Collapsed ||
                (OptionalEmpty.Visibility == Visibility.Visible) != (_optional.Count == 0) ||
                groups.Length != _optional.Keys.Select(x => x.Kind).Distinct().Count() ||
                cards.Any(card => card.Style != FindResource("CapabilityDetailsArrow") ||
                    card is not { Header: CheckBox, IsExpanded: false, Content: StackPanel details } ||
                    details.Children.Count != 2 || details.Children[0] is not TextBlock { Text.Length: > 0 } ||
                    details.Children[1] is not ContentControl { Content: Capability } accessory ||
                    accessory.ContentTemplate != FindResource("CapabilityAccessories")))
                throw new InvalidOperationException("可选能力页未正确加载。");
            foreach (var group in groups)
            {
                var details = Cards(group).First();
                var option = (CheckBox)details.Header;
                var previous = option.IsChecked;
                option.IsChecked = false;
                var unselectedText = SkillCount.Text;
                option.IsChecked = true;
                if (SkillCount.Text == unselectedText)
                    throw new InvalidOperationException("勾选后可选能力数量未更新。");
                details.IsExpanded = true;
                if (option.IsChecked != true) throw new InvalidOperationException("展开技术详情丢失勾选状态。");
                details.IsExpanded = false;
                option.IsChecked = previous;
            }
        }
        VerifyCapabilityAccessories();
        VerifyEarlyDependencies();
        VerifyConflictLayout();
        VerifyResultLayout();
    }

    private static void VerifyEarlyDependencies()
    {
        var called = 0;
        var fixture = new Capability(CapabilityKind.Tool, "Fixture", "Dependency preview", Dependencies:
            [new("Node.js", ">=22.20", "install-if-missing", null, Detector: "node"),
             new("npm", ">=10", "install-if-missing", null, Detector: "npm"),
             new("Python", ">=3.10", "install-if-missing", null, Detector: "python"),
             new("External", null, "require", null),
             new("Unconfigured", null, "install-if-missing", null)]);
        string? Read(CapabilityDependency d)
        {
            called++;
            return d.Detector switch { "python" => "3.13.17", "npm" => "10.1.0", _ => null };
        }
        var local = SourceCatalog.AssessDependencies(fixture, true, false, Read).Dependencies!;
        if (called != 3 || local[0].VisibleBadge != "将安装" || local[0].PreviewVersion != "当前 未检测到 → 目标 >=22.20" ||
            local[1].VisibleBadge != "将安装" || local[2].VisibleBadge != "无需安装" ||
            local[2].PreviewVersion != "当前 3.13.17 → 目标 >=3.10" || local[3].VisibleBadge != "不会自动安装" ||
            local[4].VisibleBadge != "部署时确认")
            throw new InvalidOperationException("提前检测未正确显示本机版本或安装状态。");
        if (SourceCatalog.AssessDependencies(fixture, false, false, Read).Dependencies![0].VisibleBadge != "远端不自动安装" ||
            SourceCatalog.AssessDependencies(fixture, true, true, Read).Dependencies![0].VisibleBadge != "选中后将安装")
            throw new InvalidOperationException("远端或未选能力不应显示为必装。");
    }

    private void VerifyCapabilityAccessories()
    {
        var template = (DataTemplate)FindResource("CapabilityAccessories");
        StackPanel Layout(Capability card)
        {
            var root = (StackPanel)template.LoadContent();
            root.DataContext = card;
            root.Measure(new Size(320, 500));
            root.Arrange(new Rect(new Point(), root.DesiredSize));
            root.UpdateLayout();
            return root;
        }
        var empty = Layout(new(CapabilityKind.Tool, "Fixture", "No dependencies"));
        if (empty.Children.OfType<Border>().Any(x => x.Visibility != Visibility.Collapsed))
            throw new InvalidOperationException("没有说明的能力卡片显示了空提示。");
        var sample = Layout(new(CapabilityKind.Tool, "Fixture", "Capability summary",
            Dependencies: [new("Python", ">=3.10", "install-if-missing", "Optional detail")],
            SetupDescription: "Only the configured setup description."));
        var panels = sample.Children.OfType<Border>().ToArray();
        if (panels.Length != 2 || panels.Any(x => x.Visibility != Visibility.Visible) ||
            Equals(panels[0].Background, panels[1].Background))
            throw new InvalidOperationException("依赖和初始化没有用不同的提示区。");
        static IEnumerable<TextBlock> Labels(DependencyObject n)
        {
            if (n is TextBlock t) yield return t;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(n); i++)
                foreach (var child in Labels(System.Windows.Media.VisualTreeHelper.GetChild(n, i))) yield return child;
        }
        var texts = Labels(sample).Select(x => x.Text).ToArray();
        if (!texts.Contains("Python >=3.10") || !texts.Contains("缺少时安装") ||
            !texts.Contains("Only the configured setup description.") || texts.Contains("Optional detail"))
            throw new InvalidOperationException("能力卡片未按固定格式渲染。");
    }

    private void VerifyCoreGroupFolding()
    {
        for (var i = 0; i < CoreCapabilities.Items.Count; i++)
        {
            var presenter = (ContentPresenter?)CoreCapabilities.ItemContainerGenerator.ContainerFromIndex(i)
                ?? throw new InvalidOperationException("能力列表未实例化。");
            var group = presenter.ContentTemplate?.FindName("CapabilityGroup", presenter) as Expander
                ?? throw new InvalidOperationException("能力组未使用可折叠容器。");
            var originallyExpanded = group.IsExpanded;
            VerifyGroupToggle(group);
            group.SetCurrentValue(Expander.IsExpandedProperty, false);
            group.GetBindingExpression(Expander.IsExpandedProperty)?.UpdateSource();
            if (((CapabilitySection)group.Header).IsExpanded)
                throw new InvalidOperationException("返回页面时不能保留能力组展开状态。");
            group.SetCurrentValue(Expander.IsExpandedProperty, originallyExpanded);
            group.GetBindingExpression(Expander.IsExpandedProperty)?.UpdateSource();
        }
    }

    private static void VerifyGroupToggle(Expander group)
    {
        group.ApplyTemplate();
        var toggle = group.Template.FindName("GroupToggle", group) as System.Windows.Controls.Primitives.ToggleButton;
        var content = group.Template.FindName("GroupContent", group) as ContentPresenter;
        var initial = group.IsExpanded;
        if (toggle == null || content == null || content.Visibility != (initial ? Visibility.Visible : Visibility.Collapsed))
            throw new InvalidOperationException("能力组展开状态与内容可见性不一致。");
        var peer = new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(toggle);
        var automation = (System.Windows.Automation.Provider.IToggleProvider?)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle)
            ?? throw new InvalidOperationException("分组标题无法通过辅助功能切换。");
        automation.Toggle();
        if (group.IsExpanded == initial || content.Visibility != (initial ? Visibility.Collapsed : Visibility.Visible))
            throw new InvalidOperationException("点击标题应切换能力组的展开状态。");
        automation.Toggle();
        if (group.IsExpanded != initial || content.Visibility != (initial ? Visibility.Visible : Visibility.Collapsed))
            throw new InvalidOperationException("再次点击标题应恢复原来的展开状态。");
    }

    internal void ShowResultPageForPreview(string state)
    {
        _plan = new(_root!, _wizard.Role!.Id, SelectedTools(), []);
        _resultOutcome = DeploymentOutcome.Running;
        _partialResult = state == "partial";
        _resultFollowups = _partialResult ? 1 : 0;
        _appliedChanges = state == "failed" ? 0 : 6;
        _resultSkillSummary = null;
        _attemptedSetups = state == "failed" ? [] :
            [new("fixture", "资源检查工具", "internal/example.cmd", [], ["target"], "setup-id", null)];
        _failedSetups = _partialResult ? _attemptedSetups : [];
        ClearToolSetupRows();
        if (state != "failed")
        {
            UpsertToolSetupRow(MakeToolSetupRow("fixture", "资源检查工具", _partialResult ? "error" : "ok",
                _partialResult ? "未找到所需的 Python 环境。" : "初始化完成。"));
        }
        ShowManual(_partialResult ? [new(".codex/config.toml", null, "按你的选择保留本机版本。", "")] : [], true);
        _plan.Checked = new(_root!, [], []) { Inventory = [new(CapabilityKind.Mcp, "example", "示例 MCP", "注册", [])] };
        if (state == "failed")
        {
            _resultOutcome = DeploymentOutcome.Failed;
            _resultError = "无法写入项目配置文件。请检查项目目录的写入权限。";
        }
        else UpdateSetupResultTitle();
        ShowStep(Step.Result);
        UpdateLayout();
    }

    private void VerifyResultLayout()
    {
        ShowResultPageForPreview("complete");
        if (ReportTitle.Text != "部署完成" || !ReportDescription.Text.Contains("已处理 6 项") ||
            !ResultNextHint.Text.Contains("重新打开") || ResultDiagnosticsPanel.IsVisible || !ToolSetupPanel.IsVisible ||
            ToolSetupRows.Items.Count != 1 || ((ToolSetupRowItem)ToolSetupRows.Items[0]).StatusTag != "成功" ||
            ManualArea.IsVisible || NextButton.Content as string != "关闭")
            throw new InvalidOperationException("完整部署的结果页状态不正确。");
        ShowResultPageForPreview("partial");
        if (ReportTitle.Text != "部分部署完成" || !ReportDescription.Text.Contains("保留或跳过 1 项") ||
            !ReportDescription.Text.Contains("1 个工具未初始化") || !RetryToolSetupButton.IsVisible ||
            !ToolSetupPanel.IsVisible || ToolSetupRows.Items.Count != 1 ||
            ((ToolSetupRowItem)ToolSetupRows.Items[0]).StatusTag != "失败" || !ManualArea.IsVisible)
            throw new InvalidOperationException("部分部署时应列出跳过项和可重试的工具。");
        _failedSetups = [];
        UpdateSetupResultTitle();
        Render();
        if (RetryToolSetupButton.IsVisible || ReportTitle.Text != "部分部署完成" ||
            !ReportDescription.Text.Contains("已初始化 1 个工具"))
            throw new InvalidOperationException("重试成功后应移除重试按钮，但保留跳过项目。");
        ShowResultPageForPreview("failed");
        if (ReportTitle.Text != "部署未完成" || !ReportDescription.Text.Contains("写入权限") ||
            NextButton.Content as string != "重新检查" || McpHealthButton.IsVisible || RetryToolSetupButton.IsVisible)
            throw new InvalidOperationException("部署失败时不应暗示安装成功或提供 MCP 验证。");
    }

    internal void ShowReviewPageForPreview(bool conflicts)
    {
        PrepareReviewFixture(conflicts);
        if (!conflicts) return;
        var card = (StackPanel)((Border)ConflictRows.Children[0]).Child;
        ((Expander)card.Children[1]).IsExpanded = true;
    }

    private FileEdit PrepareReviewFixture(bool conflicts)
    {
        var edit = new FileEdit(".agents/skills/example/SKILL.md",
            System.Text.Encoding.UTF8.GetBytes("标题\n旧行\n结束"),
            System.Text.Encoding.UTF8.GetBytes("标题\n新行\n结束"));
        _plan = new(_root!, _wizard.Role!.Id, SelectedTools(), Array.Empty<string>());
        var edits = conflicts ? new[] { edit } : new[] {
            new FileEdit(".agents/skills/review-summary/SKILL.md", null, [1]),
            new FileEdit(".codex/config.toml", [1], [2]),
            new FileEdit("agentenv/tools/old-check.cmd", [1], null)
        };
        _plan.Checked = new(_root!, edits, conflicts ? new[] { edit } : Array.Empty<FileEdit>())
        {
            CapabilityChanges = conflicts ? [] : [new("技能", "review-summary", "新增"),
                new("MCP", "demo", "更新"), new("工具", "old-check", "移除")],
            Manual = conflicts ? new[] { new ManualIssue(".demo/config.toml", "demo", "MCP 应保留", "核对手工设置") } : Array.Empty<ManualIssue>(),
            Recoveries = conflicts ? new[] { "恢复 MCP 本地记录" } : Array.Empty<string>(),
            OnlineMcp = new[] { new OnlineRegistration("example", "https://example.test/mcp", "TEAM_MCP_AUTH", new[] { "样例客户端" }) },
            Inventory = [new(CapabilityKind.Tool, "fixture", "Fixture tool", "部署项目工具文件",
                [new("Python", ">=3.10", "install-if-missing", null, TargetVersion: "3.13.17", CurrentVersion: "3.9.0"),
                 new("Already present", ">=22.20", "install-if-missing", null, CurrentVersion: "24.1.0"),
                 new("Unity Editor", null, "manual", null)])],
            ToolSetups = [new("fixture", "Fixture setup", "internal/script.ps1", [], ["target"], "setup-id", null)]
        };
        ShowStep(Step.Review);
        ShowReview(_plan.Checked);
        UpdateLayout();
        return edit;
    }

    private void VerifyConflictLayout()
    {
        PrepareReviewFixture(conflicts: false);
        if (ConflictArea.Visibility != Visibility.Collapsed || NoReviewChanges.Visibility != Visibility.Collapsed ||
            !Equals(AdvancedReviewDetails.Header, "部署变更") ||
            !SafeRows.Items.Cast<ReviewChange>().Select(row => row.Name).SequenceEqual(["技能 · review-summary", "MCP · demo", "工具 · old-check", "Fixture tool · Python 3.13.17"]) ||
            SafeRows.Items.Cast<ReviewChange>().Select(row => row.Action).SequenceEqual(new[] { "新增", "更新", "移除", "安装" }) == false)
            throw new InvalidOperationException("无冲突时应只显示实际能力与依赖改动。");
        var edit = PrepareReviewFixture(conflicts: true);
        var checkedPlan = _shownReview!;
        var report = (StackPanel)ConflictArea.Parent;
        if (StepDots.Visibility != Visibility.Collapsed || AdvancedReviewDetails.IsExpanded ||
            report.Children.IndexOf(ConflictArea) >= report.Children.IndexOf(AdvancedReview) ||
            report.Children.IndexOf(InventoryPanel) != report.Children.Count - 1)
            throw new InvalidOperationException("确认页应优先展示冲突，依赖排在最后。");
        var dependencyRow = (StackPanel)((Border)InventoryGroups.Children[0]).Child;
        if (ToolSetupPanel.Visibility != Visibility.Collapsed || AutomaticSetups(checkedPlan).Length != 1 ||
            InventoryGroups.Children.Count != 1 || dependencyRow.Children.OfType<CheckBox>().Any() ||
            !dependencyRow.Children.OfType<TextBlock>().Any(x => x.Text.Contains("当前 3.9.0 → 安装后 3.13.17")))
            throw new InvalidOperationException("确认页环境区只应列出需要安装的依赖。");
        if (OnlineNotice.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("部署变更不应展示在线 MCP 提示卡片。");
        var card = (StackPanel)((Border)ConflictRows.Children[0]).Child;
        var detail = (Expander)card.Children[1];
        detail.IsExpanded = true;
        var frame = (Border)detail.Content;
        var diffScroll = (ScrollViewer)frame.Child;
        var rendered = ((StackPanel)diffScroll.Content).Children.OfType<TextBlock>().ToArray();
        if (ConflictArea.Visibility != Visibility.Visible || SafeArea.Visibility != Visibility.Visible ||
            SafeRows.Items.Cast<ReviewChange>().Single().Action != "安装" ||
            ManualArea.Visibility != Visibility.Visible || !NextButton.IsEnabled || _conflictChoices[edit.Relative].IsChecked == true ||
            !rendered.Any(line => line.Text == "- 旧行" && line.Background is System.Windows.Media.SolidColorBrush { Color.R: 255 }) ||
            !rendered.Any(line => line.Text == "+ 新行" && line.Background is System.Windows.Media.SolidColorBrush { Color.G: 247 }))
            throw new InvalidOperationException("覆盖确认初始状态或红绿差异不正确。");
        _conflictChoices[edit.Relative].IsChecked = true;
        if (!NextButton.IsEnabled || ReadyCount(checkedPlan) != 2)
            throw new InvalidOperationException("选择覆盖后没有刷新可部署数量。");
        _conflictChoices[edit.Relative].IsChecked = false;
        if (!NextButton.IsEnabled || ReadyCount(checkedPlan) != 1)
            throw new InvalidOperationException("保留本机时仍应允许部署其余内容。");
        ShowReview(new(_root!, [], []));
        if (SafeArea.Visibility != Visibility.Collapsed || InventoryPanel.Visibility != Visibility.Collapsed ||
            NoReviewChanges.Visibility != Visibility.Visible)
            throw new InvalidOperationException("没有改动时不应展示空清单。");
        ShowStep(Step.Result);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_wizard.IsBusy) { _shared?.Dispose(); return; }
        e.Cancel = true;
        Status.Text = "正在写入或检查，请等待完成。";
    }
}
