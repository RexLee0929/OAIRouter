using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using OAIRouter;

internal static class Program
{
    static void Check(bool value, string label) { if (!value) throw new Exception(label); Console.WriteLine("PASS " + label); }

    static T Field<T>(object target, string name)
        => (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    static void Call(object target, string name, params object[] args)
        => target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);

    static IEnumerable<T> Desc<T>(DependencyObject root) where T : DependencyObject
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T t) yield return t;
            foreach (var nested in Desc<T>(child)) yield return nested;
        }
    }

    static void Pump(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));
        window.UpdateLayout();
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

            var cfg = App.Config;
            cfg.Routes.Clear();
            cfg.Routes.Add(new RouteRule { Prefix = "openai", Name = "OpenAI 官方", Upstream = "https://api.openai.com", Mode = "responses" });
            cfg.Routes.Add(new RouteRule { Prefix = "ds", Name = "DeepSeek", Upstream = "https://api.deepseek.com/v1", Mode = "chat" });
            cfg.Models.Clear();
            foreach (var name in new[] { "gpt-6-luna", "deepseek-v4-pro", "kimi-k3" }) cfg.Models.Add(name);
            cfg.ModelRoutes.Clear();
            cfg.WindowBounds.Clear();
            ModelLibrary.SetRoutes(cfg, "gpt-6-luna", new[] { "openai" });
            ModelLibrary.SetRoutes(cfg, "deepseek-v4-pro", new[] { "ds" });
            cfg.ModelMap.Clear();
            cfg.ModelConfigs.Clear();
            cfg.Pricing.Clear();
            cfg.ModelConfigs.Add(new ModelConfig { Name = "gpt-6-luna", Route = "openai", Endpoint = "https://api.openai.com/v1/responses", AutoMap = true });
            cfg.ModelMap.Add(new ModelMapping { Alias = "openai-gpt-6-luna", Target = "gpt-6-luna" });
            cfg.Pricing.Add(new PriceRule { Route = "*", Model = "gpt-6-luna", TierFrom = "0", InputPerM = 2.5, OutputPerM = 10, CacheReadPerM = 0.25 });
            cfg.Pricing.Add(new PriceRule { Route = "openai", Model = "deepseek-v4-pro", TierFrom = "272000", TierTo = "1000000", InputPerM = 1500, OutputPerM = 0.5 });

            /* ---------------- 模型库：保存才生效 + 勾选上游 ---------------- */
            var models = new ModelsWindow(); models.Show(); Pump(models);
            var modelsDraft = Field<System.Collections.ObjectModel.ObservableCollection<ModelRow>>(models, "_draft");
            Check(modelsDraft.Count == 3, "模型库加载全部模型");
            var lunaRow = modelsDraft.First(r => r.Name == "gpt-6-luna");
            Check(lunaRow.Routes.Select(r => r.Prefix).SequenceEqual(new[] { "openai", "ds" }), "模型库为每个模型列出全部上游勾选项");
            Check(lunaRow.Routes.Single(r => r.Prefix == "openai").IsChecked && !lunaRow.Routes.Single(r => r.Prefix == "ds").IsChecked, "模型库回显模型已勾选的上游");
            var dsTick = lunaRow.Routes.Single(r => r.Prefix == "ds");
            var dsBox = Desc<CheckBox>(models).First(c => ReferenceEquals(c.DataContext, dsTick));
            Check((string)dsBox.Content == "DeepSeek", "模型库上游勾选框显示上游名称");
            dsBox.IsChecked = true; Pump(models);
            Check(dsTick.IsChecked, "勾选上游先落在草稿");
            models.Close(); Pump(models);
            Check(cfg.ModelRoutes["gpt-6-luna"].SequenceEqual(new[] { "openai" }), "直接关闭模型库窗口不保存上游勾选");

            var models2 = new ModelsWindow(); models2.Show(); Pump(models2);
            var modelsDraft2 = Field<System.Collections.ObjectModel.ObservableCollection<ModelRow>>(models2, "_draft");
            var dsTick2 = modelsDraft2.First(r => r.Name == "gpt-6-luna").Routes.Single(r => r.Prefix == "ds");
            Desc<CheckBox>(models2).First(c => ReferenceEquals(c.DataContext, dsTick2)).IsChecked = true;
            ((TextBox)models2.FindName("NewBox")).Text = "new-model";
            Call(models2, "OnAdd", models2, new RoutedEventArgs()); Pump(models2);
            Call(models2, "OnSave", models2, new RoutedEventArgs());
            Check(cfg.Models.Contains("new-model"), "模型库点保存后写入配置");
            Check(cfg.ModelRoutes["gpt-6-luna"].OrderBy(x => x).SequenceEqual(new[] { "ds", "openai" }), "模型库保存勾选的上游");
            Check(!cfg.ModelRoutes.ContainsKey("new-model"), "未勾选上游的新模型不写对应关系（不限定上游）");
            var savedModels = ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!;
            Check(savedModels.Models.Contains("new-model") && savedModels.ModelRoutes["gpt-6-luna"].Length == 2, "模型库与上游勾选保存后立即落盘");
            // 还原 gpt-6-luna 只对应 openai，供后续模型配置用例使用
            ModelLibrary.SetRoutes(cfg, "gpt-6-luna", new[] { "openai" });
            ConfigStore.Save(cfg);
            models2.Close();

            /* ---------------- 价格设置：只读展示 + 千位分隔 ---------------- */
            var priceRule = cfg.Pricing[1];
            Check(priceRule.TierFromText == "272,000" && priceRule.TierToText == "1,000,000" && priceRule.InputText == "1,500" && priceRule.OutputText == "0.5",
                "价格展示数值使用千位分隔法");
            Check(cfg.Pricing[0].InputText == "2.5", "价格小数保持原值不补零");

            var pricing = new PricingWindow(); pricing.Show(); Pump(pricing);
            Check(!Desc<TextBox>(pricing).Any(), "价格设置窗口没有可直接编辑的输入框（只读展示）");
            Check(Desc<TextBlock>(pricing).Any(t => t.IsVisible && t.Text == "272,000"), "价格设置窗口按千位分隔展示挡位");
            Check(Desc<TextBlock>(pricing).Any(t => t.IsVisible && t.Text == "1,500"), "价格设置窗口按千位分隔展示单价");
            var priceDraft = Field<System.Collections.ObjectModel.ObservableCollection<PriceRule>>(pricing, "_draft");
            priceDraft.Add(new PriceRule { Route = "*", Model = "gpt-6-luna", TierFrom = "128000", InputPerM = 1 });
            pricing.Close(); Pump(pricing);
            Check(cfg.Pricing.Count == 2, "直接关闭价格设置窗口不保存修改");
            var pricing2 = new PricingWindow(); pricing2.Show(); Pump(pricing2);
            priceDraft = Field<System.Collections.ObjectModel.ObservableCollection<PriceRule>>(pricing2, "_draft");
            priceDraft.Add(new PriceRule { Route = "*", Model = "gpt-6-luna", TierFrom = "128000", InputPerM = 1 });
            Call(pricing2, "OnSave", pricing2, new RoutedEventArgs());
            Check(cfg.Pricing.Count == 3 && cfg.Pricing.Any(p => p.TierFrom == "128000"), "价格设置点保存后写入配置");
            pricing2.Close();

            // 端到端：价格设置点「添加价格」→ 编辑窗口保存 → 列表出现新规则（模态返回后才加入草稿）
            var pricing3 = new PricingWindow(); pricing3.Show(); Pump(pricing3);
            var addPriceButton = Desc<Button>(pricing3).First(b => (b.Content as string) == "添加价格");
            pricing3.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dlg = Application.Current.Windows.OfType<PriceEditWindow>().FirstOrDefault(w => w.IsVisible);
                if (dlg is null) return;
                ((ComboBox)dlg.FindName("ModelBox")).Text = "kimi-k3";
                ((TextBox)dlg.FindName("InputBox")).Text = "1,234";
                Call(dlg, "Save");
            }));
            addPriceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(pricing3);
            var priceDraft3 = Field<System.Collections.ObjectModel.ObservableCollection<PriceRule>>(pricing3, "_draft");
            Check(priceDraft3.Any(r => r.Model == "kimi-k3" && r.InputPerM == 1234), "价格设置添加后在草稿列表立即出现");
            Check(Desc<TextBlock>(pricing3).Any(t => t.IsVisible && t.Text == "1,234"), "价格设置列表按千位分隔展示新规则");
            Check(cfg.Pricing.Count == 3, "价格设置未点保存前不写入配置");
            pricing3.Close();

            /* ---------------- 价格编辑窗口：统一表单 + 千位分隔 ---------------- */
            var priceEdit = new PriceEditWindow(cfg.Pricing[1]); priceEdit.Show(); Pump(priceEdit);
            Check(priceEdit.Title == "编辑价格" && ((TextBox)priceEdit.FindName("TierFromBox")).Text == "272,000", "价格编辑窗口回显千位分隔挡位");
            Check(((TextBox)priceEdit.FindName("InputBox")).Text == "1,500", "价格编辑窗口回显千位分隔单价");
            ((TextBox)priceEdit.FindName("TierFromBox")).Text = "300,000";
            ((TextBox)priceEdit.FindName("InputBox")).Text = "1,250.5";
            ((TextBox)priceEdit.FindName("CacheWriteBox")).Text = "";
            Call(priceEdit, "Save");
            var priceResult = priceEdit.Result!;
            Check(priceResult.TierFrom == "300000" && priceResult.InputPerM == 1250.5 && priceResult.CacheWritePerM == 0, "价格编辑保存时去掉分隔符并按数值存储");
            priceEdit.Close();

            var newPrice = new PriceEditWindow(null); newPrice.Show(); Pump(newPrice);
            Check(newPrice.Title == "添加价格" && ((ComboBox)newPrice.FindName("RouteBox")).Text == "*", "添加价格默认通配路由与模型");
            ((TextBox)newPrice.FindName("TierFromBox")).Text = "300";
            ((TextBox)newPrice.FindName("TierToBox")).Text = "100";
            Call(newPrice, "Save");
            Check(newPrice.Result is null && Desc<TextBlock>(newPrice).Any(t => t.Visibility == Visibility.Visible && t.Text.Contains("大于起点")), "挡位终点不大于起点时拒绝保存");
            ((TextBox)newPrice.FindName("TierToBox")).Text = "128,000";
            ((TextBox)newPrice.FindName("ValidToBox")).Text = "2027-01-01";
            Call(newPrice, "Save");
            Check(newPrice.Result is { TierFrom: "300", TierTo: "128000", ValidTo: "2027-01-01" }, "新价格保存成功");
            newPrice.Close();

            /* ---------------- 模型编辑窗口：上游自动对应 + 表单 ---------------- */
            var edit = new ModelEditWindow(null, null); edit.Show(); Pump(edit);
            var nameBox = (ComboBox)edit.FindName("NameBox");
            var routeBox = (ComboBox)edit.FindName("RouteBox");
            var endpointBox = (TextBox)edit.FindName("EndpointBox");
            var routeHint = (TextBlock)edit.FindName("RouteHint");
            var autoSwitch = (ToggleButton)edit.FindName("AutoMapSwitch");
            var preview = (TextBlock)edit.FindName("AutoMapPreview");
            var thinkingBox = (CheckBox)edit.FindName("ThinkingBox");
            var thinkingPanel = (StackPanel)edit.FindName("ThinkingPanel");
            Check(thinkingPanel.Visibility == Visibility.Collapsed, "思考模式未开启时隐藏思考选项");
            var heightBefore = edit.ActualHeight;
            Check(routeBox.Items.Count == 2 && routeBox.SelectedItem is null && endpointBox.Text == "",
                "未选模型时不自动选择，列出全部上游");

            // 模型库勾选了唯一上游：选模型后自动对应
            nameBox.Text = "gpt-6-luna"; Pump(edit);
            Check(routeBox.Items.Count == 1 && routeBox.SelectedIndex == 0, "选择模型后自动选中模型库勾选的唯一上游");
            Check(endpointBox.Text == $"http://127.0.0.1:{cfg.Port}/openai/v1", "自动对应上游后填写程序内映射地址（本机监听 + 前缀 + /v1）");
            Check(routeHint.Text.Contains("自动选择") && routeHint.Text.Contains("OpenAI 官方"), "上游提示说明已按模型库勾选自动选择");

            // 模型库未勾选上游：列出全部上游，由用户选择
            nameBox.Text = "kimi-k3"; Pump(edit);
            Check(routeBox.Items.Count == 2, "模型未勾选上游时列出全部上游");
            Check(routeHint.Text.Contains("未为「kimi-k3」勾选上游"), "模型未勾选上游时提示可选择任意上游");
            routeBox.SelectedIndex = 0; Pump(edit);
            Check(endpointBox.Text == $"http://127.0.0.1:{cfg.Port}/openai/v1", "选择上游后自动填写程序内映射地址");
            routeBox.SelectedIndex = 1; Pump(edit);
            Check(endpointBox.Text == $"http://127.0.0.1:{cfg.Port}/ds/v1", "切换上游后映射地址跟随上游前缀");

            // 模型库勾选了多个上游：只列出这些上游，由用户自选
            ModelLibrary.SetRoutes(cfg, "deepseek-v4-pro", new[] { "ds", "openai" });
            nameBox.Text = "deepseek-v4-pro"; Pump(edit);
            Check(routeBox.Items.Count == 2 && routeBox.SelectedItem is null, "模型勾选多个上游时不自动选中，由用户自选");
            Check(routeHint.Text.Contains("多个上游") && routeHint.Text.Contains("请在「上游」中选择一个"), "模型勾选多个上游时提示自选");
            routeBox.SelectedIndex = 1; Pump(edit);
            Check(endpointBox.Text == $"http://127.0.0.1:{cfg.Port}/ds/v1", "多个上游中自选后映射地址跟随所选上游");
            Check(routeHint.Text.Contains("当前选择"), "自选上游后提示当前选择");
            ModelLibrary.SetRoutes(cfg, "deepseek-v4-pro", new[] { "ds" });

            // 自动映射 / 自动供应商开关（用未勾选上游的模型，便于手动切上游）
            nameBox.Text = "kimi-k3"; Pump(edit);
            routeBox.SelectedIndex = 1; Pump(edit);
            var vendorSwitch = (ToggleButton)edit.FindName("AutoVendorSwitch");
            autoSwitch.IsChecked = true; Pump(edit);
            Check(preview.Text.Contains("kimi-k3 → ds-kimi-k3"), "开启自动映射后预览「原名 → 前缀-原名」");
            vendorSwitch.IsChecked = true; Pump(edit);
            Check(autoSwitch.IsChecked == false && vendorSwitch.IsChecked == true, "两个开关互斥：开启自动供应商会关掉自动模型映射");
            Check(preview.Text.Contains("kimi-k3 → DeepSeek/kimi-k3"), "自动供应商预览「原名 → 上游名称/原名」");
            autoSwitch.IsChecked = true; Pump(edit);
            Check(autoSwitch.IsChecked == true && vendorSwitch.IsChecked == false, "两个开关互斥：开启自动模型映射会关掉自动供应商");
            Check(preview.Text.Contains("kimi-k3 → ds-kimi-k3"), "切回前缀模式预览「原名 → 前缀-原名」");
            autoSwitch.IsChecked = false; Pump(edit);
            Check(preview.Text.Contains("关闭"), "两个开关都关闭时不生成映射");
            vendorSwitch.IsChecked = true; Pump(edit);
            thinkingBox.IsChecked = true; Pump(edit);
            Check(thinkingPanel.Visibility == Visibility.Visible, "勾选思考模式后展开思考相关选项");
            Check(Math.Abs(edit.ActualHeight - heightBefore) < 0.5, "勾选思考模式后窗口高度不变");
            Check(Math.Abs(edit.Height - Math.Floor(edit.Height)) < 0.001, "编辑窗口高度为整数（避免底部黑线）");
            var defaultBox = (ComboBox)edit.FindName("DefaultThinkingBox");
            var levelPanel = (WrapPanel)edit.FindName("LevelPanel");
            var levelBoxes = levelPanel.Children.OfType<CheckBox>().ToList();
            Check(levelBoxes.Select(c => (string)c.Content).SequenceEqual(new[] { "低", "中", "高", "超高", "极致" }), "支持的思考强度为低中高超高极致");
            Check(defaultBox.Items.Cast<string>().SequenceEqual(new[] { "自动", "低", "中", "高" }), "默认思考强度按已勾选的强度动态生成（自动 + 低中高）");
            levelBoxes[4].IsChecked = true; Pump(edit);
            Check(defaultBox.Items.Cast<string>().SequenceEqual(new[] { "自动", "低", "中", "高", "极致" }), "勾选更多支持强度后默认思考强度选项跟随增加");
            defaultBox.SelectedItem = "高";
            levelBoxes[1].IsChecked = false; Pump(edit);
            Check(defaultBox.Items.Cast<string>().SequenceEqual(new[] { "自动", "低", "高", "极致" }), "取消支持强度后默认思考强度选项跟随移除");
            Check((string?)defaultBox.SelectedItem == "高", "已选默认强度仍受支持时保持不变");
            levelBoxes[2].IsChecked = false; Pump(edit);
            Check((string?)defaultBox.SelectedItem == "自动", "已选默认强度不再受支持时回到自动");
            levelBoxes[2].IsChecked = true; defaultBox.SelectedItem = "高"; Pump(edit);
            var inputPanel = (WrapPanel)edit.FindName("InputPresetPanel");
            var outputPanel = (WrapPanel)edit.FindName("OutputPresetPanel");
            Check(inputPanel.Children.OfType<Button>().Select(b => (string)b.Content).SequenceEqual(new[] { "32K", "64K", "128K", "272,000", "300K", "600K", "1M" }), "输入限制预设按钮齐全");
            Check(outputPanel.Children.OfType<Button>().Select(b => (string)b.Content).SequenceEqual(new[] { "8K", "16K", "32K", "64K", "128K" }), "输出限制预设按钮齐全");
            ((Button)inputPanel.Children[3]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)outputPanel.Children[2]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(((TextBox)edit.FindName("InputLimitBox")).Text == "272,000", "点击输入预设填入输入限制（千位分隔显示）");
            Check(((TextBox)edit.FindName("OutputLimitBox")).Text == "32,000", "点击输出预设填入输出限制（千位分隔显示）");
            ((TextBox)edit.FindName("OutputLimitBox")).Text = "abc";
            Call(edit, "Save");
            Check(edit.Result is null, "限制输入非数字时拒绝保存");
            ((TextBox)edit.FindName("OutputLimitBox")).Text = "32,000";
            Call(edit, "Save");
            var result = edit.Result!;
            Check(result.Name == "kimi-k3" && result.Route == "ds" && !result.AutoMap && result.AutoVendor && result.Thinking && result.InputLimit == 272000 && result.OutputLimit == 32000
                  && result.ThinkingLevels.Contains("极致") && result.DefaultThinking == "高", "模型编辑保存得到完整配置（含自动供应商与输入 / 输出限制）");
            Check(result.MappingTypeText == "供应商/原名", "映射类型显示为供应商/原名");
            Check(result.Endpoint == $"http://127.0.0.1:{cfg.Port}/ds/v1", "模型编辑保存程序内映射地址");
            edit.Close();

            /* ---------------- 添加模型选中已有配置：直接载入并改为编辑 ---------------- */
            cfg.ModelConfigs[0].InputLimit = 128000;
            cfg.ModelConfigs[0].Thinking = true;
            var auto = new ModelEditWindow(null, name => cfg.ModelConfigs.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)));
            auto.Show(); Pump(auto);
            var autoNameHint = (TextBlock)auto.FindName("NameHint");
            Check(auto.Title == "添加模型" && autoNameHint.Visibility == Visibility.Collapsed, "添加模型初始为新增状态");
            ((ComboBox)auto.FindName("NameBox")).Text = "gpt-6-luna"; Pump(auto);
            var autoRoute = (ComboBox)auto.FindName("RouteBox");
            Check(auto.Title == "编辑模型", "选中已有配置的模型后窗口切换为编辑模型");
            Check(autoNameHint.Visibility == Visibility.Visible && autoNameHint.Text.Contains("已有配置") && autoNameHint.Text.Contains("保存将更新它"),
                "添加窗口提示已载入现有配置并保存即更新");
            Check(autoRoute.Items.Count == 1 && autoRoute.SelectedIndex == 0, "载入已有配置时上游按模型库对应自动选中");
            Check(((TextBox)auto.FindName("InputLimitBox")).Text == "128,000" && ((CheckBox)auto.FindName("ThinkingBox")).IsChecked == true
                  && ((ToggleButton)auto.FindName("AutoMapSwitch")).IsChecked == true, "载入已有配置的限制、能力与自动映射开关");
            ((TextBox)auto.FindName("InputLimitBox")).Text = "64,000";
            Call(auto, "Save");
            Check(auto.Result is { Name: "gpt-6-luna", InputLimit: 64000, AutoMap: true } && auto.Result.Route == "openai",
                "已有配置载入后保存不再报重名并保留修改");
            auto.Close();
            cfg.ModelConfigs[0].InputLimit = null;
            cfg.ModelConfigs[0].Thinking = false;

            /* ---------------- 模型配置窗口：草稿 + 右下角保存才生效 ---------------- */
            var configs = new ModelConfigsWindow(); configs.Show(); Pump(configs);
            var configDraft = Field<System.Collections.ObjectModel.ObservableCollection<ModelConfig>>(configs, "_draft");
            Check(configs.FindName("ConfigItems") is ItemsControl ci && ReferenceEquals(ci.ItemsSource, configDraft), "模型配置窗口绑定草稿列表");
            Check(configDraft.Count == 1 && !ReferenceEquals(configDraft[0], cfg.ModelConfigs[0]), "模型配置草稿是配置副本（不直接改配置）");
            var header = (Grid)configs.FindName("ConfigHeader");
            var headerTexts = Desc<TextBlock>(header).Select(t => t.Text).ToArray();
            Check(headerTexts.SequenceEqual(new[] { "模型名称", "上游", "接口地址", "映射类型", "能力", "输入", "输出", "操作" }), "模型配置列表表头齐全（模型名称/上游/接口地址/映射类型/能力/输入/输出/操作）");
            var colThumbs = Desc<Thumb>(header).OrderBy(Grid.GetColumn).ToArray();
            Check(colThumbs.Length == 7, "模型配置列表七列均提供拖动控件");
            var widthBefore = header.ColumnDefinitions[2].Width.Value;
            colThumbs[2].RaiseEvent(new DragDeltaEventArgs(40, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            Check(Math.Abs(header.ColumnDefinitions[2].Width.Value - widthBefore - 40) < 0.01, "拖动模型配置列宽");
            colThumbs[2].RaiseEvent(new DragCompletedEventArgs(40, 0, false) { RoutedEvent = Thumb.DragCompletedEvent });
            var savedWidths = ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!.ModelConfigColumnWidths;
            Check(savedWidths.Length == 7 && Math.Abs(savedWidths[2] - header.ColumnDefinitions[2].Width.Value) < 0.01, "拖动完成保存模型配置列宽");
            var footerButtons = Desc<Button>(configs).Where(b => b.Content is string).Select(b => (string)b.Content).ToArray();
            Check(footerButtons.Contains("保存") && footerButtons.Contains("取消"), "模型配置窗口右下角有取消 / 保存按钮");
            var noneConfig = new ModelConfig { Name = "plain-model", Route = "ds" };
            Check(noneConfig.MappingTypeText == "无映射" && noneConfig.InputLimitText == "以上游设置为准" && noneConfig.OutputLimitText == "以上游设置为准",
                "未启用映射显示无映射，输入输出为空显示以上游设置为准");
            Check(noneConfig.CapabilityText == "工具", "能力列不再混入输入输出限制");
            // 删除只改草稿：未点保存前配置与自动映射都不变
            Call(configs, "OnRemove", new Button { DataContext = configDraft[0] }, new RoutedEventArgs());
            Check(configDraft.Count == 0 && cfg.ModelConfigs.Count == 1 && cfg.ModelMap.Any(m => m.Alias == "openai-gpt-6-luna"),
                "删除配置先落在草稿，未保存前不改配置与自动映射");
            configs.Close(); Pump(configs);
            Check(cfg.ModelConfigs.Count == 1 && cfg.ModelMap.Any(m => m.Alias == "openai-gpt-6-luna"), "直接关闭模型配置窗口不保存删除");

            // 端到端：点「添加模型」→ 编辑窗口填写并保存 → 只加入草稿，未点保存不写入配置
            var configs2 = new ModelConfigsWindow(); configs2.Show(); Pump(configs2);
            var configDraft2 = Field<System.Collections.ObjectModel.ObservableCollection<ModelConfig>>(configs2, "_draft");
            var addButton = Desc<Button>(configs2).First(b => (b.Content as string) == "添加模型");
            configs2.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dlg = Application.Current.Windows.OfType<ModelEditWindow>().FirstOrDefault(w => w.IsVisible);
                if (dlg is null) return;
                ((ComboBox)dlg.FindName("NameBox")).Text = "kimi-k3";
                ((ComboBox)dlg.FindName("RouteBox")).SelectedIndex = 1;
                ((ToggleButton)dlg.FindName("AutoMapSwitch")).IsChecked = true;
                ((ToggleButton)dlg.FindName("AutoVendorSwitch")).IsChecked = true;
                Call(dlg, "Save");
            }));
            addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(configs2);
            Check(configDraft2.Count == 2 && configDraft2.Any(c => c.Name == "kimi-k3" && c.AutoVendor), "添加模型先加入草稿列表");
            Check(Desc<TextBlock>(configs2).Any(t => t.IsVisible && t.Text == "kimi-k3"), "草稿新模型立即显示在列表");
            Check(cfg.ModelConfigs.Count == 1 && !cfg.ModelMap.Any(m => m.Alias == "kimi-k3"), "未点保存前添加模型不写入配置与自动映射");
            Check(!ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!.ModelConfigs.Any(c => c.Name == "kimi-k3"), "未点保存前不落盘");

            // 端到端：点「添加模型」选中已有配置的模型 → 自动改为编辑 → 只更新草稿，不重复新增
            configs2.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dlg = Application.Current.Windows.OfType<ModelEditWindow>().FirstOrDefault(w => w.IsVisible);
                if (dlg is null) return;
                ((ComboBox)dlg.FindName("NameBox")).Text = "kimi-k3";
                ((TextBox)dlg.FindName("OutputLimitBox")).Text = "8,000";
                Call(dlg, "Save");
            }));
            addButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump(configs2);
            Check(configDraft2.Count == 2 && configDraft2.Any(c => c.Name == "kimi-k3" && c.OutputLimit == 8000 && c.AutoVendor),
                "添加窗口选中已有配置的模型只更新草稿，不重复新增");
            Check(cfg.ModelConfigs.Count == 1, "更新草稿前不写入配置");

            // 端到端：点行内编辑 → 编辑窗口保存 → 只更新草稿
            var draftKimi = configDraft2.First(c => c.Name == "kimi-k3");
            configs2.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                var dlg = Application.Current.Windows.OfType<ModelEditWindow>().FirstOrDefault(w => w.IsVisible);
                if (dlg is null) return;
                ((TextBox)dlg.FindName("InputLimitBox")).Text = "128,000";
                Call(dlg, "Save");
            }));
            Call(configs2, "OnEdit", new Button { DataContext = draftKimi }, new RoutedEventArgs());
            Pump(configs2);
            Check(configDraft2.Any(c => c.Name == "kimi-k3" && c.InputLimit == 128000) && cfg.ModelConfigs.Count == 1 && cfg.ModelConfigs[0].InputLimit is null,
                "编辑模型只改草稿，未保存前不写入配置");

            // 删除草稿行同样只改草稿
            var draftTemp = new ModelConfig { Name = "temp-model", Route = "ds" };
            configDraft2.Add(draftTemp); Pump(configs2);
            Call(configs2, "OnRemove", new Button { DataContext = draftTemp }, new RoutedEventArgs());
            Check(configDraft2.Count == 2 && !configDraft2.Contains(draftTemp), "删除草稿行只从草稿移除");

            // 点右下角「保存」才写回配置、生成自动映射并落盘
            Call(configs2, "OnSave", configs2, new RoutedEventArgs());
            Pump(configs2);
            Check(cfg.ModelConfigs.Count == 2 && cfg.ModelConfigs.Any(c => c.Name == "kimi-k3" && c.AutoVendor && c.InputLimit == 128000 && c.OutputLimit == 8000),
                "点保存后草稿写入配置（含新增与修改）");
            Check(cfg.ModelMap.Any(m => m.Alias == "kimi-k3" && m.Target == "DeepSeek/kimi-k3"), "点保存后自动供应商生成「原名 → 上游名称/原名」映射");
            Check(cfg.ModelMap.Any(m => m.Alias == "openai-gpt-6-luna"), "原有自动映射保留");
            var savedConfigs = ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!;
            Check(savedConfigs.ModelConfigs.Count == 2 && savedConfigs.ModelConfigs.Any(c => c.Name == "kimi-k3" && c.InputLimit == 128000), "点保存后立即落盘");

            // 删除配置：草稿移除后点保存才同步移除自动映射
            var configs3 = new ModelConfigsWindow(); configs3.Show(); Pump(configs3);
            var configDraft3 = Field<System.Collections.ObjectModel.ObservableCollection<ModelConfig>>(configs3, "_draft");
            Call(configs3, "OnRemove", new Button { DataContext = configDraft3.First(c => c.Name == "kimi-k3") }, new RoutedEventArgs());
            Check(cfg.ModelConfigs.Count == 2 && cfg.ModelMap.Any(m => m.Alias == "kimi-k3"), "删除配置未保存前配置与自动映射不变");
            Call(configs3, "OnSave", configs3, new RoutedEventArgs());
            Pump(configs3);
            Check(cfg.ModelConfigs.Count == 1 && !cfg.ModelConfigs.Any(c => c.Name == "kimi-k3"), "保存后配置被删除");
            Check(!cfg.ModelMap.Any(m => m.Alias == "kimi-k3") && cfg.ModelMap.Any(m => m.Alias == "openai-gpt-6-luna"), "删除配置保存后同时移除自动生成的映射");
            Check(ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!.ModelConfigs.Count == 1, "删除配置保存后立即落盘");
            configs3.Close(); Pump(configs3);

            // 补回 kimi-k3（自动供应商），供后续往返检查使用
            var configs4 = new ModelConfigsWindow(); configs4.Show(); Pump(configs4);
            var configDraft4 = Field<System.Collections.ObjectModel.ObservableCollection<ModelConfig>>(configs4, "_draft");
            configDraft4.Add(new ModelConfig { Name = "kimi-k3", Route = "ds", Endpoint = $"http://127.0.0.1:{cfg.Port}/ds/v1", AutoMap = true, AutoVendor = true });
            Call(configs4, "OnSave", configs4, new RoutedEventArgs());
            Pump(configs4);
            Check(cfg.ModelConfigs.Count == 2 && cfg.ModelConfigs[1].AutoVendor && cfg.ModelMap.Any(m => m.Alias == "kimi-k3" && m.Target == "DeepSeek/kimi-k3"),
                "保存带自动供应商的配置生成「原名 → 上游名称/原名」映射");
            configs4.Close(); Pump(configs4);

            // 工具窗口位置大小记忆：模型配置窗口不再每次回到固定默认宽度
            var work = SystemParameters.WorkArea;
            var targetWidth = Math.Max(1000, Math.Min(1150, work.Width));
            var targetHeight = Math.Max(440, Math.Min(560, work.Height));
            var boundsWindow = new ModelConfigsWindow(); boundsWindow.Show(); Pump(boundsWindow);
            boundsWindow.Width = targetWidth;
            boundsWindow.Height = targetHeight;
            Pump(boundsWindow);
            boundsWindow.Close(); Pump(boundsWindow);
            var savedBounds = ConfigStore.FromJson(File.ReadAllText(ConfigStore.Path))!;
            Check(savedBounds.WindowBounds.TryGetValue("ModelConfigsWindow", out var bounds) && bounds.Length == 4 &&
                  Math.Abs(bounds[2] - targetWidth) < 1.5 && Math.Abs(bounds[3] - targetHeight) < 1.5,
                "关闭模型配置窗口保存位置与大小");
            var boundsReopen = new ModelConfigsWindow(); boundsReopen.Show(); Pump(boundsReopen);
            Check(Math.Abs(boundsReopen.Width - targetWidth) < 1.5 && Math.Abs(boundsReopen.Height - targetHeight) < 1.5,
                "重新打开模型配置窗口沿用上次的宽高（不再固定默认宽度）");
            boundsReopen.Close(); Pump(boundsReopen);
            var legacyWindow = ConfigStore.FromJson("{\"MappingWindowBounds\":[100,120,700,480]}")!;
            Check(legacyWindow.WindowBounds.TryGetValue("MappingWindow", out var migrated) && migrated.SequenceEqual(new double[] { 100, 120, 700, 480 }),
                "旧配置的映射窗口位置迁移到统一记录");
            var boundsRoundTrip = ConfigStore.FromJson(ConfigStore.ToJson(cfg))!;
            Check(boundsRoundTrip.WindowBounds.TryGetValue("ModelConfigsWindow", out var roundTrip) && roundTrip.Length == 4,
                "工具窗口位置大小可序列化往返");

            /* ---------------- 模型配置 JSON 往返 ---------------- */
            cfg.ModelConfigs[0].InputLimit = 128000;
            cfg.ModelConfigs[0].OutputLimit = 16000;
            var json = ConfigStore.ToJson(cfg);
            var loaded = ConfigStore.FromJson(json)!;
            Check(loaded.ModelConfigs.Count == 2 && loaded.ModelConfigs[0].Name == "gpt-6-luna" && loaded.ModelConfigs[1].AutoVendor, "模型配置可序列化往返");
            Check(loaded.ModelConfigs[0].ThinkingLevels is { Length: > 0 } && loaded.ModelConfigs[0].InputLimit == 128000 && loaded.ModelConfigs[0].OutputLimit == 16000,
                "模型配置能力与输入 / 输出限制往返保留");
            var legacy = ConfigStore.FromJson("{\"ModelConfigs\":[{\"Name\":\"m\",\"Route\":\"r\",\"ContextLimit\":272000}]}")!;
            Check(legacy.ModelConfigs.Count == 1 && legacy.ModelConfigs[0].InputLimit == 272000 && legacy.ModelConfigs[0].OutputLimit is null,
                "旧配置的上下文限制迁移为输入限制");
            var oldConfig = ConfigStore.FromJson("{\"Port\":8787}")!;
            Check(oldConfig.ModelConfigs.Count == 0, "旧配置缺少模型配置时默认为空集合");

            app.Shutdown();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
