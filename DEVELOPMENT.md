# DEVELOPMENT

面向开发者：环境、编译、结构、坑。

## 环境

- .NET 10 SDK（主程序 `net10.0-windows`，win-x64）
- 安装器是 `net48` WinForms，引用程序集由 NuGet 包 `Microsoft.NETFramework.ReferenceAssemblies` 自动提供，不需要装 .NET Framework 4.8 Developer Pack
- Python 3（只为本目录下的工具脚本）

## 编译

### 脚本

```bash
python tools/build.py                # 构建并更新 artifacts/，不改发布区
python tools/build.py --apply        # 构建后同步发布区（含 --prune）
python tools/build.py --apply --clean --no-installer   # 可选参数
```

流程先运行源码扫黑，再发布主程序、打包 `src/installer/payload.zip`、构建安装器。打包排除运行数据，并检查压缩包只含 `OAIRouter.exe`；`--no-installer` 跳过安装器构建及其复制。`--clean` 会先删除主程序和安装器的 `bin/obj`。

默认构建会写入编译目录、payload 和项目根 `artifacts/`，不是预演。`artifacts/` 只更新本次产物，不删除其余文件；被占用文件会跳过并提示。只有 `sync_to_code.py` 默认预演；`build.py --apply` 构建后调用它并带 `--prune`。

### 手工分步

```bash
dotnet publish src/app -c Release -r win-x64 --self-contained true /p:PublishSingleFile=true
# 再按 tools/build.py 里的 make_payload() 打包 payload.zip（排除 config.json 等运行时文件）
dotnet build src/installer -c Release
```

日常构建一律走 `build.py`，手工分步只在排查问题时用。

### 版本号

`src/version.props` 是唯一来源：主程序和安装器都 `<Import>` 它，安装器文件名 `OAIRouter-$(Version)-setup.exe` 自动跟版本走，程序内显示的版本从程序集 `InformationalVersion` 读。改版本只改这一处。

## 改动范围

