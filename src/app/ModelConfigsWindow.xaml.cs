using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using OAIRouter.Ui;

namespace OAIRouter;

/// <summary>
/// 模型配置窗口：列出模型库模型的配置（上游、接口地址、自动映射、能力）。
/// 添加 / 修改通过 <see cref="ModelEditWindow"/> 得到草稿，删除、排序也只改草稿副本；
/// 点右下角「保存」才写回配置并按自动映射设置同步模型映射；取消、Esc 或直接关闭窗口都不保存。
/// 预留：工具栏「导出到其他 Agent」后续接入导出格式（本次不实现）。
/// </summary>
public partial class ModelConfigsWindow : Window
{
    private readonly AppConfig _cfg = App.Config;
    private readonly ObservableCollection<ModelConfig> _draft = new();
    private bool _asc = true;

    public ModelConfigsWindow()
    {
        InitializeComponent();
        ApplyColumnWidths();
        foreach (var config in _cfg.ModelConfigs) _draft.Add(config.Clone());
        _draft.CollectionChanged += OnDraftChanged;
        ConfigItems.ItemsSource = _draft;
        UpdateEmpty();
        ToolWindow.Attach(this);
    }

    /* ----------------------------- 列宽 ----------------------------- */

    private static readonly double[] ColumnDefaults = { 150, 90, 250, 100, 200, 110, 110 };

    private void ApplyColumnWidths()
    {
        for (var i = 0; i < ColumnDefaults.Length; i++)
        {
            var width = _cfg.ModelConfigColumnWidths is { Length: 7 } ? _cfg.ModelConfigColumnWidths[i] : ColumnDefaults[i];
            ConfigHeader.ColumnDefinitions[i].Width = new GridLength(double.IsFinite(width) ? Math.Clamp(width, 50, 2000) : ColumnDefaults[i]);
        }
    }

    private void OnColumnDrag(object sender, DragDeltaEventArgs e)
    {
        var column = ConfigHeader.ColumnDefinitions[Grid.GetColumn((UIElement)sender)];
        column.Width = new GridLength(Math.Clamp(column.Width.Value + e.HorizontalChange, 50, 2000));
    }

    private void OnColumnResize(object sender, DragCompletedEventArgs e)
    {
        _cfg.ModelConfigColumnWidths = ConfigHeader.ColumnDefinitions.Take(ColumnDefaults.Length).Select(c => c.Width.Value).ToArray();
        ConfigStore.Save(_cfg);
    }

