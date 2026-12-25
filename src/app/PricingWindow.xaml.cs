using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using OAIRouter.Ui;

namespace OAIRouter;

/// <summary>
/// 价格设置窗口：列表只展示（数值千位分隔），添加 / 编辑都在 <see cref="PriceEditWindow"/> 里完成。
/// 所有改动先落在草稿副本上，点「保存」才写回配置；取消 / Esc / 关闭窗口都丢弃修改。
/// </summary>
public partial class PricingWindow : Window
{
    private readonly AppConfig _cfg = App.Config;
    private readonly ObservableCollection<PriceRule> _draft = new();
    private bool _asc = true;

    public PricingWindow()
    {
        InitializeComponent();
        foreach (var rule in _cfg.Pricing) _draft.Add(rule.Clone());
        PriceItems.ItemsSource = _draft;
        _draft.CollectionChanged += (_, _) => UpdateEmpty();
        UpdateEmpty();
        ToolWindow.Attach(this);
    }

    private void UpdateEmpty() => EmptyText.Visibility = _draft.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var dialog = new PriceEditWindow(null) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Result is null) return;
        _draft.Add(dialog.Result);
        StatusText.Text = "已添加 1 条（未保存）";
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PriceRule rule }) Edit(rule);
    }

    private void OnRowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount < 2) return;
        if (e.OriginalSource is DependencyObject source && InsideButton(source)) return;
        if (sender is FrameworkElement { DataContext: PriceRule rule }) Edit(rule);
    }

    private static bool InsideButton(DependencyObject source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ButtonBase) return true;
        return false;
    }

    private void Edit(PriceRule rule)
    {
        var index = _draft.IndexOf(rule);
        if (index < 0) return;
        var dialog = new PriceEditWindow(rule) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Result is null) return;
        _draft[index] = dialog.Result;
        StatusText.Text = $"已修改 {dialog.Result.Model}（未保存）";
    }

    private void OnRemove(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PriceRule rule })
        {
            _draft.Remove(rule);
            StatusText.Text = "已删除 1 条（未保存）";
        }
    }

    /// <summary>按模型名重排；用 Move 而不是重建集合。</summary>
    private void OnSortByName(object sender, RoutedEventArgs e)
    {
        if (_draft.Count < 2)
        {
            StatusText.Text = "只有一条规则，不用排";
            return;
        }

        var sorted = _draft.ToList();
        sorted.Sort((a, b) =>
        {
            var c = string.Compare((a.Model ?? "").Trim(), (b.Model ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
            if (c == 0) c = string.Compare((a.Route ?? "").Trim(), (b.Route ?? "").Trim(), StringComparison.OrdinalIgnoreCase);
            if (c == 0)
            {
                var fa = long.TryParse((a.TierFrom ?? "0").Trim(), out var x) ? x : 0;
                var fb = long.TryParse((b.TierFrom ?? "0").Trim(), out var y) ? y : 0;
                c = fa.CompareTo(fb);
            }
            return _asc ? c : -c;
        });

        for (var i = 0; i < sorted.Count; i++)
        {
            var current = _draft.IndexOf(sorted[i]);
            if (current != i) _draft.Move(current, i);
        }

        SortBtn.Content = _asc ? "名称 ↑" : "名称 ↓";
        _asc = !_asc;
        StatusText.Text = $"已按名称排序（{sorted.Count} 条，未保存）";
    }

    private void OnOpenSync(object sender, RoutedEventArgs e)
    {
        var dialog = new PriceSyncWindow(_cfg) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var added = 0;
        var updated = 0;
        foreach (var candidate in dialog.Selected)
        {
            if (Upsert(candidate)) added++;
            else updated++;
        }

        StatusText.Text = $"已添加 {added} 条，更新 {updated} 条（未保存）";
    }

    /// <summary>同一 (路由, 模型, 挡位) 已存在则更新价格，否则新增（只改草稿）。</summary>
    private bool Upsert(PriceRule candidate)
    {
        var existing = _draft.FirstOrDefault(p =>
            string.Equals((p.Route ?? "").Trim(), candidate.Route, StringComparison.OrdinalIgnoreCase) &&
            string.Equals((p.Model ?? "").Trim(), candidate.Model, StringComparison.Ordinal) &&
            (p.TierFrom ?? "0").Trim() == (candidate.TierFrom ?? "0").Trim());

        if (existing is not null)
        {
            existing.InputPerM = candidate.InputPerM;
            existing.OutputPerM = candidate.OutputPerM;
            if (candidate.CacheReadPerM > 0) existing.CacheReadPerM = candidate.CacheReadPerM;
            if (candidate.CacheWritePerM > 0) existing.CacheWritePerM = candidate.CacheWritePerM;
            return false;
        }

        _draft.Add(candidate.Clone());
        return true;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _cfg.Pricing.Clear();
        foreach (var rule in _draft) _cfg.Pricing.Add(rule.Clone());
        ConfigStore.Save(_cfg);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