- **加一个配置项**：`Config.cs` 加字段与默认值 → 在使用处读取 → 导入窗口的设置勾选列表与导入逻辑同步补上（共四处，漏一处导入导出就对不上）。
- **加一个菜单项**：`AppMenu.cs` 的菜单数据与图标 → `MainWindow.xaml.cs` 的 command 分发。快捷键在 `MainWindow` 的 `PreviewKeyDown`。
- **加一种转发模式**：`ProxyService.cs` 的模式分派与端点识别 → `Translator.cs` 的翻译实现 → 上游配置与映射行的模式下拉数据源。原生端点和翻译端点走不同分支，统计口径以「生成请求」为准。
- **改用量解析**：`ProxyService` 的 `TokenCount` / `ReadUsage` / `UsageSniffer` 与 `Translator.MapUsage` 必须同时改；缓存读、写要夹取到输入 token，SSE 只认完整帧，未报告与未知用量通过 `UsageRecord.HasUsage` 区分。不要让统计解析影响字节级转发。
- **改上游认证或余额查询**：同时检查 `UpstreamSettingsWindow.cs`、`SecretProtection.cs`、`ProxyService.CopyAuth` 和 `PriceSyncWindow`；凭据迁移、地址校验及同源限制须一并验证。
- **改会话统计或导出**：检查 `ProxyService` 的入站标识提取与 WorkBuddy 进程内 HMAC、`KimiCodeIdentity` 的会话键和用户输入摘要、`UsageStats` 的父子关联和冲突处理与 `usage-repairs.json`、`LegacyUsageEvidence` 的只读历史推断，以及 `MainWindow` 的时间、模型筛选、展开状态持久化和 CSV 导出。验证缺失、冲突、跨进程、跨窗口候选与旧数据场景；请求标识不是已证实的用户轮次。
- **改统计文件或修复数据**：`UsageFiles.cs` 管新建、切换、上一个文件、`usage-selection.json` 与每文件修复路径（默认 `usage-repairs.json`，新建统计文件为同名 `.repairs.json`）；改运行数据清单时同步更新 `tools/build.py` 的 `SKIP_NAMES` / `SKIP_DIRS`、`tools/sync_to_code.py` 的 `SKIP_PARTS` 与安装器 `Program.IsKeptData` 的卸载保留列表。回归需覆盖选择持久化、上一个文件、只清空当前文件、链接拒绝与状态文件写入失败。
- **改 Kimi Code 轮次补全**：`KimiCodeWireEvidence` 只读解析 `~/.kimi-code/sessions`（可用 `KIMI_CODE_HOME` 覆盖）下的 `agents/main/wire.jsonl`，按会话、模型、Token 与时间唯一匹配补齐缺失的轮次摘要；不修改源文件，原始标识只保留摘要。验证唯一匹配、重复证据、后台轮次与模型不符时保持未识别。
- **增加程序目录里的运行数据**：除了 `ConfigStore` 与清理逻辑，还要检查 `tools/build.py` 的 `SKIP_NAMES`，避免本地生成的文件被打进 payload；同时确认它是否随配置导出或「重置程序数据」一起处理。
- **改模型配置、模型库上游勾选或模型映射别名**：`ModelConfig.cs`（`ModelConfig`、`ModelLibrary`、`ModelConfigRules`）→ `ModelConfigsWindow`（草稿 `_draft` + `OnSave` 才写回并重建自动映射）→ `ModelEditWindow`（选模型按 `ModelLibrary.RoutesFor` 自动对应上游、`EndpointFor` 生成程序内映射地址）→ `ModelsWindow`（`ModelRoutes` 随模型库草稿保存）→ `MappingTableView.BuildAliasChoices`（「自定义」+ 上游分组，按配置顺序而非名称排序）。`Config.cs` 的 `ModelRoutes` / `ModelConfigs` 与配置导入、重置、导出同步处理；回归看 `ConfigWindowsRegression`、`MappingRegression`。
- **加一个工具窗口**：构造末尾调用 `ToolWindow.Attach(this)` 即获得统一标题栏、位置大小记忆与 Esc 关闭；采用「草稿 + 保存」的窗口参照 `ModelsWindow` / `ModelConfigsWindow` 的底部「取消 / 保存」行，工具栏操作只改 `_draft`，`OnSave` 才写回配置并 `ConfigStore.Save`。
- **改配色**：语义色固定在 `Accent.cs`（错误红 / 警告橙黄），强调色由 `app.ico` 主色 HSL 分桶派生，换图标整套界面跟着换——别把具体色值写死在别处。

## 图标与配色

图标唯一来源是品牌管线（brand 仓库的 `export/OAIRouter/OAIRouter.ico`，矢量源在 `svg/OAIRouter.svg`）。改完设计：

```bash
python tools/sync_icon.py    # 把品牌目录的 ico 拷进项目
```

注意：`sync_icon.py` 目前把图标拷到**项目根**的 `app.ico`，而 csproj 引用的是 `src/app/app.ico` 与 `src/installer/app.ico`（见下面的坑）。拷完需要手动放到这两个位置，改完图标要重新构建，exe 里的资源才会更新。

## 代码结构