    /// <summary>横向滚动时表头跟着走；纵向滚动条出现时给表头补同样的右边距，避免列错位。</summary>
    private void OnRowsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var pad = RowsScroll.ComputedVerticalScrollBarVisibility == Visibility.Visible ? ScrollMetrics.Thickness : 0;
        HeaderScroll.Margin = new Thickness(0, 0, pad, 0);
        HeaderScroll.ScrollToHorizontalOffset(RowsScroll.HorizontalOffset);
    }

    private void OnDraftChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEmpty();

    private void UpdateEmpty() => EmptyText.Visibility = _draft.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var dialog = new ModelEditWindow(null, name => FindExisting(name)) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Result is null) return;

        // 添加窗口里选中已有配置的模型会直接载入并改为编辑；保存时按名称更新草稿里已有的一条，不重复新增
        var existing = FindExisting(dialog.Result.Name);
        var index = existing is null ? -1 : _draft.IndexOf(existing);
        if (index >= 0)
        {
            _draft[index] = dialog.Result;
            StatusText.Text = $"已修改 {dialog.Result.Name}（未保存）";
            return;
        }

        _draft.Add(dialog.Result);
        StatusText.Text = $"已添加 {dialog.Result.Name}（未保存）";
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModelConfig config }) Edit(config);
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount < 2) return;
        if (sender is FrameworkElement { DataContext: ModelConfig config }) Edit(config);
    }

    private void Edit(ModelConfig config)
    {
        var index = _draft.IndexOf(config);
        if (index < 0) return;
        var dialog = new ModelEditWindow(config, name => FindExisting(name, config)) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Result is null) return;
        _draft[index] = dialog.Result;
        StatusText.Text = $"已修改 {dialog.Result.Name}（未保存）";
    }

    /// <summary>按名称在草稿里查找已有配置（忽略大小写与首尾空格）；编辑时排除正在编辑的那条。</summary>
    private ModelConfig? FindExisting(string name, ModelConfig? except = null)
        => _draft.FirstOrDefault(c => !ReferenceEquals(c, except) &&
            string.Equals((c.Name ?? "").Trim(), (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase));

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModelConfig config })
        {
            _draft.Remove(config);
            StatusText.Text = $"已移除 {config.Name}（未保存）";
        }
    }

    private void OnSort(object sender, RoutedEventArgs e)
    {
        var ordered = _draft.ToList();
        ordered.Sort((a, b) =>
        {
            var c = string.Compare(a.Name ?? "", b.Name ?? "", StringComparison.OrdinalIgnoreCase);
            if (c == 0) c = string.Compare(a.Route ?? "", b.Route ?? "", StringComparison.OrdinalIgnoreCase);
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

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // 先撤掉旧配置自动生成的映射，再按新配置重建，避免改上游 / 改名 / 删除后留下孤儿映射
        foreach (var old in _cfg.ModelConfigs) RemoveAutoMap(old);

        _cfg.ModelConfigs.Clear();
        foreach (var config in _draft) _cfg.ModelConfigs.Add(config.Clone());

        foreach (var config in _cfg.ModelConfigs) ApplyAutoMap(config);

        ConfigStore.Save(_cfg);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    /// <summary>
    /// 该配置自动映射的（别名, 实际名称）：把模型原名映射为带前缀或供应商名的名字。
    /// 前缀模式：原名 →「上游前缀-原名」；供应商模式：原名 →「上游名称/原名」；都未启用时返回 false。
    /// </summary>
    private bool TryAutoMapping(ModelConfig config, out string alias, out string target)
    {
        alias = target = "";
        if (!config.HasAutoMapping || string.IsNullOrWhiteSpace(config.Route) || string.IsNullOrWhiteSpace(config.Name)) return false;
        var route = _cfg.Routes.FirstOrDefault(r =>
            string.Equals((r.Prefix ?? "").Trim().Trim('/'), (config.Route ?? "").Trim().Trim('/'), StringComparison.OrdinalIgnoreCase));
        alias = config.Name.Trim();
        target = ModelConfigRules.AutoMapTarget(config.Route, route?.Name ?? "", config.Name, config.AutoVendor);
        return true;
    }

    /// <summary>开启自动映射时确保「原名 → 前缀-原名 / 供应商/原名」的映射存在。</summary>
    private void ApplyAutoMap(ModelConfig config)
    {
        if (!TryAutoMapping(config, out var alias, out var target)) return;
        var mapping = _cfg.ModelMap.FirstOrDefault(m => string.Equals(m.Alias, alias, StringComparison.Ordinal));
        if (mapping is not null) mapping.Target = target;
        else _cfg.ModelMap.Insert(0, new ModelMapping { Alias = alias, Target = target });
    }

    /// <summary>撤掉该配置自动生成的映射（只撤别名与实际名称都对得上的那条，不误删手写映射）。</summary>
    private void RemoveAutoMap(ModelConfig config)
    {
        if (!TryAutoMapping(config, out var alias, out var target)) return;
        var mapping = _cfg.ModelMap.FirstOrDefault(m => string.Equals(m.Alias, alias, StringComparison.Ordinal));
        if (mapping is not null && string.Equals(mapping.Target, target, StringComparison.Ordinal))
            _cfg.ModelMap.Remove(mapping);
    }
}
