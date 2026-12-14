
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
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

    private static readonly string[] Steps = { "岗位", "客户端", "公共能力", "领域能力", "可选能力", "检查与确认", "安装结果" };
    private sealed record CapabilitySection(CapabilityKind Kind, string Title, string Subtitle, string Icon,
        string Ink, string Tint, string Outline, int Count, Capability[] Items)
    {
        public bool IsExpanded { get; set; } = true;

        internal static CapabilitySection Create(CapabilityKind kind, Capability[] items, int? count = null) => kind switch
        {
            CapabilityKind.Spec => new(kind, "Spec · 规范", "项目约定、流程和验收标准",
                "M3,1 H10 L14,5 V15 H3 Z M10,1 V5 H14 M5,8 H11 M5,11 H11",
                "#244E7B", "#F1F6FC", "#DFE9F5", count ?? items.Length, items),
            CapabilityKind.Skill => new(kind, "Skill · 技能", "让 AI 按既定步骤完成一类工作",
                "M8,1 L9.8,6.2 L15,8 L9.8,9.8 L8,15 L6.2,9.8 L1,8 L6.2,6.2 Z",
                "#60437C", "#F7F2FA", "#EDE2F3", count ?? items.Length, items),
            CapabilityKind.Mcp => new(kind, "MCP · 工具服务", "给 AI 客户端接入可调用的外部工具",
                "M5,1 V5 M11,1 V5 M3,5 H13 V8 C13,11 10,12 8,12 C6,12 3,11 3,8 Z M8,12 V15",
                "#285A4C", "#EFF7F3", "#DAEDE3", count ?? items.Length, items),
            CapabilityKind.Tool => new(kind, "Tool · 项目工具", "项目提供的脚本或 CLI，由使用者另行准备和运行",
                "M1,3 H15 V13 H1 Z M4,6 L6,8 L4,10 M8,10 H12",
                "#705021", "#FBF6EB", "#EFE3CA", count ?? items.Length, items),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }
    private Capability[] _common = Array.Empty<Capability>();
    private Capability[] _domain = Array.Empty<Capability>();
    private CapabilitySection[] _commonSections = Array.Empty<CapabilitySection>();
    private CapabilitySection[] _domainSections = Array.Empty<CapabilitySection>();

    private static CapabilitySection[] GroupCapabilities(Capability[] capabilities) =>
        capabilities.GroupBy(item => item.Kind).OrderBy(group => group.Key)
            .Select(group => CapabilitySection.Create(group.Key, group.ToArray())).ToArray();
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
    private PortableTransaction? _shownReview;
    private readonly Dictionary<string, CheckBox> _setupChoices = new(StringComparer.OrdinalIgnoreCase);
    private ToolSetupPlan[] _attemptedSetups = Array.Empty<ToolSetupPlan>();
    private ToolSetupPlan[] _failedSetups = Array.Empty<ToolSetupPlan>();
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
            var origin = new DirectoryInfo(AppContext.BaseDirectory);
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
            foreach (var tool in _tools)
                tool.Value.IsChecked = _previous.Tools.Length == 0 ? tool.Key == preferred : _previous.Tools.Contains(tool.Key);
            if (_localSource == null)
            {
                _error = "没有找到随附环境包。填写局域网共享路径后即可继续。";

                SourceMessage.Text = _error;
            }
        }
        catch (Exception ex) { _error = ex.Message; }
        _loaded = true;
        ShowStep(Step.Role);
        Initialization = _clientReady && _localSource != null ? LoadLocalAsync(initial: true) : Task.CompletedTask;
    }

    private void BuildClientCards()
    {
        foreach (var client in _adapters.Values)
        {
            var row = new DockPanel();
            row.Children.Add(ClientArtwork.Create(client));
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(new TextBlock { Text = client.Label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            if (!client.BuiltIn)
                labels.Children.Add(new TextBlock { Text = client.Shape == McpShape.None ? "本地适配 · 不注册 MCP" :
                    "本地适配",
                    Style = (Style)FindResource("Secondary"), FontSize = 11 });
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
            label.Children.Add(new TextBlock { Text = role.Label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            label.Children.Add(new TextBlock { Text = "使用该岗位的专属能力", FontSize = 12,
                Style = (Style)FindResource("Secondary"), Margin = new Thickness(0, 3, 0, 0) });
            var radio = new RadioButton {
                Content = label, GroupName = "DeploymentRole", Tag = role, Style = (Style)FindResource("OptionCard")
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
            var catalog = await Task.Run(() => SourceCatalog.Load(snapshot, _root, _adapters));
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
            SourceMessage.Text = initial ? "已读入随附环境。" : "已切回随附环境。";
        }
        catch (Exception ex)
        {
            if (initial)
            {
                _error = ex.Message;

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
            _commonSections = GroupCapabilities(_common);
            _domainSections = GroupCapabilities(_domain);
            _optional.Clear();
            SkillsPanel.Children.Clear();
            var selectedClients = SelectedTools();
            foreach (var group in info.Optional.GroupBy(item => item.Card.Kind))
            {
                var cards = group.ToArray();
                var section = CapabilitySection.Create(group.Key, cards.Select(x => x.Card).ToArray());
                var choices = new StackPanel();
                var expander = new Expander {
                    Header = section, HeaderTemplate = (DataTemplate)FindResource("CapabilityHeading"),
                    Style = (Style)FindResource("CapabilityExpander"), IsExpanded = true, Content = choices
                };
                System.Windows.Automation.AutomationProperties.SetName(expander, section.Title);
                SkillsPanel.Children.Add(expander);
                foreach (var option in cards)
                {
                    var (id, card) = option;
                    var row = new StackPanel();
                    row.Children.Add(new TextBlock { Text = card.Title, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
                    row.Children.Add(new TextBlock { Text = card.OriginalName ?? id, Style = (Style)FindResource("IdentifierText") });
                    row.Children.Add(new TextBlock { Text = card.Description, Style = (Style)FindResource("Secondary"), FontSize = 12, Margin = new Thickness(0, 4, 0, 0) });
                    row.Children.Add(new ContentControl { Content = card,
                        ContentTemplate = (DataTemplate)FindResource("CapabilityAccessories"),
                        HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false });
                    var remembered = card.Kind switch
                    {
                        CapabilityKind.Tool => _previous.OptionalTools,
                        CapabilityKind.Mcp => _previous.OptionalMcp,
                        _ => _previous.Optional
                    };
                    var existing = (_previous.Role == r.Id && remembered.Contains(id, StringComparer.OrdinalIgnoreCase)) ||
                        (card.Kind == CapabilityKind.Skill && selectedClients.Any(client => catalog.InstalledSkills.Contains((client, id))));
                    var box = new CheckBox { Content = row, IsChecked = existing, Style = (Style)FindResource("OptionCard"),
                        Margin = new Thickness(0, 0, 0, 9) };
                    System.Windows.Automation.AutomationProperties.SetName(box, card.Title);
                    System.Windows.Automation.AutomationProperties.SetHelpText(box, $"{id}。{card.Description}");
                    box.Checked += Changed;
                    box.Unchecked += Changed;
                    _optional.Add((card.Kind, id), (box, card.Title));
                    choices.Children.Add(box);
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
        StepLabel.Text = $"{(int)_wizard.Step + 1} / {Steps.Length} · {Steps[(int)_wizard.Step]}";
        var current = (int)_wizard.Step;
        StepDots.ItemsSource = Steps.Select((label, i) => new {
            Label = label,
            Marker = i < current ? "✓" : (i + 1).ToString(),
            Fill = FindResource(i == current ? "Accent" : i < current ? "SelectedSurface" : "HoverSurface"),
            NumberInk = FindResource(i == current ? "Paper" : i < current ? "Accent" : "InkMuted"),
            LabelInk = FindResource(i == current ? "Accent" : "InkMuted"),
            Line = FindResource(i <= current ? "Accent" : "Hairline")
        }).ToArray();
        ConfigurePage.Visibility = _wizard.Step < Step.Review ? Visibility.Visible : Visibility.Collapsed;
        RolePage.Visibility = _wizard.Step == Step.Role ? Visibility.Visible : Visibility.Collapsed;
        ClientPage.Visibility = _wizard.Step == Step.Client ? Visibility.Visible : Visibility.Collapsed;
        CorePage.Visibility = _wizard.Step is Step.Common or Step.Domain ? Visibility.Visible : Visibility.Collapsed;
        SkillPage.Visibility = _wizard.Step == Step.Optional ? Visibility.Visible : Visibility.Collapsed;
        ReportPage.Visibility = _wizard.Step >= Step.Review ? Visibility.Visible : Visibility.Collapsed;
        ReviewSummary.Visibility = _wizard.Step == Step.Review ? Visibility.Visible : Visibility.Collapsed;
        var capabilities = _wizard.Step == Step.Common ? _common : _domain;
        var sections = _wizard.Step == Step.Common ? _commonSections : _domainSections;
        if (!ReferenceEquals(CoreCapabilities.ItemsSource, sections)) CoreCapabilities.ItemsSource = sections;
        var toolCount = capabilities.Count(x => x.Kind == CapabilityKind.Tool);
        var deployCount = capabilities.Length - toolCount;
        CoreCount.Text = capabilities.Length == 0 ? "这里没有额外能力，可以直接继续。" :
            toolCount == 0 ? $"{deployCount} 项随环境部署" : $"{deployCount} 项随环境部署 · {toolCount} 项工具会同步到本地";
        (PageTitle.Text, PageDescription.Text) = _wizard.Step switch {
            Step.Role => (Copy("roleTitle","选择部署环境"), Copy("roleDescription","先选岗位，再选择要配置的 AI 客户端。")),
            Step.Client => (Copy("clientTitle","选择 AI 客户端"), Copy("clientDescription","可以多选。部署器只配置已选客户端，不安装或登录客户端。")),
            Step.Common => (Copy("commonTitle","公共能力"), Copy("commonDescription","团队共享的规范、技能和工具。工具文件会同步到本地，不会启动或安装运行依赖。")),
            Step.Domain => (Copy("domainTitle","领域能力"), Copy("domainDescription","以下能力来自「{role}」环境。工具文件会同步到本地，不会启动或安装运行依赖。").Replace("{role}",_wizard.Role?.Label ?? "",StringComparison.Ordinal)),
            _ => (Copy("optionalTitle","可选能力"), Copy("optionalDescription","按类型勾选。取消工具或 MCP 只会清理未被修改的托管内容。"))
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
        CurrentSource.Text = "当前来源：" + sourceLabel;
        SharedPath.IsEnabled = !_wizard.IsBusy && _clientReady;
        ReadSharedButton.IsEnabled = !_wizard.IsBusy && _clientReady;
        UseLocalButton.Visibility = _shared != null && _localSource != null ? Visibility.Visible : Visibility.Collapsed;
        UseLocalButton.IsEnabled = !_wizard.IsBusy;
        RolesPanel.IsEnabled = !_wizard.IsBusy && SourceTabMatches;
        DoctorButton.IsEnabled = !_wizard.IsBusy && _root != null;
        ResultDoctorButton.IsEnabled = !_wizard.IsBusy && _root != null;
        ResultDoctorButton.Visibility = _wizard.Step == Step.Result && !_wizard.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        RoleProjectInfo.Text = _error == null ? $"{_root}\n" +
            $"岗位环境　{roleLocal} → {Unknown(_targetVersion,"未指定")}\n" +
            $"公共环境　{Unknown(installedCommon,"未部署")} → {Unknown(_commonVersion,"未指定")}\n" +
            "工具与工作流随环境包部署，不安装全局 CLI。" +
            (_previous.Incomplete ? "\n上次只部署了部分内容；版本显示为最近一次完整部署。" : "") : 
            (_root == null ? _error : $"本地部署目标：{_root}\n{_error}");

        ProjectInfo.Text = _root ?? "";
        var selected = SelectedTools();
        ClientCount.Text = $"已选 {selected.Length} 个客户端";
        SkillCount.Text = _optional.Count == 0 ? "此岗位没有可选能力，可以直接继续。" :
            $"已选 {_optional.Count(s => s.Value.Box.IsChecked == true)} / {_optional.Count} 项";
        if (_plan != null)
            Summary.Text = $"岗位  {_wizard.Role?.Label ?? _plan.Role}\n项目  {_plan.Root}\n来源  {sourceLabel}\n客户端  {string.Join("、", _adapters.Values.Where(c => _plan.Tools.Contains(c.Id)).Select(c => c.Label))}\n可选能力  {(!_optional.Values.Any(v => v.Box.IsChecked == true) ? "不新增" : string.Join("、", _optional.Values.Where(v => v.Box.IsChecked == true).Select(v => v.Title)))}";
        Impact.Text = "能力部署到项目本地，MCP 只注册不启动。运行依赖仅按你勾选的工具初始化项安装，不提交 SVN。";
        BackButton.Visibility = _wizard.Step == Step.Role ? Visibility.Collapsed : Visibility.Visible;
        BackButton.IsEnabled = !_wizard.IsBusy;
        InventoryPanel.Visibility = _wizard.Step == Step.Review && _shownReview?.Inventory.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        ToolSetupPanel.Visibility = _wizard.Step == Step.Result && _attemptedSetups.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        RetryToolSetupButton.Visibility = _wizard.Step == Step.Result && _failedSetups.Length > 0 && !_wizard.IsBusy
            ? Visibility.Visible : Visibility.Collapsed;
        McpOverridePanel.Visibility = _wizard.Step == Step.Review && _mcpChoices.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        OnlineNotice.Visibility = _wizard.Step == Step.Review && _shownReview?.OnlineMcp.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SafeArea.Visibility = _wizard.Step == Step.Review && _shownReview != null ? Visibility.Visible : Visibility.Collapsed;
        ConflictArea.Visibility = _wizard.Step == Step.Review && _conflictChoices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ManualArea.Visibility = ManualRows.Children.Count > 0 &&
            (_wizard.Step == Step.Review || (_wizard.Step == Step.Result && _partialResult))
            ? Visibility.Visible : Visibility.Collapsed;
        CopyButton.Visibility = _wizard.Step >= Step.Review && !_wizard.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = _wizard.IsBusy ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = _wizard.Step switch {
            Step.Optional => "检查计划", Step.Review when _wizard.IsBusy => "检查中",
            Step.Review when McpChoicesChanged() => "检查所选 MCP 替换",
            Step.Review when _readyToApply && _shownReview is { } review &&
                (review.Manual.Count > 0 || _conflictChoices.Values.Any(x => x.IsChecked != true)) =>
                    ReadyCount(review) > 0 ? $"部署可用的 {ReadyCount(review)} 项" :
                        "保留本机并完成",
            Step.Review when _readyToApply => switchingRole ? "切换岗位部署" : upgrade ? "开始升级" : "开始部署",
            Step.Review => "重新检查",
            Step.Result when _wizard.IsBusy => "部署中", Step.Result => "完成", _ => "继续"
        };
        NextButton.IsEnabled = !_wizard.IsBusy && (_wizard.Step >= Step.Review || (_error == null && _wizard.Role != null && _root != null)) &&
            (_wizard.Step != Step.Client || selected.Length > 0) &&
            (_wizard.Step != Step.Role || SourceTabMatches);
        NextButton.IsDefault = _wizard.Step != Step.Review || !_readyToApply || McpChoicesChanged();
    }

    private int ReadyCount(PortableTransaction plan) => plan.SafeFileCount + plan.Recoveries.Count +
        _conflictChoices.Values.Count(x => x.IsChecked == true);

    private void RefreshConflictConsent()
    {
        if (_shownReview is not { } plan) return;
        var kept = _conflictChoices.Values.Count(x => x.IsChecked != true);
        ConflictTitle.Text = $"需要你决定 · {plan.Conflicts.Count} 项";
        ReportTitle.Text = "部署检查结果";
        ReportDescription.Text = $"可部署 {ReadyCount(plan)} 项 · 保留本机 {kept} 项 · 需手工处理 {plan.Manual.Count} 项。未写入项目。";
        Status.Text = "确认后才会写入；未选覆盖的文件会保留。";
        _readyToApply = true;
        Render();
    }

    private void ShowReview(PortableTransaction? plan)
    {
        _shownReview = plan;
        InventoryGroups.Children.Clear();
        _dependencyStatuses.Clear();
        OnlineEntries.ItemsSource = plan?.OnlineMcp.Select(item => item.Id + " · " + item.Url +
            (item.CredentialName is { } name ? "\n凭据引用：" + name : "") +
            "\n" + (item.Clients.Length == 0 ? "所选客户端不会自动注册此项" : "适用客户端：" + string.Join("、", item.Clients))).ToArray();
        _conflictChoices.Clear();
        _setupChoices.Clear();
        ToolSetupStatus.Text = "";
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
        SafeChanges.IsExpanded = false;
        SafeRows.ItemsSource = null;
        ShowManual(Array.Empty<ManualIssue>(), false);
        if (plan == null) { Render(); return; }
        ShowInventory(plan);
        var conflictPaths = plan.Conflicts.Select(x => x.Relative).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var safe = plan.Edits.Where(x => x.Relative != PortableEngine.StatePath && !conflictPaths.Contains(x.Relative))
            .Select(x => $"{(x.Before == null ? "新增" : x.After == null ? "移除旧版" : "更新")} · {x.Relative}")
            .Concat(plan.Recoveries).ToArray();
        SafeChanges.Header = $"可直接部署 · {safe.Length} 项";
        SafeRows.ItemsSource = safe.Length == 0 ? new[] { "没有需直接更新的文件或配置。" } : safe;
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

    private readonly List<(string Id, string Label, TextBlock Text)> _dependencyStatuses = new();

    private void ShowInventory(PortableTransaction plan)
    {
        foreach (var kind in new[] { CapabilityKind.Tool, CapabilityKind.Mcp, CapabilityKind.Skill, CapabilityKind.Spec })
        {
            var items = plan.Inventory.Where(x => x.Kind == kind).ToArray();
            if (items.Length == 0) continue;
            var rows = new StackPanel();
            var title = kind switch { CapabilityKind.Tool => "工具", CapabilityKind.Mcp => "MCP",
                CapabilityKind.Skill => "Skill", _ => "Spec 规范" };
            var group = new Expander { Header = $"{title} · {items.Length} 项",
                IsExpanded = kind is CapabilityKind.Tool or CapabilityKind.Mcp, Content = rows,
                Margin = new Thickness(0, 3, 0, 5) };
            InventoryGroups.Children.Add(group);
            foreach (var item in items)
            {
                var row = new StackPanel();
                row.Children.Add(new TextBlock { Text = item.Title, FontWeight = FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap });
                var identity = item.Title == item.Id ? item.Action : $"{item.Id} · {item.Action}";
                row.Children.Add(new TextBlock { Text = identity, Style = (Style)FindResource("Secondary"),
                    FontSize = 11, Margin = new Thickness(0, 2, 0, 0) });
                  if (kind == CapabilityKind.Tool && item.Dependencies.Any(d => d.Probe != null))
                      AddProbeControl(row, item.Id);
                var setup = kind == CapabilityKind.Tool
                    ? plan.ToolSetups.FirstOrDefault(x => x.Id.Equals(item.Id, StringComparison.OrdinalIgnoreCase)) : null;
                var install = setup == null ? [] : item.Dependencies
                    .Where(d => d.Action is "install" or "install-if-missing").ToArray();
                foreach (var dependency in install)
                {
                    var text = new TextBlock { TextWrapping = TextWrapping.Wrap, ToolTip = dependency.Detail,
                        Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(45, 83, 127)),
                        FontSize = 12, Margin = new Thickness(0, 4, 0, 0) };
                    row.Children.Add(text);
                    _dependencyStatuses.Add((item.Id, $"{dependency.Identity} · {dependency.BadgeLabel}", text));
                }
                if (setup != null)
                {
                    var box = new CheckBox
                    {
                        Content = install.Length == 0 ? "运行初始化（未声明安装依赖）" : "安装上述依赖并初始化",
                        ToolTip = setup.Description,
                        Margin = new Thickness(0, 7, 0, 0)
                    };
                    System.Windows.Automation.AutomationProperties.SetName(box, $"确认初始化 {item.Title}");
                    _setupChoices.Add(item.Id, box);
                    box.Checked += (_, _) => RefreshInventorySetupStatus();
                    box.Unchecked += (_, _) => RefreshInventorySetupStatus();
                    row.Children.Add(box);
                }
                rows.Children.Add(new Border { Child = row, Style = (Style)FindResource("CardShell"),
                    Padding = new Thickness(9, 7, 9, 7), Margin = new Thickness(10, 4, 1, 3) });
            }
        }
        RefreshInventorySetupStatus();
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

    private void RefreshInventorySetupStatus()
    {
        if (_shownReview is not { } plan) return;
        var count = _setupChoices.Values.Count(x => x.IsChecked == true);
        InventoryInfo.Text = $"已选 {plan.Inventory.Length} 项能力 · 已勾选 {count} 项工具初始化。内容相同不会重写；文件差异见下方。";
        foreach (var (id, label, text) in _dependencyStatuses)
            text.Text = label + (_setupChoices.TryGetValue(id, out var box)
                ? box.IsChecked == true ? " · 已勾选初始化" : " · 未勾选，不安装"
                : " · 此来源不自动执行");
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
        ShowStep(_wizard.Step >= Step.Review ? Step.Optional : (_wizard.Step == Step.Role ? Step.Role : _wizard.Step - 1));
    }

    private void CopySummary(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(Summary.Text + "\n" + Status.Text); }
        catch (System.Runtime.InteropServices.COMException) { Status.Text += "（剪贴板暂不可用）"; }
    }

    private async void Next(object sender, RoutedEventArgs e)
    {
        if (_wizard.IsBusy || !NextButton.IsEnabled) return;
        if (_wizard.Step < Step.Optional) { ShowStep(_wizard.Step + 1); return; }
        if (_wizard.Step == Step.Optional)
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
        McpHealthPanel.Visibility = Visibility.Collapsed;
        McpHealthText.Text = "";
        ReportTitle.Text = apply ? "正在部署项目环境" : "检查部署计划";
        ReportDescription.Text = apply ? "正在按已选范围写入；未选覆盖的文件保持原样。" : "检查配置和文件；会区分可直接部署、需要决定和需手工处理。";
        LogBox.Clear();
        LogExpander.IsExpanded = !apply;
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
                var result = await CliBridge.ApplyAsync(plan, planId, approved);
                lines.AddRange(result.Log);
                _attemptedSetups = snapshot.ToolSetups.Where(s => _setupChoices.TryGetValue(s.Id, out var box) &&
                    box.IsChecked == true).ToArray();
                if (_attemptedSetups.Length > 0)
                {
                    Render();
                    await RunToolSetups(plan.Root, _attemptedSetups);
                }
                var selected = approved.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var kept = snapshot.Conflicts.Where(x => !selected.Contains(x.Relative))
                    .Select(x => new ManualIssue(x.Relative, null, "按你的选择保留本机版本。", ""));
                var followups = snapshot.Manual.Concat(kept).ToArray();
                _partialResult = followups.Length != 0;
                ShowManual(followups, true);
                ReportTitle.Text = _partialResult ? "部分部署完成" : "部署完成";
                var made = snapshot.SafeFileCount + snapshot.Recoveries.Count + selected.Count;
                ReportDescription.Text = $"已处理 {made} 项。" +
                    (_partialResult ? $"保留或跳过 {followups.Length} 项；未把本次目标版本记为完整部署。" : "") +
                    "请重启已配置的客户端。";
                McpHealthPanel.Visibility = Visibility.Visible;
                Status.Text = _partialResult ? "部分部署完成，未覆盖保留项" : "已完成";
            }
            LogBox.Text = string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            ReportTitle.Text = apply ? "部署未完成" : "检查未通过";
            ReportDescription.Text = ex.Message;
            LogExpander.IsExpanded = true;
            LogBox.Text = ex.Message;
            Status.Text = "有问题，请先处理";
        }
        finally { _wizard.IsBusy = false; Render(); }
    }

    private async Task RunToolSetups(string root, ToolSetupPlan[] steps)
    {
        var done = new List<string>();
        var failed = new List<ToolSetupPlan>();
        foreach (var step in steps)
        {
            ToolSetupStatus.Text = string.Join(Environment.NewLine, done.Append($"正在初始化 {step.Label}……"));
            try
            {
                var outcome = await CliBridge.SetupToolAsync(root, step);
                done.Add($"{step.Label}：{outcome.Message}" + (outcome.FollowUp is { } note ? " " + note : ""));
                if (!outcome.Ok) failed.Add(step);
            }
            catch (Exception ex)
            {
                failed.Add(step);
                done.Add($"{step.Label} 未初始化：{ex.Message}");
            }
        }
        _failedSetups = failed.ToArray();
        ToolSetupStatus.Text = string.Join(Environment.NewLine, done);
    }

    private async void RetryToolSetup(object sender, RoutedEventArgs e)
    {
        if (_plan == null || _wizard.IsBusy || _failedSetups.Length == 0) return;
        _wizard.IsBusy = true;
        Render();
        try { await RunToolSetups(_plan.Root, _failedSetups); }
        finally { _wizard.IsBusy = false; Render(); }
    }

    private async void CheckDeployedMcp(object sender, RoutedEventArgs e)
    {
        if (_plan is not { } plan || _wizard.IsBusy) return;
        _wizard.IsBusy = true;
        McpHealthButton.IsEnabled = false;
        McpHealthText.Text = "正在验证 MCP 握手和工具列表……";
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

    internal void VerifyCapabilityLayout(string? expectedLocalClient = null, int? expectedBundledCount = null)
    {
        if (Icon == null || BrandPrompt.Data == null ||
            (DefaultBrandGlyph.Visibility != Visibility.Visible &&
             (BrandLogo.Visibility != Visibility.Visible || BrandLogo.Source == null)))
            throw new InvalidOperationException("应用图标或页眉标识未加载。");
        if (!DoctorButton.IsEnabled) throw new InvalidOperationException("环境体检入口不可用。");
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
            VerifyCoreGroupFolding();
            ShowStep(Step.Domain);
            UpdateLayout();
            if (PageTitle.Text != Copy("domainTitle","领域能力") || CoreCapabilities.Items.Cast<CapabilitySection>().Sum(g => g.Items.Length) != _domain.Length)
                throw new InvalidOperationException("领域能力页没有正确区分来源。");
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
            var groups = SkillsPanel.Children.OfType<Expander>().ToArray();
            var boxes = groups.SelectMany(group => ((StackPanel)group.Content).Children.OfType<CheckBox>()).ToArray();
            if (PageTitle.Text != Copy("optionalTitle","可选能力") || boxes.Length != _optional.Count ||
                groups.Length != _optional.Keys.Select(x => x.Kind).Distinct().Count() ||
                boxes.Any(box => box.Content is not StackPanel panel || panel.Children.Count != 4 ||
                    panel.Children[1] is not TextBlock { Text.Length: > 0 } ||
                    panel.Children[3] is not ContentControl { Content: Capability } accessory ||
                    accessory.ContentTemplate != FindResource("CapabilityAccessories")))
                throw new InvalidOperationException("可选能力页未正确加载。");
            foreach (var group in groups)
            {
                var option = ((StackPanel)group.Content).Children.OfType<CheckBox>().First();
                var previous = option.IsChecked;
                option.IsChecked = true;
                VerifyGroupToggle(group);
                if (option.IsChecked != true) throw new InvalidOperationException("折叠分组丢失可选能力的勾选状态。");
                option.IsChecked = previous;
            }
        }
        VerifyCapabilityAccessories();
        VerifyConflictLayout();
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
            VerifyGroupToggle(group);
            group.SetCurrentValue(Expander.IsExpandedProperty, false);
            group.GetBindingExpression(Expander.IsExpandedProperty)?.UpdateSource();
            if (((CapabilitySection)group.Header).IsExpanded)
                throw new InvalidOperationException("返回页面时不能保留能力组展开状态。");
            group.SetCurrentValue(Expander.IsExpandedProperty, true);
            group.GetBindingExpression(Expander.IsExpandedProperty)?.UpdateSource();
        }
    }

    private static void VerifyGroupToggle(Expander group)
    {
        group.ApplyTemplate();
        var toggle = group.Template.FindName("GroupToggle", group) as System.Windows.Controls.Primitives.ToggleButton;
        var content = group.Template.FindName("GroupContent", group) as ContentPresenter;
        if (toggle == null || content == null || !group.IsExpanded || content.Visibility != Visibility.Visible)
            throw new InvalidOperationException("能力组应默认展开。");
        var peer = new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(toggle);
        var automation = (System.Windows.Automation.Provider.IToggleProvider?)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle)
            ?? throw new InvalidOperationException("分组标题无法通过辅助功能切换。");
        automation.Toggle();
        if (group.IsExpanded || content.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("点击标题应收起能力组。");
        automation.Toggle();
        if (!group.IsExpanded || content.Visibility != Visibility.Visible)
            throw new InvalidOperationException("再次点击标题应展开能力组。");
    }

    private void VerifyConflictLayout()
    {
        var edit = new FileEdit(".agents/skills/example/SKILL.md",
            System.Text.Encoding.UTF8.GetBytes("标题\n旧行\n结束"),
            System.Text.Encoding.UTF8.GetBytes("标题\n新行\n结束"));
        _plan = new(_root!, _wizard.Role!.Id, SelectedTools(), Array.Empty<string>());
        _plan.Checked = new(_root!, new[] { edit }, new[] { edit })
        {
            Manual = new[] { new ManualIssue(".demo/config.toml", "demo", "MCP 应保留", "核对手工设置") },
            Recoveries = new[] { "恢复 MCP 本地记录" },
            OnlineMcp = new[] { new OnlineRegistration("example", "https://example.test/mcp", "TEAM_MCP_AUTH", new[] { "样例客户端" }) },
            Inventory = [new(CapabilityKind.Tool, "fixture", "Fixture tool", "部署项目工具文件",
                [new("Python", ">=3.10", "install-if-missing", null), new("Unity Editor", null, "manual", null)])],
            ToolSetups = [new("fixture", "Fixture setup", "internal/script.ps1", [], ["target"], "setup-id", null)]
        };
        ShowStep(Step.Review);
        ShowReview(_plan.Checked);
        UpdateLayout();
        if (ToolSetupPanel.Visibility != Visibility.Collapsed || _setupChoices["fixture"].IsChecked == true ||
            _dependencyStatuses.Count != 1 || !_dependencyStatuses[0].Text.Text.Contains("Python >=3.10") ||
            !_dependencyStatuses[0].Text.Text.Contains("未勾选"))
            throw new InvalidOperationException("确认页必须只在工具项下列出会安装的依赖，且默认不运行。");
        _setupChoices["fixture"].IsChecked = true;
        if (!_dependencyStatuses[0].Text.Text.Contains("已勾选初始化"))
            throw new InvalidOperationException("勾选后的依赖安装状态未刷新。");
        _setupChoices["fixture"].IsChecked = false;
        if (OnlineNotice.Visibility != Visibility.Visible || !OnlineEntries.Items.Cast<string>().Any(entry =>
            entry.Contains("https://example.test/mcp", StringComparison.Ordinal) && entry.Contains("TEAM_MCP_AUTH", StringComparison.Ordinal)))
            throw new InvalidOperationException("在线 MCP 的地址和凭据变量名没有展示在确认页。");
        var card = (StackPanel)((Border)ConflictRows.Children[0]).Child;
        var detail = (Expander)card.Children[1];
        detail.IsExpanded = true;
        var frame = (Border)detail.Content;
        var diffScroll = (ScrollViewer)frame.Child;
        var rendered = ((StackPanel)diffScroll.Content).Children.OfType<TextBlock>().ToArray();
        if (ConflictArea.Visibility != Visibility.Visible || SafeArea.Visibility != Visibility.Visible ||
            ManualArea.Visibility != Visibility.Visible || !NextButton.IsEnabled || _conflictChoices[edit.Relative].IsChecked == true ||
            !rendered.Any(line => line.Text == "- 旧行" && line.Background is System.Windows.Media.SolidColorBrush { Color.R: 255 }) ||
            !rendered.Any(line => line.Text == "+ 新行" && line.Background is System.Windows.Media.SolidColorBrush { Color.G: 247 }))
            throw new InvalidOperationException("覆盖确认初始状态或红绿差异不正确。");
        _conflictChoices[edit.Relative].IsChecked = true;
        if (!NextButton.IsEnabled || ReadyCount(_plan.Checked) != 2)
            throw new InvalidOperationException("选择覆盖后没有刷新可部署数量。");
        _conflictChoices[edit.Relative].IsChecked = false;
        if (!NextButton.IsEnabled || ReadyCount(_plan.Checked) != 1)
            throw new InvalidOperationException("保留本机时仍应允许部署其余内容。");
        ShowStep(Step.Result);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_wizard.IsBusy) { _shared?.Dispose(); return; }
        e.Cancel = true;
        Status.Text = "正在写入或检查，请等待完成。";
    }
}
