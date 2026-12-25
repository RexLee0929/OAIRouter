using System.Collections.ObjectModel;
using System.Windows;
using OAIRouter.Ui;

namespace OAIRouter;

/// <summary>
/// 模型映射独立窗口：编辑草稿副本，点「保存」才写回配置；取消 / Esc / 关闭窗口都丢弃修改。
/// 表格与主界面共用 <see cref="MappingTableView"/>，交互与列宽保持同一套。
/// </summary>
public partial class MappingWindow : Window
{
    private readonly AppConfig _cfg = App.Config;
    private readonly ObservableCollection<ModelMapping> _draft = new();
    private bool _asc = true;

    public MappingWindow()
    {
        InitializeComponent();

        foreach (var map in _cfg.ModelMap)
            _draft.Add(new ModelMapping { Alias = map.Alias, Target = map.Target, Mode = map.Mode });

        View.SetItems(_draft);
        ToolWindow.Attach(this);
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        if (View.AddMap() is null) StatusText.Text = "先把正在编辑的那一行填完或点对勾结束";
        else StatusText.Text = "";
    }

    private void OnSort(object sender, RoutedEventArgs e)
    {
        View.Sort(_asc);
        SortBtn.Content = _asc ? "别名 ↑" : "别名 ↓";
        _asc = !_asc;
        StatusText.Text = $"已按别名排序（{_draft.Count} 条）";
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        View.EndAllEdits();
        _cfg.ModelMap.Clear();
        foreach (var map in _draft)
            _cfg.ModelMap.Add(new ModelMapping { Alias = map.Alias, Target = map.Target, Mode = map.Mode });
        ConfigStore.Save(_cfg);
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();
}
