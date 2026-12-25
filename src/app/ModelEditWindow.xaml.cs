using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OAIRouter.Ui;

namespace OAIRouter;

/// <summary>
/// 模型创建 / 编辑窗口：只编辑传入的草稿副本，点「保存」后返回给调用方（模型配置窗口）写入草稿列表，
/// 由模型配置窗口右下角「保存」才真正写回配置。
/// 窗口高度固定、表单区自身滚动（勾选思考模式不会拉高窗口）。
/// 选择模型后按模型库中该模型勾选的上游自动对应：只勾选一个时自动选中，勾选多个时由用户在过滤后的上游列表里自选；
/// 模型未勾选上游时仍可选任意上游。上游选择变化时按本机监听地址 + 上游前缀自动填写接口地址。
/// 添加模型时选中已有配置的模型会直接载入现有配置并改为编辑，保存即更新该配置，不再等到保存才报错。
/// 默认思考强度只列出已勾选的强度。
/// </summary>
public partial class ModelEditWindow : DialogWindow
{
    private readonly AppConfig _cfg = App.Config;
    private readonly ModelConfig _draft;
    private readonly ModelConfig? _editing;
    private readonly Func<string, ModelConfig?>? _findExisting;
    private readonly List<RouteChoice> _allRoutes;
    private readonly List<CheckBox> _levelBoxes = new();
    private ModelConfig? _loadedExisting;
    private string _matchedModelName = "";
    private bool _loading;
    private bool _syncingSwitch;

    /// <summary>保存后得到的模型配置（草稿副本）；取消时为 null。</summary>
    public ModelConfig? Result { get; private set; }

    public ModelEditWindow(ModelConfig? existing, Func<string, ModelConfig?>? findExisting = null)
    {
        InitializeComponent();
        _editing = existing;
        _findExisting = findExisting;
        _draft = existing?.Clone() ?? new ModelConfig();

        Title = Shell.Headline = existing is null ? "添加模型" : "编辑模型";
        // 高度固定为整数 DIP（非整数高度会让最后一行像素混进黑色背景，形成窗口底部黑线）
        Height = Math.Max(420, Math.Min(680, Math.Floor(SystemParameters.WorkArea.Height - 40)));

        NameBox.ItemsSource = _cfg.Models;
        _allRoutes = _cfg.Routes.Select(r => new RouteChoice(r)).ToList();

        foreach (var level in ModelConfigRules.ThinkingLevels)
        {
            var box = new CheckBox { Content = level, Margin = new Thickness(0, 0, 26, 8) };
            box.Checked += (_, _) => { if (!_loading) RebuildDefaultThinking(); };
            box.Unchecked += (_, _) => { if (!_loading) RebuildDefaultThinking(); };
            LevelPanel.Children.Add(box);
            _levelBoxes.Add(box);
        }

        foreach (var (label, value) in ModelConfigRules.InputPresets)
            InputPresetPanel.Children.Add(PresetButton(label, value, InputLimitBox));
        foreach (var (label, value) in ModelConfigRules.OutputPresets)
            OutputPresetPanel.Children.Add(PresetButton(label, value, OutputLimitBox));

        _loading = true;
        try { ApplyForm(_draft); }
        finally { _loading = false; }

        UpdateThinkingPanel();
        UpdateModelHints();
        UpdateAutoMapPreview();

        RouteBox.SelectionChanged += (_, _) => OnRouteChanged();
        DependencyPropertyDescriptor.FromProperty(ComboBox.TextProperty, typeof(ComboBox))
            .AddValueChanged(NameBox, (_, _) => OnNameChanged());
        AutoMapSwitch.Checked += (_, _) => { if (!_syncingSwitch && AutoVendorSwitch.IsChecked == true) { _syncingSwitch = true; AutoVendorSwitch.IsChecked = false; _syncingSwitch = false; } UpdateAutoMapPreview(); };
        AutoMapSwitch.Unchecked += (_, _) => UpdateAutoMapPreview();
        AutoVendorSwitch.Checked += (_, _) => { if (!_syncingSwitch && AutoMapSwitch.IsChecked == true) { _syncingSwitch = true; AutoMapSwitch.IsChecked = false; _syncingSwitch = false; } UpdateAutoMapPreview(); };
        AutoVendorSwitch.Unchecked += (_, _) => UpdateAutoMapPreview();
        ThinkingBox.Checked += (_, _) => UpdateThinkingPanel();
        ThinkingBox.Unchecked += (_, _) => UpdateThinkingPanel();

        Shell.PrimaryInvoked += (_, _) => Save();
        Shell.SecondaryInvoked += (_, _) => Close();

        Loaded += (_, _) =>
        {
            Shell.ApplyTemplate();
            if (Shell.PrimaryButton is not null) Shell.PrimaryButton.IsDefault = true;
            if (Shell.SecondaryButton is not null) Shell.SecondaryButton.IsCancel = true;
            NameBox.Focus();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (FocusedComboOpen()) return;   // 下拉展开时 Esc 先收起下拉
            e.Handled = true;
            Close();
        };
    }

