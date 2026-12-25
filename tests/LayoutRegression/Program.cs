using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using OAIRouter;

internal static class Program
{
    static void Check(bool value, string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }

    static IEnumerable<T> Desc<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var nested in Desc<T>(child)) yield return nested;
        }
    }

    [STAThread] static int Main()
    {
        try
        {
            typeof(App).GetProperty("IsDev")!.SetValue(null, true);
            Directory.CreateDirectory(ConfigStore.Dir);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/OAIRouter;component/Theme.xaml", UriKind.Relative) });
            app.Resources["BoolToVis"] = new BoolToVis();
            app.Resources["InverseBoolToVis"] = new InverseBoolToVis();
            app.Resources["LevelToBrush"] = new LevelToBrush();
            Accent.Init();
            app.Resources["AccentBrush"] = Accent.MainBrush; app.Resources["AccentDarkBrush"] = Accent.DarkBrush;
            app.Resources["AccentSoftBrush"] = Accent.SoftBrush; app.Resources["AccentHoverBrush"] = Accent.HoverBrush;

            var window = new MainWindow();
            window.Show();
            void Layout() { window.UpdateLayout(); window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { })); window.UpdateLayout(); }
            Layout();

            Border Card(string name) => (Border)window.FindName(name);
            var service = Card("ServiceCard");
            var stats = Card("StatsCard");
            var mapping = Card("MappingCard");
            Border CardOf(string title)
            {
                var text = Desc<TextBlock>(window).First(t => t.Text == title && t.IsVisible);
                DependencyObject? current = text;
                while (current is not null && current is not Border card) current = VisualTreeHelper.GetParent(current);
                return (Border)current!;
            }
            var upstream = CardOf("上游配置");
            var log = CardOf("运行日志");

            Rect Bounds(FrameworkElement element) => new(element.PointToScreen(new Point(0, 0)), element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight)));
            var up = Bounds(upstream); var lg = Bounds(log); var mp = Bounds(mapping); var sv = Bounds(service); var st = Bounds(stats);

            Check(Math.Abs(lg.Right - up.Right) < 1.5, "运行日志右边与上游配置右边对齐");
            Check(Math.Abs(mp.Left - up.Right) > 4 && mp.Left > up.Right, "模型映射位于左列右侧");
            Check(mp.Top <= up.Top + 1.5 && mp.Bottom >= lg.Bottom - 1.5, "模型映射跨上游与日志两行");
            Check(mp.Height > up.Height + lg.Height, "模型映射高度大于上游或日志任一块（占满左列两块高度）");
            Check(st.Left > sv.Right, "请求统计位于服务右侧");
            Check(Math.Abs(sv.Top - st.Top) < 1.5 && Math.Abs(sv.Height - st.Height) < 1.5, "服务与请求统计同高");

            var cfg = (AppConfig)typeof(MainWindow).GetField("_cfg", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            var topCol = (Thumb)window.FindName("TopColSplitter");
            var bodyCol = (Thumb)window.FindName("BodyColSplitter");
            var topRow = (Thumb)window.FindName("TopRowSplitter");
            var leftRow = (Thumb)window.FindName("LeftRowSplitter");

            void Drag(Thumb thumb, double h, double v) => thumb.RaiseEvent(new DragDeltaEventArgs(h, v) { RoutedEvent = Thumb.DragDeltaEvent });
            void Done(Thumb thumb) => thumb.RaiseEvent(new DragCompletedEventArgs(0, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });

            // 服务卡片内容超出时可滚动，不被卡片底边裁掉
            Check(Desc<ScrollViewer>(service).Any(sv => sv.VerticalScrollBarVisibility == ScrollBarVisibility.Auto), "服务卡片内容可滚动，避免窄/矮时被遮挡");

            // 分隔条静止时没有分隔线，只在悬停 / 拖动时高亮
            foreach (var splitter in new[] { topCol, bodyCol, topRow, leftRow })
            {
                splitter.ApplyTemplate();
                var bar = splitter.Template.FindName("bar", splitter) as Border;
                Check(bar is not null && (bar.Background == null || bar.Background == System.Windows.Media.Brushes.Transparent), "分隔条静止时不画分隔线");
            }

            // 服务 / 请求统计 宽度
            var serviceBefore = service.ActualWidth; var statsBefore = stats.ActualWidth;
            Drag(topCol, 40, 0); Layout();
            Check(Math.Abs(service.ActualWidth - serviceBefore - 40) < 1.5, "拖动服务/统计分隔条：服务加宽 40");
            Check(Math.Abs(stats.ActualWidth - statsBefore + 40) < 1.5, "拖动服务/统计分隔条：统计收窄 40");
            Check(window.FindName("ServiceCol") is ColumnDefinition sc && sc.Width.IsStar, "拖动后仍为星号比例（随窗口缩放）");
            Done(topCol);
            Check(cfg.MainLayout is { Length: 8 }, "拖动完成保存主界面布局比例");
            var saved = ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!;
            Check(saved.MainLayout is { Length: 8 } && Math.Abs(saved.MainLayout[0] - cfg.MainLayout![0]) < 0.001, "布局比例已写入配置文件");

            // 夹取：往左拖到极限，服务不低于最小宽度；往右拖到极限，统计不低于最小宽度
            Drag(topCol, -5000, 0); Layout();
            Check(Math.Abs(service.ActualWidth - 330) < 1.5, "服务宽度被夹到最小宽度 330");
            Drag(topCol, 5000, 0); Layout();
            Check(Math.Abs(stats.ActualWidth - 300) < 1.5, "请求统计被夹到最小宽度 300");
            Check(service.ActualWidth + stats.ActualWidth <= window.ActualWidth, "加宽不超出窗口");
            Drag(topCol, -500, 0); Layout();

            // 左列 / 右列 宽度
            var leftBefore = upstream.ActualWidth; var rightBefore = mapping.ActualWidth;
            Drag(bodyCol, 50, 0); Layout();
            Check(Math.Abs(upstream.ActualWidth - leftBefore - 50) < 1.5, "拖动左列/映射分隔条：左列加宽 50");
            Check(Math.Abs(mapping.ActualWidth - rightBefore + 50) < 1.5, "拖动左列/映射分隔条：映射收窄 50");
            Drag(bodyCol, -5000, 0); Layout();
            Check(Math.Abs(upstream.ActualWidth - 360) < 1.5, "左列被夹到最小宽度 360");
            Drag(bodyCol, 5000, 0); Layout();
            Check(Math.Abs(mapping.ActualWidth - 300) < 1.5, "模型映射被夹到最小宽度 300");
            Drag(bodyCol, -500, 0); Layout();

            // 顶部 / 主体 高度
            var topBefore = service.ActualHeight; var bodyBefore = upstream.ActualHeight + log.ActualHeight;
            Drag(topRow, 0, 30); Layout();
            Check(Math.Abs(service.ActualHeight - topBefore - 30) < 1.5, "拖动顶部/主体分隔条：顶部加高 30");
            Drag(topRow, 0, -5000); Layout();
            Check(Math.Abs(service.ActualHeight - 296) < 1.5, "顶部被夹到最小高度 296");
            Drag(topRow, 0, 5000); Layout();
            Check(Math.Abs(upstream.ActualHeight + log.ActualHeight + 10 - 260) < 2, "主体被夹到最小高度 260");
            Check(service.ActualHeight <= window.ActualHeight, "顶部加高不超出窗口");
            Drag(topRow, 0, -200); Layout();

            // 上游 / 日志 高度
            var upBefore = upstream.ActualHeight;
            Drag(leftRow, 0, 25); Layout();
            Check(Math.Abs(upstream.ActualHeight - upBefore - 25) < 1.5, "拖动上游/日志分隔条：上游加高 25");
            Drag(leftRow, 0, 5000); Layout();
            Check(Math.Abs(log.ActualHeight - 110) < 1.5, "运行日志被夹到最小高度 110");
            Drag(leftRow, 0, -5000); Layout();
            Check(Math.Abs(upstream.ActualHeight - 140) < 1.5, "上游配置被夹到最小高度 140");
            Drag(leftRow, 0, 200); Layout();
            Done(leftRow);

            // 窗口缩放后仍按比例缩放，且不超限
            var w1 = service.ActualWidth;
            window.Width = 1100; Layout();
            Check(service.ActualWidth < w1 && service.ActualWidth >= 330, "窗口缩小时模块按比例收窄且不低于最小值");
            window.Width = 1280; Layout();

            // 重启后恢复布局
            var expectedService = service.ActualWidth;
            var expectedMapping = mapping.ActualWidth;
            window.AllowClose(); window.Close();
            window = new MainWindow(); window.Show(); Layout();
            Check(Math.Abs(((Border)window.FindName("ServiceCard")).ActualWidth - expectedService) < 2, "重新打开窗口恢复服务宽度比例");
            Check(Math.Abs(((Border)window.FindName("MappingCard")).ActualWidth - expectedMapping) < 2, "重新打开窗口恢复映射宽度比例");

            // 最大化 → 最小化 → 从任务栏 / 托盘恢复，仍保持最大化
            window.WindowState = WindowState.Maximized; Layout();
            Check(window.WindowState == WindowState.Maximized, "窗口可最大化");
            window.WindowState = WindowState.Minimized; Layout();
            window.RestoreFromTray(silent: true); Layout();
            Check(window.WindowState == WindowState.Maximized, "最大化后最小化，再恢复仍保持最大化");
            window.Hide();
            window.RestoreFromTray(silent: true); Layout();
            Check(window.WindowState == WindowState.Maximized, "最大化状态隐藏到托盘后恢复仍保持最大化");
            window.WindowState = WindowState.Normal; Layout();
            window.WindowState = WindowState.Minimized; Layout();
            window.RestoreFromTray(silent: true); Layout();
            Check(window.WindowState == WindowState.Normal, "普通状态最小化后恢复仍是普通大小");

            // 自动滚动开关与视图菜单同步
            var toggle = (ToggleButton)window.FindName("AutoScrollButton");
            cfg = (AppConfig)typeof(MainWindow).GetField("_cfg", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            Check(toggle.IsChecked == cfg.AutoScrollLog, "自动滚动开关初始状态与配置一致");
            toggle.IsChecked = false; Layout();
            Check(!cfg.AutoScrollLog, "关闭自动滚动开关同步写配置");
            var run = typeof(MainWindow).GetMethod("Run", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var item = AppMenu.Build().SelectMany(g => g.Items).Single(i => i.Command == "toggle-scroll");
            run.Invoke(window, new object[] { item });
            Check(cfg.AutoScrollLog && toggle.IsChecked == true, "菜单切换自动滚动后开关同步为开启");
            run.Invoke(window, new object[] { item });
            Check(!cfg.AutoScrollLog && toggle.IsChecked == false, "菜单再次切换后开关同步为关闭");
            toggle.IsChecked = true;

            // 滚动条是自绘样式
            var listBox = Desc<ListBox>(window).First();
            var scrollBar = Desc<ScrollBar>(listBox).FirstOrDefault();
            Check(scrollBar is null || scrollBar.Width == 10 || scrollBar.Orientation == Orientation.Horizontal, "滚动条使用 10px 细样式");

            window.AllowClose(); window.Close();
            app.Shutdown();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
