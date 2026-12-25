using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace OAIRouter.Ui;

/// <summary>
/// 工具窗口（非模态）：模型库 / 价格设置 / 模型配置 / 模型映射 / 从上游同步价格这类「主窗口旁边开的工作区」。
///
/// 它们不是对话框，规范 §七 那一套（NoResize、Esc=次按钮、Owner 居中）不适用；
/// 这里单列一档，统一四件事：
///   · 原生标题栏 + 同一套 DWM 配色（与主窗口一致，别再出现第二种标题）；
///   · 可拉伸（工作区要能放大看表格），进任务栏、可最小化；
///   · 记住上次关闭时的位置与大小（Config.WindowBounds，键为窗口类名），下次打开沿用；
///   · Esc 关闭；但焦点在输入框里时不抢 Esc，先让输入框自己退出。
/// </summary>
public static class ToolWindow
{
    public static void Attach(Window window)
    {
        WindowChrome.Apply(window);
        ActivationGuard.KeepAboveOwner(window);
        RestoreBounds(window);
        window.Closing += (_, _) => SaveBounds(window);

        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (Keyboard.FocusedElement is TextBox) return;   // 正在输入，不抢

            e.Handled = true;
            window.Close();
        };
    }

    private static string BoundsKey(Window window) => window.GetType().Name;

    /// <summary>恢复上次保存的位置与大小：宽高夹在工作区与窗口最小尺寸之间；位置不在任何屏幕内时仍居中打开。</summary>
    private static void RestoreBounds(Window window)
    {
        var cfg = App.Config;
        if (cfg.WindowBounds is null || !cfg.WindowBounds.TryGetValue(BoundsKey(window), out var saved)) return;
        if (saved is not { Length: 4 } || !saved.All(double.IsFinite) || saved[2] <= 0 || saved[3] <= 0) return;

        var work = SystemParameters.WorkArea;
        var minWidth = Math.Max(window.MinWidth, 200);
        var minHeight = Math.Max(window.MinHeight, 160);
        var width = Math.Clamp(saved[2], minWidth, Math.Max(minWidth, work.Width));
        var height = Math.Clamp(saved[3], minHeight, Math.Max(minHeight, work.Height));
        window.Width = width;
        window.Height = height;

        var visible = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
        var rect = new Rect(saved[0], saved[1], width, height);
        if (visible.Contains(rect))
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = saved[0];
            window.Top = saved[1];
        }
    }

    /// <summary>关闭前记下普通状态下的位置与大小（最大化时 RestoreBounds 仍是还原后的大小）。</summary>
    private static void SaveBounds(Window window)
    {
        var rect = window.RestoreBounds;
        if (rect.IsEmpty || !(rect.Width > 0) || !(rect.Height > 0) ||
            !double.IsFinite(rect.Left) || !double.IsFinite(rect.Top) ||
            !double.IsFinite(rect.Width) || !double.IsFinite(rect.Height)) return;

        var cfg = App.Config;
        cfg.WindowBounds ??= new();
        cfg.WindowBounds[BoundsKey(window)] = new[] { rect.Left, rect.Top, rect.Width, rect.Height };
        ConfigStore.Save(cfg);
    }
}