    // 窗口宽高已固定（整数 DIP），不再按内容拟合。
    protected override void FitToContent() { }

    private sealed class RouteChoice
    {
        public RouteRule Route { get; }
        public string Prefix => ModelLibrary.NormalizePrefix(Route.Prefix);
        public string Display => string.IsNullOrWhiteSpace(Route.Name) ? Prefix : $"{Route.Name}（{Prefix}）";
        public RouteChoice(RouteRule route) { Route = route; }
        public override string ToString() => Display;
    }

    private Button PresetButton(string label, int value, TextBox target)
    {
        var button = new Button
        {
            Content = label,
            Style = (Style)FindResource("GhostButton"),
            Padding = new Thickness(7, 2, 7, 2),
            FontSize = 11,
            Margin = new Thickness(0, 0, 5, 6),
        };
        button.Click += (_, _) => target.Text = NumberText.Count(value);
        return button;
    }

    private RouteChoice? SelectedRoute => (RouteBox.SelectedItem as RouteChoice);

    private RouteChoice? FindRoute(string? prefix)
    {
        var normalized = ModelLibrary.NormalizePrefix(prefix);
        if (normalized.Length == 0) return null;
        return _allRoutes.FirstOrDefault(c => string.Equals(c.Prefix, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static bool SameRoute(RouteChoice? a, RouteChoice? b)
        => a is not null && b is not null && string.Equals(a.Prefix, b.Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>模型库勾选了上游时只列出这些上游（另可保留原配置的上游）；未勾选时列出全部上游。</summary>
    private List<RouteChoice> BuildRouteChoices(string[] linked, RouteChoice? keepOutsideLinked)
    {
        var choices = new List<RouteChoice>();
        if (linked.Length > 0)
        {
            foreach (var prefix in linked)
            {
                var choice = FindRoute(prefix);
                if (choice is not null && !choices.Contains(choice)) choices.Add(choice);
            }
            if (keepOutsideLinked is not null && !choices.Contains(keepOutsideLinked)) choices.Add(keepOutsideLinked);
        }
        else
        {
            choices.AddRange(_allRoutes);
        }
        return choices;
    }

    /// <summary>
    /// 把一份配置回显到表单（初始载入，以及添加模式下选中已有配置时载入）。
    /// 调用方负责 _loading 状态。按模型库对应关系过滤上游；原有配置的上游即使模型库现在没勾选也保留。
    /// </summary>
    private void ApplyForm(ModelConfig source)
    {
        if (!string.Equals(NameBox.Text ?? "", source.Name ?? "", StringComparison.Ordinal))
            NameBox.Text = source.Name ?? "";
        _matchedModelName = (source.Name ?? "").Trim();

        var linked = ModelLibrary.RoutesFor(_cfg, source.Name);
        var sourceRoute = FindRoute(source.Route);
        var choices = BuildRouteChoices(linked, sourceRoute);
        RouteBox.ItemsSource = choices;
        var select = sourceRoute ?? (linked.Length == 1 ? FindRoute(linked[0]) : null);
        RouteBox.SelectedItem = select is not null && choices.Contains(select) ? select : null;
        // 接口地址是程序内映射地址（本机监听 + 上游前缀 + /v1），按当前配置推导
        EndpointBox.Text = select is not null ? ModelConfigRules.EndpointFor(select.Route, _cfg.Port) : source.Endpoint;
        // 两个开关互斥：供应商模式优先（旧配置同时为 true 时按供应商模式）
        AutoVendorSwitch.IsChecked = source.AutoVendor;
        AutoMapSwitch.IsChecked = source.AutoMap && !source.AutoVendor;
        ToolsBox.IsChecked = source.SupportsTools;
        VisionBox.IsChecked = source.SupportsVision;
        ThinkingBox.IsChecked = source.Thinking;
        OnlyThinkingBox.IsChecked = source.OnlyThinking;
        AllowDisableBox.IsChecked = source.AllowDisableThinking;
        foreach (var box in _levelBoxes)
            box.IsChecked = source.ThinkingLevels?.Contains((string)box.Content) == true;
        InputLimitBox.Text = source.InputLimit is int input && input > 0 ? NumberText.Count(input) : "";
        OutputLimitBox.Text = source.OutputLimit is int output && output > 0 ? NumberText.Count(output) : "";
        RebuildDefaultThinking(source.DefaultThinking);
    }

    /// <summary>
    /// 选择模型后自动与上游对应：
    ///   · 模型库勾选了 1 个上游 → 自动选中并重填接口地址；
    ///   · 勾选了多个上游 → 只列出这些上游；当前选中的不在其中时清空，由用户自选；
    ///   · 没有勾选上游 → 列出全部上游，尽量保留当前选择。
    /// </summary>
    private void ApplyModelUpstreamMatch()
    {
        var name = (NameBox.Text ?? "").Trim();
        var nameChanged = !string.Equals(name, _matchedModelName, StringComparison.Ordinal);
        _matchedModelName = name;
        var linked = ModelLibrary.RoutesFor(_cfg, name);
        var current = SelectedRoute;
        var choices = BuildRouteChoices(linked, null);

        var wasLoading = _loading;
        _loading = true;
        try
        {
            RouteBox.ItemsSource = choices;
            RouteChoice? select;
            if (linked.Length == 1)
            {
                select = choices.FirstOrDefault();
                var changed = !SameRoute(current, select);
                RouteBox.SelectedItem = select;
                if (select is not null && (changed || current is null))
                    EndpointBox.Text = ModelConfigRules.EndpointFor(select.Route, _cfg.Port);
            }
            else if (linked.Length > 1)
            {
                // 换到有多个上游的模型时清空选择，由用户自选；同名文本微调时保留已选项
                select = !nameChanged && current is not null && choices.Any(c => SameRoute(c, current))
                    ? choices.First(c => SameRoute(c, current))
                    : null;
                RouteBox.SelectedItem = select;
                if (select is null) EndpointBox.Text = "";
            }
            else
            {
                select = current is not null && choices.Any(c => SameRoute(c, current))
                    ? choices.First(c => SameRoute(c, current))
                    : null;
                RouteBox.SelectedItem = select;
            }
        }
        finally { _loading = wasLoading; }

        UpdateModelHints();
        UpdateAutoMapPreview();
    }

    private void OnNameChanged()
    {
        if (_loading) return;

        // 添加模式下选中已有配置的模型：直接载入现有配置并改为编辑，保存即更新，不再等到保存才报错
        if (_editing is null)
        {
            var name = (NameBox.Text ?? "").Trim();
            var hit = name.Length > 0 ? _findExisting?.Invoke(name) : null;
            if (hit is not null && !ReferenceEquals(hit, _loadedExisting))
            {
                _loadedExisting = hit;
                _loading = true;
                try { ApplyForm(hit); }
                finally { _loading = false; }
                Title = Shell.Headline = "编辑模型";
                UpdateThinkingPanel();
                UpdateModelHints();
                UpdateAutoMapPreview();
                return;
            }
            if (hit is null && _loadedExisting is not null)
            {
                _loadedExisting = null;
                Title = Shell.Headline = "添加模型";
            }
        }

        ApplyModelUpstreamMatch();
    }

    private void OnRouteChanged()
    {
        if (_loading) return;
        // 切换上游时按本机监听地址 + 上游前缀重填接口地址
        EndpointBox.Text = ModelConfigRules.EndpointFor(SelectedRoute?.Route, _cfg.Port);
        UpdateModelHints();
        UpdateAutoMapPreview();
    }

    /// <summary>上游字段下方的说明：说明当前模型对应哪个（哪些）上游、是否需要用户自选。</summary>
    private void UpdateModelHints()
    {
        if (NameHint is not null)
        {
            if (_editing is null && _loadedExisting is not null)
            {
                NameHint.Text = $"模型「{_loadedExisting.Name}」已有配置，已载入现有配置；保存将更新它";
                NameHint.Visibility = Visibility.Visible;
            }
            else
            {
                NameHint.Visibility = Visibility.Collapsed;
            }
        }

        if (RouteHint is null) return;
        var name = (NameBox.Text ?? "").Trim();
        var linked = ModelLibrary.RoutesFor(_cfg, name);

        if (linked.Length == 0)
        {
            if (_allRoutes.Count == 0)
            {
                RouteHint.Text = "还没有上游，请先到「上游配置」里添加";
            }
            else if (name.Length > 0 && _cfg.Models.Any(m => string.Equals(m, name, StringComparison.OrdinalIgnoreCase)))
            {
                RouteHint.Text = $"模型库中未为「{name}」勾选上游，可选择任意上游";
            }
            else
            {
                RouteHint.Text = "从模型库选择模型后，会自动对应模型库中该模型勾选的上游；未勾选时可选择任意上游";
            }
            return;
        }

        var linkedNames = string.Join("、", linked.Select(p => FindRoute(p)?.Display ?? p));
        if (linked.Length == 1)
        {
            RouteHint.Text = $"已按模型库中「{name}」勾选的上游自动选择：{linkedNames}";
            return;
        }

        var selected = SelectedRoute;
        RouteHint.Text = selected is not null && linked.Contains(selected.Prefix, StringComparer.OrdinalIgnoreCase)
            ? $"模型库中「{name}」勾选了多个上游（{linkedNames}），当前选择：{selected.Display}"
            : $"模型库中「{name}」勾选了多个上游（{linkedNames}），请在「上游」中选择一个";
    }

    private void UpdateThinkingPanel()
    {
        if (ThinkingPanel is null) return;
        ThinkingPanel.Visibility = ThinkingBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>默认思考强度的选项 = 「自动」+ 当前勾选的「支持的思考强度」；原来选中的不在列表里就回到「自动」。</summary>
    private void RebuildDefaultThinking(string? prefer = null)
    {
        var levels = _levelBoxes.Where(b => b.IsChecked == true).Select(b => (string)b.Content).ToArray();
        var options = new List<string> { ModelConfigRules.ThinkingAuto };
        options.AddRange(levels);
        var keep = prefer ?? (DefaultThinkingBox.SelectedItem as string);
        DefaultThinkingBox.ItemsSource = options;
        DefaultThinkingBox.SelectedItem = keep is not null && options.Contains(keep) ? keep : ModelConfigRules.ThinkingAuto;
    }

    private void UpdateAutoMapPreview()
    {
        if (AutoMapPreview is null) return;
        var vendor = AutoVendorSwitch.IsChecked == true;
        var prefixMode = AutoMapSwitch.IsChecked == true;
        var name = (NameBox.Text ?? "").Trim();
        var route = SelectedRoute;
        var prefix = route?.Prefix ?? "";

        if (!vendor && !prefixMode)
        {
            AutoMapPreview.Text = "关闭：不自动创建模型映射，可稍后在「模型映射」里手动添加";
            return;
        }
        if (name.Length == 0 || prefix.Length == 0)
        {
            AutoMapPreview.Text = vendor
                ? "开启：填写模型名称并选择上游后，把模型原名映射为「上游名称/模型原名」"
                : "开启：填写模型名称并选择上游后，把模型原名映射为「上游前缀-模型原名」";
            return;
        }
        // 映射方向：模型原名（别名）→ 带前缀或供应商名的实际名称
        var target = ModelConfigRules.AutoMapTarget(prefix, route?.Route.Name ?? "", name, vendor);
        AutoMapPreview.Text = $"将生成映射：{name} → {target}";
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static bool TryReadLimit(string? text, out int? limit, out string error)
    {
        limit = null;
        error = "";
        var raw = (text ?? "").Trim();
        if (raw.Length == 0) return true;
        if (!NumberText.TryParseCount(raw, out var parsed) || parsed <= 0 || parsed > int.MaxValue)
        {
            error = "限制需为正整数，留空则使用上游默认值";
            return false;
        }
        limit = (int)parsed;
        return true;
    }

    private void Save()
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var name = (NameBox.Text ?? "").Trim();
        if (name.Length == 0) { Fail("请填写模型名称"); return; }
        var existing = _findExisting?.Invoke(name);
        if (existing is not null && !ReferenceEquals(existing, _loadedExisting) && !ReferenceEquals(existing, _editing))
        { Fail($"模型「{name}」已经有配置了，请直接修改它"); return; }

        var route = SelectedRoute;
        if (route is null) { Fail("请选择上游；还没有上游时先到「上游配置」里添加"); return; }

        var endpoint = (EndpointBox.Text ?? "").Trim();
        if (endpoint.Length == 0) { Fail("接口地址不能为空"); return; }
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        { Fail("接口地址需为 HTTP(S) 地址"); return; }

        if (!TryReadLimit(InputLimitBox.Text, out var inputLimit, out var limitError) ||
            !TryReadLimit(OutputLimitBox.Text, out var outputLimit, out limitError))
        { Fail(limitError); return; }

        var thinking = ThinkingBox.IsChecked == true;
        var defaultThinking = (string?)DefaultThinkingBox.SelectedItem ?? ModelConfigRules.ThinkingAuto;
        var levels = _levelBoxes.Where(b => b.IsChecked == true).Select(b => (string)b.Content).ToArray();
        if (thinking && defaultThinking != ModelConfigRules.ThinkingAuto && !levels.Contains(defaultThinking))
        { Fail($"默认思考强度「{defaultThinking}」需要包含在支持的思考强度里"); return; }

        _draft.Name = name;
        _draft.Route = route.Prefix;
        _draft.Endpoint = endpoint;
        var vendor = AutoVendorSwitch.IsChecked == true;
        _draft.AutoVendor = vendor;
        _draft.AutoMap = !vendor && AutoMapSwitch.IsChecked == true;
        _draft.SupportsTools = ToolsBox.IsChecked == true;
        _draft.SupportsVision = VisionBox.IsChecked == true;
        _draft.Thinking = thinking;
        _draft.OnlyThinking = thinking && OnlyThinkingBox.IsChecked == true;
        _draft.AllowDisableThinking = thinking && AllowDisableBox.IsChecked == true;
        _draft.DefaultThinking = defaultThinking;
        _draft.ThinkingLevels = levels;
        _draft.InputLimit = inputLimit;
        _draft.OutputLimit = outputLimit;

        Result = _draft;
        // 以模态对话框打开时同时给出 DialogResult；非模态（如测试）只关闭窗口
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
        Close();
    }

    /// <summary>当前焦点是否在已展开的下拉框里（Esc 先收起下拉，不关窗口）。</summary>
    private static bool FocusedComboOpen()
    {
        for (DependencyObject? current = Keyboard.FocusedElement as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ComboBox { IsDropDownOpen: true }) return true;
        return false;
    }
}