```
src/
  version.props     版本与作者信息（唯一来源）
  app/              主程序（WPF + Kestrel，net10.0-windows，自包含单文件）
    ProxyService.cs   核心代理：前缀路由、三种模式、原生 /responses、SSE 流转发、生成请求计数与用量嗅探
    Translator.cs     Chat Completions <-> Responses 请求/响应/SSE 翻译与用量字段映射
    MainWindow.*      主界面（服务、统计、路由、映射、日志五块，分隔条可拖动并记住布局）+ 修复数据弹窗
    MappingTableView.*  模型映射表共用控件（别名预设下拉、双击编辑、列宽）；MappingWindow.* 为独立映射窗口
    ModelConfig.cs    模型配置数据模型、模型库上游对应（ModelLibrary）与自动映射规则（ModelConfigRules）
    ModelConfigsWindow.*  模型配置窗口（草稿 + 右下角保存，保存时同步自动映射）
    ModelEditWindow.* 模型创建 / 编辑窗口（选模型后自动对应上游、程序内映射地址、思考强度与输入输出限制）
    PriceEditWindow.* 价格规则编辑窗口（与模型编辑共用同一套表单版式）
    NumberText.cs     千位分隔展示与数字解析
    AppMenu.cs        菜单数据；Icons.cs 从 Public Assets/icons/Unified 取统一图标路径
    KimiCodeIdentity.cs  读取 Kimi Code OpenAI 协议的会话键与用户输入标识
    KimiCodeWireEvidence.cs  只读解析 Kimi Code 本地会话记录，为缺失轮次标识的请求补全摘要
    Config.cs         配置模型与存取（config.json、启动备份 10 份、种子数据）
    UsageStats.cs     用量记录、会话分组、用量状态、CSV 导出与计价引擎
    UsageFiles.cs     统计文件：新建、切换、上一个文件、usage-selection.json 与每文件修复路径
    LegacyUsageEvidence.cs  从已有诊断记录只读补充历史关联证据与修复候选
    WorkBuddyLogEvidence.cs  客户端日志解析器，仅用于独立测试，运行界面不读取客户端日志
    UpstreamSettingsWindow.cs  上游、余额与密钥配置
    SecretProtection.cs  Windows DPAPI 凭据加密与解密
    PricingWindow.*   价格表展示（只读、千位分隔，草稿 + 保存）
    PriceSyncWindow.* 价格同步（new-api / LiteLLM / 自定义 JSON）
    ModelsWindow.*    模型库管理（本地增删、从用量导入、恢复默认、为模型勾选上游，草稿 + 保存）
    ImportWindow.*    配置导入（五类勾选）
    Accent.cs         强调色：从 app.ico 主色派生
    Brand.cs          品牌常量：名称、标语、作者、邮箱、版本
    Autostart.cs      开机自启（HKCU Run 键，"exe" --tray）
    LogStore.cs       日志（内存列表 + logs\app.log，2 MB 轮转，特定 sk- 格式脱敏）
    UpstreamError.cs  上游英文报错离线翻译成中文（15 条正则）
    TrayMenu.cs       自绘托盘右键菜单
    Toast / ErrorDialog / AboutDialog   自绘通知 / 错误框 / 关于；确认交互见 Ui/
    Ui/               DialogWindow / DialogShell / DialogMetrics（统一表单对话框）、ToolWindow（工具窗口：标题栏、位置大小记忆、Esc）、ActivationGuard（切回前台保持编辑窗口）、ScrollMetrics
    WindowChrome.cs   DWM 标题栏定制（圆角、边框与标题栏颜色）
  installer/        安装 / 卸载向导（WinForms，net48）
    WizardShell.cs    向导外壳（页面切换、按钮布局）
    InstallForm.cs    安装流程各页（模式 / 位置 / 任务 / 占用 / 完成）
    UninstallForm.cs  卸载各页（确认 / 正在运行 / 残留）
    Program.cs        payload 解包、快捷方式、注册表（卸载项固定写 64 位视图）
    Controls.cs       自绘控件
    MsgDialog.cs      自绘对话框（Info / Ask）
    Theme.cs          安装器配色
tools/
  build.py          构建入口（publish -> payload.zip -> 安装器 -> artifacts）
  sync_to_code.py   编辑区 -> 发布区单向同步（按哈希，默认预演）
  sync_icon.py      品牌图标搬运
  shot_installer.py 安装器逐页截图（不点「安装」，截图写入输出目录）
tests/
  ConfigWindowsRegression  模型库 / 价格设置 / 模型配置 / 模型编辑窗口（草稿与保存、上游自动对应、自动映射、工具窗口位置记忆）
  MappingRegression        模型映射表（别名预设分组、编辑与保存）
  LayoutRegression         主界面布局与分隔条
  GuiIsolation / StatisticsRegression / ClientDiagnostics / UpstreamIntegration  其余回归
```

