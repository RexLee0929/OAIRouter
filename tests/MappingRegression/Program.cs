using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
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
    static void DoubleClick(UIElement target)
    {
        var e = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
        typeof(MouseButtonEventArgs).GetField("_count", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(e, 2);
        target.RaiseEvent(e);
    }
    [STAThread] static int Main()
    {
        try
        {
            typeof(App).GetProperty("IsDev")!.SetValue(null, true);
            Check(App.IsDev && ConfigStore.Dir.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase), "数据隔离在测试目录");
            Directory.CreateDirectory(ConfigStore.Dir);
            var old = ConfigStore.FromJson("{\"ModelMap\":[{\"Alias\":\"old\",\"Target\":\"model\"}]} ")!;
            Check(old.ModelMap.Single().Mode == "" && old.MapColumnWidths.SequenceEqual(new double[] {150,150,106}), "旧配置缺少模式和列宽时兼容默认值");
            Check(ConfigStore.Save(old), "写入独立旧配置");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/OAIRouter;component/Theme.xaml", UriKind.Relative) });
            app.Resources["BoolToVis"] = new BoolToVis(); app.Resources["InverseBoolToVis"] = new InverseBoolToVis(); app.Resources["LevelToBrush"] = new LevelToBrush();
            Accent.Init(); app.Resources["AccentBrush"] = Accent.MainBrush; app.Resources["AccentDarkBrush"] = Accent.DarkBrush; app.Resources["AccentSoftBrush"] = Accent.SoftBrush; app.Resources["AccentHoverBrush"] = Accent.HoverBrush;
            var window = new MainWindow(); window.Show();
            void Layout() { window.UpdateLayout(); window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { })); window.UpdateLayout(); }
            void Invoke(string name, params object[] args) => typeof(MainWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, args);
            Layout();
            var view = (MappingTableView)window.FindName("MappingView");
            var items = (ItemsControl)view.FindName("Items"); var scroll = (ScrollViewer)view.FindName("RowsScroll");
            var cfg = (AppConfig)typeof(MainWindow).GetField("_cfg", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
            for (int i = 0; i < 30; i++) cfg.ModelMap.Add(new ModelMapping { Alias = "existing" + i, Target = "model" });
            Layout(); scroll.ScrollToBottom(); Layout(); Check(scroll.VerticalOffset > 0, "添加前映射列表已滚动到底部");
            var formerFirst = cfg.ModelMap[0]; Invoke("AddMap"); Layout();
            var map = cfg.ModelMap[0]; Check(map.IsEditing && map.Alias.StartsWith("alias") && ReferenceEquals(cfg.ModelMap[1], formerFirst), "新映射置顶并进入编辑");
            Check(scroll.VerticalOffset == 0, "新增映射后滚动到顶部");
            var container = (DependencyObject)items.ItemContainerGenerator.ContainerFromIndex(0);
            var combos = Desc<ComboBox>(container).Where(c => c.IsVisible).ToArray();
            Check(combos.Length == 3 && combos.All(c => c.IsEditable), "别名、实际名称、模式都是可编辑下拉框");
            Check(combos.All(c => c.Style == view.FindResource("CellCombo")), "别名 / 实际名称 / 模式使用同款下拉样式");
            var aliasCombo = combos.First(c => c.Name == "AliasCombo");
            var targetCombo = combos.First(c => Grid.GetColumn(c) == 1);
            var modeCombo = combos.First(c => Grid.GetColumn(c) == 2);
            void Enter(UIElement target) { var source = PresentationSource.FromVisual(target)!; var e = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent }; target.RaiseEvent(e); }

            // 别名预设：首项「自定义」，其后按模型对应的上游分组（上游配置顺序，不按名称排序），每组「前缀-原名」+「供应商/原名」
            cfg.Routes.Add(new RouteRule { Prefix = "zeta", Name = "Zeta", Upstream = "https://z.example.com" });
            cfg.Routes.Add(new RouteRule { Prefix = "newapi", Name = "NewAPI", Upstream = "https://api.example.com" });
            cfg.Routes.Add(new RouteRule { Prefix = "alpha", Name = "Alpha", Upstream = "https://a.example.com" });
            map.Target = "DeepSeek-V4-Pro"; Layout();
            aliasCombo.ApplyTemplate();
            var aliasEditor = (TextBox)aliasCombo.Template.FindName("PART_EditableTextBox", aliasCombo);
            aliasCombo.IsDropDownOpen = true; Layout();
            var aliasChoices = aliasCombo.Items.Cast<AliasChoice>().ToArray();
            Check(aliasChoices.Select(c => c.Text).SequenceEqual(new[]
            {
                "自定义", "直接输入自定义别名",
                "Zeta", "zeta-DeepSeek-V4-Pro", "Zeta/DeepSeek-V4-Pro",
                "NewAPI", "newapi-DeepSeek-V4-Pro", "NewAPI/DeepSeek-V4-Pro",
                "Alpha", "alpha-DeepSeek-V4-Pro", "Alpha/DeepSeek-V4-Pro",
            }), "别名下拉按「自定义」+ 上游配置顺序分组（不按名称排序），每组先前缀后供应商");
            Check(aliasChoices.Where(c => c.IsHeader).Select(c => c.Text).SequenceEqual(new[] { "自定义", "Zeta", "NewAPI", "Alpha" }),
                "分组标题依次为自定义与各上游");
            var aliasPopup = (Popup)aliasCombo.Template.FindName("PART_Popup", aliasCombo);
            var aliasPopupTexts = Desc<TextBlock>(aliasPopup.Child).Where(t => t.IsVisible).Select(t => t.Text).ToList();
            Check(new[] { "自定义", "Zeta", "NewAPI", "Alpha" }.All(aliasPopupTexts.Contains), "别名下拉弹层渲染分组标题");
            Check(aliasPopupTexts.Contains("直接输入自定义别名") && aliasPopupTexts.Contains("Zeta/DeepSeek-V4-Pro"), "别名下拉弹层渲染各组选项");
            var headerContainers = Desc<ComboBoxItem>(aliasPopup.Child).Where(i => i.DataContext is AliasChoice { IsHeader: true }).ToList();
            Check(headerContainers.Count == 4 && headerContainers.All(i => !i.IsEnabled), "分组标题项不可选中");
            var preset = aliasChoices.First(c => c.Text == "NewAPI/DeepSeek-V4-Pro");
            aliasCombo.SelectedItem = preset; Layout();
            Check(map.Alias == "NewAPI/DeepSeek-V4-Pro", "选择预设别名写入别名");
            aliasCombo.IsDropDownOpen = false; Layout();

            // 模型在模型库勾选了上游：只按该模型对应的上游分组
            ModelLibrary.SetRoutes(cfg, "DeepSeek-V4-Pro", new[] { "newapi" });
            aliasCombo.IsDropDownOpen = true; Layout();
            aliasChoices = aliasCombo.Items.Cast<AliasChoice>().ToArray();
            Check(aliasChoices.Where(c => c.IsHeader).Select(c => c.Text).SequenceEqual(new[] { "自定义", "NewAPI" }),
                "模型勾选上游后别名下拉只列出对应上游分组");
            Check(aliasChoices.Select(c => c.Text).SequenceEqual(new[]
            {
                "自定义", "直接输入自定义别名", "NewAPI", "newapi-DeepSeek-V4-Pro", "NewAPI/DeepSeek-V4-Pro",
            }), "对应上游分组给出前缀与供应商两种形式");

            // 选中「自定义」不改写别名，焦点回到输入框等用户直接输入
            aliasCombo.SelectedItem = aliasChoices.First(c => c.Kind == AliasChoiceKind.Custom); Layout();
            Check(map.Alias == "NewAPI/DeepSeek-V4-Pro", "选择「自定义」不把提示文案写入别名");
            aliasCombo.IsDropDownOpen = false; Layout();
            aliasCombo.Text = "my-custom-alias"; Layout();
            Check(map.Alias == "my-custom-alias", "别名下拉可直接输入自定义别名");
            Enter(aliasEditor!); Check(!map.IsEditing, "别名输入框回车结束编辑");
            ModelLibrary.SetRoutes(cfg, "DeepSeek-V4-Pro", Array.Empty<string>());

            map.IsEditing = true; Layout();
            combos = Desc<ComboBox>(container).Where(c => c.IsVisible).ToArray();
            targetCombo = combos.First(c => Grid.GetColumn(c) == 1); targetCombo.ApplyTemplate();
            var editor = (TextBox)targetCombo.Template.FindName("PART_EditableTextBox", targetCombo); Check(editor != null, "找到可编辑下拉框输入框");
            targetCombo.IsDropDownOpen = true; Layout(); Enter(editor!); Check(map.IsEditing, "下拉打开时回车不提前结束编辑");
            targetCombo.IsDropDownOpen = false; Layout(); Enter(editor!); Check(!map.IsEditing, "可编辑下拉输入框回车结束编辑");
            var header = (Grid)view.FindName("Header"); var thumbs = Desc<Thumb>(header).OrderBy(Grid.GetColumn).ToArray(); Check(thumbs.Length == 3, "三列均提供拖动控件");
            for (int i = 0; i < 3; i++) { var before = header.ColumnDefinitions[i].Width.Value; thumbs[i].RaiseEvent(new DragDeltaEventArgs(17, 0) { RoutedEvent = Thumb.DragDeltaEvent }); Check(Math.Abs(header.ColumnDefinitions[i].Width.Value - before - 17) < .01, $"第{i + 1}列拖动调整宽度"); }
            for (int i = 0; i < 3; i++) thumbs[i].RaiseEvent(new DragDeltaEventArgs(350, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            Layout();
            var headerScroll = (ScrollViewer)view.FindName("HeaderScroll");
            Check(scroll.ScrollableWidth > 0, "加宽后映射列表可横向滚动");
            scroll.ScrollToHorizontalOffset(scroll.ScrollableWidth / 2); Layout();
            Check(scroll.HorizontalOffset > 0 && Math.Abs(scroll.HorizontalOffset - headerScroll.HorizontalOffset) < 1, "横向滚动时表头与内容偏移一致");
            thumbs[0].RaiseEvent(new DragCompletedEventArgs(17, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            var loaded = ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!;
            Check(loaded.MapColumnWidths.SequenceEqual(header.ColumnDefinitions.Take(3).Select(c => c.Width.Value)), "拖动完成立即保存列宽");
            var row = Desc<Grid>(container).First(g => g.ColumnDefinitions.Count == 5);
            Layout(); for (int i = 0; i < 3; i++) Check(Math.Abs(row.ColumnDefinitions[i].ActualWidth - header.ColumnDefinitions[i].ActualWidth) < 1, $"第{i + 1}列表头与行宽对齐");

            // 实际名称下拉框宽度贴合列宽，不超宽
            combos = Desc<ComboBox>(container).Where(c => c.IsVisible).ToArray();
            targetCombo = combos.First(c => Grid.GetColumn(c) == 1); modeCombo = combos.First(c => Grid.GetColumn(c) == 2);
            Layout();
            Check(targetCombo.ActualWidth <= header.ColumnDefinitions[1].ActualWidth + 0.5, "实际名称下拉框不超出所在列宽");
            Check(Math.Abs(targetCombo.ActualWidth - (header.ColumnDefinitions[1].ActualWidth - 8)) < 1.5, "实际名称下拉框宽度贴合本列");
            Check(Math.Abs(modeCombo.ActualWidth - (header.ColumnDefinitions[2].ActualWidth - 8)) < 1.5, "模式下拉框宽度贴合本列");

            // 下拉弹层宽度与输入框一致
            targetCombo.ApplyTemplate(); targetCombo.IsDropDownOpen = true; Layout();
            var popup = (Popup)targetCombo.Template.FindName("PART_Popup", targetCombo);
            var popupBorder = (Border)popup.Child;
            Check(Math.Abs(popupBorder.ActualWidth - targetCombo.ActualWidth) < 1.5, "下拉弹层宽度与下拉框宽度一致");
            targetCombo.IsDropDownOpen = false; Layout();

            // 双击别名进入编辑
            map.IsEditing = false; Layout();
            var aliasText = Desc<TextBlock>(container).First(t => t.IsVisible && t.Text == map.Alias);
            DoubleClick(aliasText); Layout();
            Check(map.IsEditing, "双击别名进入编辑");

            // 取消编辑：Esc 还原旧值
            map.Alias = "changed"; var cancel = typeof(MappingTableView).GetMethod("CancelEdit", BindingFlags.Public | BindingFlags.Instance)!;
            cancel.Invoke(view, new object[] { map }); Check(!map.IsEditing && map.Alias != "changed", "Esc 取消编辑还原别名");

            var expectedWidths = loaded.MapColumnWidths;

            // 模型映射独立窗口：与主界面共用同一表格控件；只有点保存才应用
            var beforeCount = cfg.ModelMap.Count;
            var mw = new MappingWindow { Owner = window }; mw.Show(); Layout();
            var mview = (MappingTableView)mw.FindName("View");
            Check(Desc<MappingTableView>(mw).Any(v => ReferenceEquals(v, mview)) && mview.IsLoaded, "模型映射窗口复用映射表控件");
            Check(mview.FindName("Items") is ItemsControl mi && ((System.Collections.IEnumerable)mi.ItemsSource).Cast<ModelMapping>().Count() == beforeCount, "窗口加载当前映射副本");
            mview.AddMap(); mw.Close(); Layout();
            Check(cfg.ModelMap.Count == beforeCount, "关闭映射窗口不保存修改");
            var mw2 = new MappingWindow { Owner = window }; mw2.Show(); Layout();
            var mview2 = (MappingTableView)mw2.FindName("View");
            var added = mview2.AddMap()!; added.Alias = "alias-win"; added.Target = "gpt-6-luna"; added.IsEditing = false;
            typeof(MappingWindow).GetMethod("OnSave", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mw2, new object[] { mw2, new RoutedEventArgs() });
            Layout();
            Check(cfg.ModelMap.Count == beforeCount + 1 && cfg.ModelMap.Any(m => m.Alias == "alias-win" && m.Target == "gpt-6-luna"), "点保存后映射写入配置");
            Check(ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!.ModelMap.Any(m => m.Alias == "alias-win"), "保存后立即落盘");

            var upstream = new UpstreamSettingsWindow(new RouteRule(), _ => false) { Owner = window };
            upstream.Show(); Layout();
            Check(Desc<TextBlock>(upstream).Any(t => t.IsVisible && t.Text == "用户 ID（可选）"), "上游配置显示用户 ID 标签");
            upstream.Close();
            window.AllowClose(); window.Close();
            window = new MainWindow(); window.Show(); Layout();
            var restored = (Grid)((MappingTableView)window.FindName("MappingView")).FindName("Header");
            Check(restored.ColumnDefinitions.Take(3).Select(c => c.Width.Value).SequenceEqual(expectedWidths), "重新构造窗口恢复保存的三列宽度");
            window.AllowClose(); window.Close(); app.Shutdown(); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
