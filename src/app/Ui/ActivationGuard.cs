using System.Windows;

namespace OAIRouter.Ui;

/// <summary>
/// 窗口切到后台再切回来时的前台保护。
///
/// 场景：编辑窗口（或工具窗口）打开时切到别的程序，再点任务栏图标回到本程序 ——
/// Windows 激活的是任务栏上的主窗口，而主窗口此刻被模态窗口禁用，模态子窗口会被压到后面，
/// 看起来就像「编辑窗口消失了」。这里监听 owner 链的 Activated：owner 被激活时，
/// 把仍然打开的本窗口重新激活，保证最上层的对话框留在前台。
/// </summary>
public static class ActivationGuard
{
    public static void KeepAboveOwner(Window window)
    {
        for (var owner = window.Owner; owner is not null; owner = owner.Owner)
        {
            var target = owner;
            target.Activated += (_, _) => BringForward(window);
        }
    }

    private static void BringForward(Window window)
    {
        if (!window.IsVisible || !window.IsLoaded) return;
        var app = Application.Current;
        if (app is null) return;

        // 本程序里当前激活的是本窗口的后代（例如工具窗口之上的编辑对话框）：交给后代自己处理，别把它压下去
        var active = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        if (active is not null && !ReferenceEquals(active, window) && IsOwnedBy(active, window)) return;

        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        if (!window.IsActive) window.Activate();
    }

    private static bool IsOwnedBy(Window child, Window ancestor)
    {
        for (var owner = child.Owner; owner is not null; owner = owner.Owner)
            if (ReferenceEquals(owner, ancestor)) return true;
        return false;
    }
}
