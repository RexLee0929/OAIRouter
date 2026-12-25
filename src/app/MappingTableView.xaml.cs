using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OAIRouter.Ui;

namespace OAIRouter;

/// <summary>别名下拉的选项类型：分组标题 / 自定义 / 前缀-原名 / 供应商/原名。</summary>
public enum AliasChoiceKind
{
    Header,
    Custom,
    Prefix,
    Vendor,
}

/// <summary>别名下拉的一个选项；分组标题（Header）是禁用项，只用来分组，不可选中。</summary>
public sealed class AliasChoice
{
    public string Text { get; init; } = "";
    public AliasChoiceKind Kind { get; init; }
    public bool IsHeader => Kind == AliasChoiceKind.Header;
    public override string ToString() => Text;
}

/// <summary>
/// 模型映射表控件（主界面卡片 / 模型映射窗口共用）。
/// 行内编辑规则：
///   · 双击别名或点编辑按钮进入编辑，Esc 取消本次修改，Enter 完成（下拉打开时回车不提前结束）；
///   · 实际名称与模式始终是可编辑下拉框，改动直接写回数据对象；
///   · 列宽拖动后写入 MapColumnWidths；表头随内容横向滚动并给纵向滚动条留位。
/// </summary>
public partial class MappingTableView : UserControl
{
    private readonly AppConfig _cfg = App.Config;
    private readonly Dictionary<ModelMapping, (string Alias, string Target, string Mode, bool New)> _edits = new();
    private ObservableCollection<ModelMapping>? _items;

    /// <summary>模式下拉的选项（留空显示为「跟随路由」）。</summary>
    public ObservableCollection<string> ModeOptions { get; } = new() { "跟随路由", "responses", "chat", "rewrite" };

    /// <summary>实际名称下拉的选项：模型库。</summary>
    public ObservableCollection<string> ModelOptions => _cfg.Models;

    public MappingTableView()
    {
        InitializeComponent();
        DataContext = this;

        var defaults = new[] { 150d, 150d, 106d };
        for (var i = 0; i < defaults.Length; i++)
        {
            var width = _cfg.MapColumnWidths is { Length: 3 } ? _cfg.MapColumnWidths[i] : defaults[i];
            Header.ColumnDefinitions[i].Width = new GridLength(double.IsFinite(width) ? Math.Clamp(width, 50, 2000) : defaults[i]);
        }
    }

    /* ----------------------------- 数据 ----------------------------- */

