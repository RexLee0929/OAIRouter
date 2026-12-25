using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OAIRouter.Ui;

namespace OAIRouter;

/// <summary>
/// 价格添加 / 编辑窗口：只编辑传入的草稿副本，点「保存」后由价格设置窗口写回。
/// 数值按千位分隔展示，保存时去掉分隔符并按原始数值存储。
/// </summary>
public partial class PriceEditWindow : DialogWindow
{
    private readonly AppConfig _cfg = App.Config;
    private readonly PriceRule _draft;

    /// <summary>保存后得到的价格规则（草稿副本）；取消时为 null。</summary>
    public PriceRule? Result { get; private set; }

    private static readonly string[] TimeOptions = { "", "00:00", "06:00", "08:00", "09:00", "12:00", "18:00", "20:00", "22:00", "23:59" };

    public PriceEditWindow(PriceRule? existing)
    {
        InitializeComponent();
        _draft = existing?.Clone() ?? new PriceRule { Route = "*", Model = "*", TierFrom = "0" };
        Title = Shell.Headline = existing is null ? "添加价格" : "编辑价格";
        // 高度固定为整数 DIP（非整数高度会让最后一行像素混进黑色背景，形成窗口底部黑线）
        Height = Math.Max(460, Math.Min(720, Math.Floor(SystemParameters.WorkArea.Height - 40)));

        var routeOptions = new List<string> { "*" };
        foreach (var route in _cfg.Routes)
        {
            var prefix = (route.Prefix ?? "").Trim();
            if (prefix.Length > 0 && !routeOptions.Contains(prefix)) routeOptions.Add(prefix);
        }
        var modelOptions = new List<string> { "*" };
        foreach (var model in _cfg.Models)
            if (!string.IsNullOrWhiteSpace(model) && !modelOptions.Contains(model)) modelOptions.Add(model);

        RouteBox.ItemsSource = routeOptions;
        ModelBox.ItemsSource = modelOptions;
        TimeFromBox.ItemsSource = TimeOptions;
        TimeToBox.ItemsSource = TimeOptions;

        RouteBox.Text = _draft.Route;
        ModelBox.Text = _draft.Model;
        TierFromBox.Text = NumberText.Group(_draft.TierFrom);
        TierToBox.Text = NumberText.Group(_draft.TierTo);
        InputBox.Text = NumberText.Price(_draft.InputPerM);
        OutputBox.Text = NumberText.Price(_draft.OutputPerM);
        CacheReadBox.Text = NumberText.Price(_draft.CacheReadPerM);
        CacheWriteBox.Text = NumberText.Price(_draft.CacheWritePerM);
        TimeFromBox.Text = _draft.TimeFrom;
        TimeToBox.Text = _draft.TimeTo;
        ValidToBox.Text = _draft.ValidTo;

        Shell.PrimaryInvoked += (_, _) => Save();
        Shell.SecondaryInvoked += (_, _) => Close();

        Loaded += (_, _) =>
        {
            Shell.ApplyTemplate();
            if (Shell.PrimaryButton is not null) Shell.PrimaryButton.IsDefault = true;
            if (Shell.SecondaryButton is not null) Shell.SecondaryButton.IsCancel = true;
            RouteBox.Focus();
        };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (FocusedComboOpen()) return;
            e.Handled = true;
            Close();
        };
    }

    protected override void FitToContent() { }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private static bool TryReadPrice(string? text, out double value)
    {
        value = 0;
        var cleaned = (text ?? "").Replace(",", "").Replace("，", "").Replace(" ", "").Trim();
        if (cleaned.Length == 0) return true;
        return double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value) && value >= 0;
    }

    private void Save()
    {
        ErrorText.Visibility = Visibility.Collapsed;

        var route = (RouteBox.Text ?? "").Trim();
        var model = (ModelBox.Text ?? "").Trim();
        if (route.Length == 0) route = "*";
        if (model.Length == 0) model = "*";

        var tierFrom = (TierFromBox.Text ?? "").Trim();
        if (tierFrom.Length == 0) tierFrom = "0";
        if (!NumberText.TryParseCount(tierFrom, out var fromValue) || fromValue < 0)
        { Fail("挡位起点需为非负整数"); return; }
        var tierTo = (TierToBox.Text ?? "").Trim();
        long toValue = 0;
        if (tierTo.Length > 0)
        {
            if (!NumberText.TryParseCount(tierTo, out toValue) || toValue <= 0)
            { Fail("挡位终点需为正整数，留空表示无上限"); return; }
            if (toValue <= fromValue) { Fail("挡位终点需大于起点"); return; }
        }

        if (!TryReadPrice(InputBox.Text, out var input) || !TryReadPrice(OutputBox.Text, out var output) ||
            !TryReadPrice(CacheReadBox.Text, out var cacheRead) || !TryReadPrice(CacheWriteBox.Text, out var cacheWrite))
        { Fail("价格需为非负数字（可留空按 0 计）"); return; }

        var timeFrom = (TimeFromBox.Text ?? "").Trim();
        var timeTo = (TimeToBox.Text ?? "").Trim();
        if (!ValidTime(timeFrom) || !ValidTime(timeTo))
        { Fail("生效时段格式为 HH:mm（如 22:00），留空表示全天"); return; }

        var validTo = (ValidToBox.Text ?? "").Trim();
        if (validTo.Length > 0 && !DateTime.TryParseExact(validTo, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        { Fail("有效期格式为 yyyy-MM-dd，留空表示长期"); return; }

        _draft.Route = route;
        _draft.Model = model;
        _draft.TierFrom = fromValue.ToString(CultureInfo.InvariantCulture);
        _draft.TierTo = tierTo.Length == 0 ? "" : toValue.ToString(CultureInfo.InvariantCulture);
        _draft.InputPerM = input;
        _draft.OutputPerM = output;
        _draft.CacheReadPerM = cacheRead;
        _draft.CacheWritePerM = cacheWrite;
        _draft.TimeFrom = timeFrom;
        _draft.TimeTo = timeTo;
        _draft.ValidTo = validTo;

        Result = _draft;
        // 以模态对话框打开时同时给出 DialogResult；非模态（如测试）只关闭窗口
        if (System.Windows.Interop.ComponentDispatcher.IsThreadModal) DialogResult = true;
        Close();
    }

    private static bool ValidTime(string text)
        => text.Length == 0 || TimeSpan.TryParseExact(text, @"hh\:mm", CultureInfo.InvariantCulture, out _);

    private static bool FocusedComboOpen()
    {
        for (DependencyObject? current = Keyboard.FocusedElement as DependencyObject; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ComboBox { IsDropDownOpen: true }) return true;
        return false;
    }
}
