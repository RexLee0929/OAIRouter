using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using OAIRouter.Ui;

namespace OAIRouter;

/// <summary>模型库一行：模型名 + 该模型可用的上游勾选（草稿）。</summary>
public sealed class ModelRow
{
    public string Name { get; }
    public ObservableCollection<ModelRouteTick> Routes { get; }

    public ModelRow(string name, IEnumerable<ModelRouteTick> routes)
    {
        Name = name;
        Routes = new ObservableCollection<ModelRouteTick>(routes);
    }

    /// <summary>已勾选的上游前缀。</summary>
    public string[] CheckedRoutes => Routes.Where(r => r.IsChecked).Select(r => r.Prefix).ToArray();

    public override string ToString() => Name;
}

/// <summary>模型库一行里的单个上游勾选。</summary>
public sealed class ModelRouteTick : INotifyPropertyChanged
{
    private bool _checked;

    public string Prefix { get; }
    public string Display { get; }
    public string Tip { get; }

    public bool IsChecked
    {
        get => _checked;
        set
        {
            if (_checked == value) return;
            _checked = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
        }
    }

    public ModelRouteTick(string prefix, string display, string tip, bool isChecked)
    {
        Prefix = prefix;
        Display = display;
        Tip = tip;
        _checked = isChecked;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// 模型库窗口：修改先落在草稿副本上，点「保存」才写回配置；
/// 取消 / Esc / 关闭窗口都丢弃修改。每个模型可勾选可用的上游，也可以不勾选。
/// </summary>
public partial class ModelsWindow : Window
{
    private readonly AppConfig _cfg = App.Config;
    private readonly List<RouteRule> _routes;
    private readonly ObservableCollection<ModelRow> _draft = new();
    private bool _asc = true;

    public ModelsWindow()
    {
        InitializeComponent();
        _routes = _cfg.Routes.ToList();
        if (_routes.Count == 0)
            LibraryHint.Text = "还没有上游，请先到主界面的「上游配置」添加；之后可在这里为模型勾选上游（也可以不选）";
        foreach (var name in _cfg.Models) _draft.Add(BuildRow(name, ModelLibrary.RoutesFor(_cfg, name)));
        ModelList.ItemsSource = _draft;
        ToolWindow.Attach(this);
    }

    /// <summary>按当前上游列表生成一行的勾选项；勾选状态来自模型库已保存的对应关系。</summary>
    private ModelRow BuildRow(string name, IEnumerable<string> checkedPrefixes)
    {
        var selected = new HashSet<string>(
            (checkedPrefixes ?? Array.Empty<string>()).Select(ModelLibrary.NormalizePrefix),
            StringComparer.OrdinalIgnoreCase);
        var ticks = new List<ModelRouteTick>();
        foreach (var route in _routes)
        {
            var prefix = ModelLibrary.NormalizePrefix(route.Prefix);
            if (prefix.Length == 0) continue;
            var routeName = (route.Name ?? "").Trim();
            var display = routeName.Length > 0 ? routeName : prefix;
            var tip = routeName.Length > 0 && !string.Equals(routeName, prefix, StringComparison.OrdinalIgnoreCase)
                ? $"{routeName}（{prefix}）"
                : prefix;
            ticks.Add(new ModelRouteTick(prefix, display, tip, selected.Contains(prefix)));
        }
        return new ModelRow(name, ticks);
    }

    private void OnNewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnAdd(sender, e);
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var name = (NewBox.Text ?? "").Trim();
        if (name.Length == 0) return;

        if (_draft.Any(m => string.Equals(m.Name, name, StringComparison.Ordinal)))
        {
            StatusText.Text = $"「{name}」已经在列表里了（区分大小写）";
            return;
        }

        _draft.Add(BuildRow(name, Array.Empty<string>()));
        NewBox.Text = "";
        StatusText.Text = $"已添加 {name}（未保存）";
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ModelRow row })
        {
            _draft.Remove(row);
            StatusText.Text = $"已移除 {row.Name}（未保存）";
        }
    }

    private void OnSort(object sender, RoutedEventArgs e)
    {
        var ordered = _draft.ToList();
        ordered.Sort((a, b) =>
        {
            var c = string.Compare(a.Name ?? "", b.Name ?? "", StringComparison.OrdinalIgnoreCase);
            return _asc ? c : -c;
        });

        for (var i = 0; i < ordered.Count; i++)
        {
            var current = _draft.IndexOf(ordered[i]);
            if (current != i) _draft.Move(current, i);
        }

        SortBtn.Content = _asc ? "名称 ↑" : "名称 ↓";
        _asc = !_asc;
        StatusText.Text = "已按名称排序（未保存）";
    }

    private void OnImportUsage(object sender, RoutedEventArgs e)
    {
        var known = UsageStats.KnownModels();
        var added = 0;

        foreach (var name in known)
        {
            if (_draft.Any(m => string.Equals(m.Name, name, StringComparison.Ordinal))) continue;
            _draft.Add(BuildRow(name, Array.Empty<string>()));
            added++;
        }

        StatusText.Text = known.Count == 0
            ? "还没有用量记录"
            : $"从用量补充了 {added} 个（共 {known.Count} 个，未保存）";
    }

    private void OnRestoreDefault(object sender, RoutedEventArgs e)
    {
        foreach (var name in new[]
        {
            "gpt-6-luna", "gpt-6-astra", "gpt-6.1-sol", "gpt-6.1-terra", "gpt-5.6-sol",
            "deepseek-v4-pro", "deepseek-v4-flash", "deepseek-v4.1-flash",
            "glm-5.3", "glm-5.3-flash", "kimi-k3", "kimi-k2.6", "minimax-m3", "hy4-preview",
        })
        {
            if (_draft.Any(m => string.Equals(m.Name, name, StringComparison.Ordinal))) continue;
            _draft.Add(BuildRow(name, Array.Empty<string>()));
        }

        StatusText.Text = "已补回默认模型（未保存）";
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _cfg.Models.Clear();
        foreach (var row in _draft) _cfg.Models.Add(row.Name);

        // 模型勾选的上游跟着模型库一起保存；没有勾选的不写记录（表示不限定上游）
        _cfg.ModelRoutes.Clear();
        foreach (var row in _draft)
        {
            var routes = row.CheckedRoutes;
            if (routes.Length > 0) _cfg.ModelRoutes[row.Name] = routes;
        }

        ConfigStore.Save(_cfg);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