回归测试（均以 STA 线程创建真实 WPF 窗口并泵消息，断言失败返回非零退出码）：

```bash
for t in ConfigWindowsRegression MappingRegression LayoutRegression GuiIsolation StatisticsRegression ClientDiagnostics UpstreamIntegration; do
  dotnet run --project tests/$t -c Release
done
python tools/no_system_popup.py   # 源码扫黑：禁用系统弹窗 API
```

## 界面怎么验证

### 图标渲染自检

逐个运行当前程序图标表中的键，经真实 WPF `Icons.Get` 和 `RenderTargetBitmap` 离屏渲染，断言每个图标都有非透明墨迹；未知键会关闭兜底路径，避免 `arrow-right` 掩盖拼写错误。路径解析不抛异常但渲染为空白时也会失败，并返回非零退出码。

```bash
dotnet run --project src/app -c Release -- --test-icons
```

`--render <目录>` 也会先执行同一图标断言，再输出关于、导入、错误窗口截图。图标自检失败会返回退出码 1。

主窗口核心链路仍需单独验证：启动服务 → 客户端发一条流式请求 → 看概览与用量 → 停止服务。

改过统计或界面后还要手工过一遍：在「模型映射」点「打开映射表」编辑一行，确认主页面同步变化；在「数据 → 修复数据」看预览计数，应用后再撤销，确认明细与 CSV 都跟着变；在「数据 → 新建统计文件」建一份新统计文件，记录用量后经「切回上一个统计文件」与用量页「统计文件」下拉来回切换，确认两份统计和修复数据独立、重启沿用选择且重置只清空当前文件；切换分组、时间范围和模型筛选后重启程序，确认上次选择被恢复；导出 CSV 检查「用量状态」列和未知用量的空值。可选时间范围对全部分组生效，时间桶只出现在时间分组。Kimi Code 的逐轮统计与本地记录补全可用隔离统计副本和 `KIMI_CODE_HOME` 指向的合成会话目录验证。改过模型配置 / 模型库 / 模型映射时：在模型库勾选上游并保存，再到模型配置选同一模型确认自动对应上游；在模型配置添加、编辑、删除后先取消确认配置未变，再保存确认写入并生成或移除自动映射；在模型映射双击别名确认「自定义」与上游分组顺序。

安装器界面用离屏截图确认：

```bash
python tools/shot_installer.py artifacts/OAIRouter-<版本>-setup.exe <输出目录> <标签>
```

逐页点「下一步」抓 6 页截图，不点「安装」；截图会写入指定输出目录。

## 坑

