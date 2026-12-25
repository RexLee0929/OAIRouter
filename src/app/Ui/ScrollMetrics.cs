namespace OAIRouter.Ui;

/// <summary>
/// 自绘滚动条的尺寸。Theme.xaml 里隐式 ScrollBar 样式的宽度/高度是 10，
/// 这里与之同源 —— 表头需要给纵向滚动条补右边距时用同一个数，避免表头与内容错位。
/// </summary>
public static class ScrollMetrics
{
    /// <summary>纵向滚动条占用的宽度（横向滚动条同高）。</summary>
    public const double Thickness = 10;
}