    /// <summary>绑定数据集合；集合增删时同步空提示并清理已不存在行的编辑状态。</summary>
    public void SetItems(ObservableCollection<ModelMapping> items)
    {
        if (_items is not null) _items.CollectionChanged -= OnItemsChanged;
        _items = items;
        Items.ItemsSource = items;
        _items.CollectionChanged += OnItemsChanged;
        UpdateEmpty();
    }

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_items is not null)
            foreach (var stale in _edits.Keys.Where(k => !_items.Contains(k)).ToArray()) _edits.Remove(stale);
        UpdateEmpty();
    }

    private void UpdateEmpty() => EmptyText.Visibility = _items is { Count: > 0 } ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>是否还有行处在编辑状态（新增映射前用来防止继续堆新行）。</summary>
    public bool HasEditing => _items?.Any(m => m.IsEditing) == true;

    /// <summary>新增一行并置顶进入编辑；已有行在编辑时返回 null，由调用方提示。</summary>
    public ModelMapping? AddMap()
    {
        if (_items is null || HasEditing) return null;
        var map = new ModelMapping
        {
            Alias = "alias" + (_items.Count + 1),
            Target = "gpt-6-luna",
            IsEditing = true,
        };
        _edits[map] = (map.Alias, map.Target, map.Mode, true);
        _items.Insert(0, map);
        RowsScroll.ScrollToTop();
        FocusEditor(map);
        return map;
    }

    /// <summary>按别名排序，别名相同再看实际名称；用 Move 逐项归位，不重建集合。</summary>
    public void Sort(bool asc)
    {
        if (_items is null) return;
        var ordered = _items.ToList();
        ordered.Sort((a, b) =>
        {
            var c = string.Compare((a.Alias ?? "").Trim(), (b.Alias ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
            if (c == 0) c = string.Compare((a.Target ?? "").Trim(), (b.Target ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
            return asc ? c : -c;
        });
        for (var i = 0; i < ordered.Count; i++)
        {
            var current = _items.IndexOf(ordered[i]);
            if (current != i) _items.Move(current, i);
        }
    }

    /* ----------------------------- 行内编辑 ----------------------------- */

    private void OnAliasMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount < 2) return;
        if (sender is FrameworkElement { DataContext: ModelMapping { IsEditing: false } map }) BeginEdit(map);
    }

    private void OnToggleEdit(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ModelMapping map }) return;
        if (map.IsEditing) EndEdit(map);
        else BeginEdit(map);
    }

    private void BeginEdit(ModelMapping map)
    {
        _edits[map] = (map.Alias, map.Target, map.Mode, false);
        map.IsEditing = true;
        FocusEditor(map);
    }

    private void EndEdit(ModelMapping map)
    {
        _edits.Remove(map);
        map.IsEditing = false;
    }

    /// <summary>取消某一行正在进行的编辑：新增行直接移除，旧行还原成进入编辑前的值。</summary>
    public void CancelEdit(ModelMapping map)
    {
        if (_edits.Remove(map, out var before))
        {
            if (before.New) _items?.Remove(map);
            else { map.Alias = before.Alias; map.Target = before.Target; map.Mode = before.Mode; }
        }
        map.IsEditing = false;
    }

    /// <summary>取消所有行的编辑（Esc / 关闭窗口前）。</summary>
    public void CancelAllEdits()
    {
        foreach (var map in _edits.Keys.ToArray()) CancelEdit(map);
    }

    /// <summary>结束所有行的编辑并保留当前填写的值（保存前调用）。</summary>
    public void EndAllEdits()
    {
        foreach (var map in _edits.Keys.ToArray()) EndEdit(map);
    }

    /// <summary>Esc 取消本行、Enter 完成；下拉展开时回车交给下拉，不提前结束编辑。</summary>
    private void OnRowKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ModelMapping { IsEditing: true } map }) return;
        if (e.Key == Key.Escape) { CancelEdit(map); e.Handled = true; return; }
        if (e.Key != Key.Enter) return;
        if (e.OriginalSource is DependencyObject source)
        {
            for (var current = source; current is not null && current != sender; current = VisualTreeHelper.GetParent(current))
                if (current is ComboBox { IsDropDownOpen: true }) return;
        }
        EndEdit(map);
        e.Handled = true;
    }

    /// <summary>进入编辑后把焦点放到该行的别名下拉框（可编辑），省得再点一下。</summary>
    private void FocusEditor(ModelMapping map)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (Items.ItemContainerGenerator.ContainerFromItem(map) is not DependencyObject container) return;
            var combo = Descendants<ComboBox>(container).FirstOrDefault(c => c.Name == "AliasCombo" && c.IsVisible);
            if (combo is null) return;
            combo.ApplyTemplate();
            if (combo.Template.FindName("PART_EditableTextBox", combo) is TextBox box)
            {
                box.Focus();
                box.SelectAll();
            }
            else combo.Focus();
        }));
    }

    /// <summary>
    /// 别名下拉的选项：首项「自定义」，其后按模型对应的上游分组（模型未勾选上游时用全部上游），
    /// 每组给出「前缀-原名」与「供应商/原名」两种形式；分组顺序按上游配置顺序，不按名称排序。
    /// 分组标题以禁用项（Header）排在每组前面。
    /// </summary>
    private List<AliasChoice> BuildAliasChoices(ModelMapping map)
    {
        var choices = new List<AliasChoice>
        {
            new() { Text = "自定义", Kind = AliasChoiceKind.Header },
            new() { Text = "直接输入自定义别名", Kind = AliasChoiceKind.Custom },
        };
        var target = (map.Target ?? "").Trim();
        if (target.Length == 0) return choices;

        var linked = ModelLibrary.RoutesFor(_cfg, target);
        var routes = linked.Length > 0
            ? _cfg.Routes.Where(r => linked.Contains(ModelLibrary.NormalizePrefix(r.Prefix), StringComparer.OrdinalIgnoreCase)).ToList()
            : _cfg.Routes.ToList();

        static string TitleOf(RouteRule r)
        {
            var routeName = (r.Name ?? "").Trim();
            return routeName.Length > 0 ? routeName : ModelLibrary.NormalizePrefix(r.Prefix);
        }

        foreach (var route in routes)
        {
            var prefix = ModelLibrary.NormalizePrefix(route.Prefix);
            var routeName = (route.Name ?? "").Trim();
            var title = TitleOf(route);
            if (title.Length == 0) continue;
            // 两个上游同名时带上前缀区分，避免看起来并成一组
            if (routes.Count(r => string.Equals(TitleOf(r), title, StringComparison.Ordinal)) > 1)
                title = $"{title}（{prefix}）";

            var group = new List<AliasChoice> { new() { Text = title, Kind = AliasChoiceKind.Header } };
            if (prefix.Length > 0 && prefix != "*")
                group.Add(new AliasChoice { Text = $"{prefix}-{target}", Kind = AliasChoiceKind.Prefix });
            if (routeName.Length > 0)
                group.Add(new AliasChoice { Text = $"{routeName}/{target}", Kind = AliasChoiceKind.Vendor });
            if (group.Count > 1) choices.AddRange(group);
        }
        return choices;
    }

    private ModelMapping? _aliasSnapshotMap;
    private string _aliasSnapshot = "";

    private void OnAliasDropDownOpened(object sender, EventArgs e)
    {
        if (sender is not ComboBox { DataContext: ModelMapping map } combo) return;
        _aliasSnapshotMap = map;
        _aliasSnapshot = map.Alias ?? "";
        combo.ItemsSource = BuildAliasChoices(map);
    }

    /// <summary>选中「自定义」不写入别名：还原文本、把焦点交给输入框并全选，等用户直接输入。分组标题不可选中。</summary>
    private void OnAliasSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: ModelMapping map } combo) return;
        if (combo.SelectedItem is not AliasChoice choice) return;
        if (choice.Kind is not (AliasChoiceKind.Custom or AliasChoiceKind.Header)) return;

        var custom = choice.Kind == AliasChoiceKind.Custom;
        var restore = ReferenceEquals(_aliasSnapshotMap, map) ? _aliasSnapshot : map.Alias ?? "";
        combo.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            combo.SelectedItem = null;
            combo.Text = restore;
            map.Alias = restore;
            combo.IsDropDownOpen = false;
            if (!custom) return;
            combo.ApplyTemplate();
            if (combo.Template.FindName("PART_EditableTextBox", combo) is TextBox box)
            {
                box.Focus();
                box.SelectAll();
            }
            else combo.Focus();
        }));
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ModelMapping map })
        {
            _edits.Remove(map);
            _items?.Remove(map);
        }
    }

    /* ----------------------------- 列宽与滚动 ----------------------------- */

    private void OnColumnDrag(object sender, DragDeltaEventArgs e)
    {
        var column = Header.ColumnDefinitions[Grid.GetColumn((UIElement)sender)];
        column.Width = new GridLength(Math.Clamp(column.Width.Value + e.HorizontalChange, 50, 2000));
    }

    private void OnColumnResize(object sender, DragCompletedEventArgs e)
    {
        _cfg.MapColumnWidths = Header.ColumnDefinitions.Take(3).Select(c => c.Width.Value).ToArray();
        ConfigStore.Save(_cfg);
    }

    /// <summary>横向滚动时表头跟着走；纵向滚动条出现时给表头补同样的右边距，避免列错位。</summary>
    private void OnRowsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        var pad = RowsScroll.ComputedVerticalScrollBarVisibility == Visibility.Visible ? ScrollMetrics.Thickness : 0;
        HeaderScroll.Margin = new Thickness(0, 0, pad, 0);
        HeaderScroll.ScrollToHorizontalOffset(RowsScroll.HorizontalOffset);
    }
}