- **安装器是 32 位进程，写注册表必须显式指定 64 位视图**：AnyCPU + Prefer32Bit 下 `RegistryView.Default` 会落到 `WOW6432Node`，64 位「设置 → 应用」读不到，卸载项等于没写。写入统一用 64 位视图；读取时 64 / 32 位两个视图都看（`Program.OpenUninstallKey`）。
- **WinForms 的 TextBox 只认 CRLF**：内嵌的 LICENSE 若是 LF 行尾，许可页会整篇挤成一段。展示前统一 `ToCrlf()`（`Program.cs`）。
- **配置与数据全在 exe 所在目录**：`config.json`、`usage.jsonl`、`logs`、`backups` 都跟着程序走，绿色好备份，但「为所有用户」装进 Program Files 后普通权限写不进去。打包时 `build.py` 按文件名黑名单排除这三类运行时文件，别把开发机数据带进 payload。
- **凭据与数据迁移**：上游配置的密钥使用当前 Windows 用户的 DPAPI 保护；配置文件在其他账户或设备可能无法解密，编辑时须明确确认替换。实验性诊断默认关闭，独立写入 `logs/diagnostics.log`；日志和导出文件分享前仍需检查。
- **模型名匹配区分大小写，路由前缀不区分**：映射表 `Alias` 精确比对，路由前缀忽略大小写。两处口径不一致是刻意的（前缀是地址的一部分），写文档和排查问题时别混。
- **流式转发不能设整体超时**：SSE 可能持续几分钟，`HttpClient.Timeout` 必须无限，只靠 20 秒连接超时 + 5 分钟连接池兜底。改动 `ProxyService` 时别顺手加回超时。
- **单实例 Mutex 名按安装目录散列**：`OAIRouter.<目录MD5前8位>.mutex`，不同程序目录的实例互不冲突，可以同时各跑一个。再次启动通过 `EventWaitHandle` 唤醒已有实例，不是开新窗口。
- **`sync_icon.py` 拷贝目标与 csproj 引用不一致**：脚本把图标拷到项目根，csproj 引用的是 `src/app/app.ico` 与 `src/installer/app.ico`，拷完要手动挪。
- **统计文件路径受管**：只接受 `usage.jsonl` 与 `usage-files/usage-<日期>-<时间>-<12位十六进制>.jsonl`，统计目录、状态文件与修复文件都拒绝重解析点（符号链接 / 联接）。`usage-selection.json` 记录活动文件与上一个文件，写入走同目录临时文件替换；每份统计文件的修复记录跟随该文件（新建文件为同名 `.repairs.json`），不要再假设修复路径只有根目录的 `usage-repairs.json`。新增运行时文件或目录时，同时更新 `build.py` 的 `SKIP_NAMES` / `SKIP_DIRS`、`sync_to_code.py` 的 `SKIP_PARTS` 和安装器卸载保留列表。
- **发布构建要关闭源码修订号**：仓库有提交后 `dotnet publish` 默认把 `+<HEAD sha>` 写进 InformationalVersion / ProductVersion；发版时用 `IncludeSourceRevisionInInformationalVersion=false python tools/build.py`，保持与历史安装包一致的纯版本号。
- **工具窗口位置记忆按窗口类名存**：`ToolWindow` 以 `Window.GetType().Name` 作 `AppConfig.WindowBounds` 的键，改类名会让旧记录失效；旧配置的 `MappingWindowBounds` 在 `ConfigStore.FromJson` 里迁移为 `WindowBounds["MappingWindow"]`。
- **模态编辑窗口要正确返回保存结果**：`ModelEditWindow.Save` 只在 `ComponentDispatcher.IsThreadModal` 为真时设置 `DialogResult`，调用方按 `dialog.Result is null` 判断而非依赖 `ShowDialog() == true`，否则非模态路径会丢掉保存结果（1.0.7 前「点保存没生效」就出在这里）。
- **模型配置与模型库勾选上游目前只做配置与自动映射**：`ProxyService` 不读取 `ModelConfigs` 与 `ModelRoutes`，文档和测试里不要写成会改变转发；实际生效的是自动生成到 `ModelMap` 的模型映射条目。

## 同步到发布区

编辑区改代码与文档，发布区是另一个目录下的 git 仓库，两侧靠脚本单向同步：

```bash
python tools/sync_to_code.py            # 预演：只打印计划
python tools/sync_to_code.py --apply    # 真正写入
python tools/sync_to_code.py --apply --prune   # 源里删了的文件，发布区也删
```

- 白名单硬编码在脚本顶部（`SOURCE_FILES` / `SOURCE_DIRS`）：新增根目录 md 或新目录**必须加进列表**，否则永远同步不过去且不报错。加完先跑一次预演确认出现在计划里。
- 发布区文件在两次同步之间被外部改过（哈希对不上）→ 报冲突并跳过。先比较发布区，有用户手改时先将改动合入编辑区；确认没有需要保留的改动后才考虑 `--force`。脚本不留备份目录，覆盖前应自行确认可恢复。
- `--with-build` 可把编译产物（主程序 exe、runtimes、安装包）平铺同步到发布区根，日常发布建议产物只走 GitHub Releases、不进仓库。
