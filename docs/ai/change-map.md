# 改动导航（docs/ai/change-map.md）

> 目的：收到需求时先查本表，按命中行只读 1–3 个目标文件即可动手，**不要把整个仓库读一遍**。
> 字段查 [../spec-fields.md](../spec-fields.md)，报错查 [../errors.md](../errors.md)，硬约束见 [../ARCHITECTURE.md](../ARCHITECTURE.md) §4。
> 三类验证：`dp lint`（manifest）、`SpecCheck`（契约一致性，`--write` 重生成生成物）、`bash ../environments/build.sh Debug`（代码）。目视效果由用户验收，助手不自行截屏。

## 1. 需求类型 → 落点

| 需求 | 必改 / 落点 | 联动同步 | 验证 |
| ---- | ---- | ---- | ---- |
| 新建/修改纯声明插件 | `publish/widget-v3/<name>/manifest.json` 或新目录 `<dir>/manifest.json` | 无（`minCoreAbi: 4`、`entry: ""`） | `dp lint <dir>`；`dp pack` |
| 改官方插件行为（`module` 载体） | `src/DesktopPallet.Providers.<Name>/<Name>Provider.cs`（声明改动仍在 `publish/widget-v3/<name>/manifest.json`）；返回帧/交互字段见 [provider-contract.md](provider-contract.md) §6 | 新增模块要在 `src/DesktopPallet.ProviderHost/ModuleRegistry.cs` 加一行注册（模块 id = manifest `id`） | `build.sh`；`provider-host --version` 看模块数 |
| 写/改 `native` provider（自带 `provider.exe`） | 先读 [provider-contract.md](provider-contract.md)：启动参数、帧格式、4 个 op 与字段、`frameData` 帧模型、Python 骨架、排障；样例 `src/DesktopPallet.Providers.SampleNative/Program.cs` | manifest `"provider": {"kind":"native","file":"provider.exe"}`；`DP603` 校验包内相对路径 | `dp lint <dir>`；`build.sh`（若在解决方案内）；部署后用户目视 |
| 新增/修改帧字段（画面能力） | 模型 `Core/Widgets/WidgetModels.cs`（`WidgetFrame`/`WidgetFrameItem`/`WidgetFrameElement`）→ 校验 `Core/Widgets/WidgetSpecLinter.cs`（DP2xx）→ 引擎默认克隆 `ProviderSdk/Shared/DeclarativeFrameEngine.cs` | `docs/schema/widget-manifest.schema.json` 对应 `$defs`；`docs/plugin-spec-v1.md` §4；`SpecCheck --write` | `SpecCheck`；`dp lint publish/widget-v3/*`；`build.sh` |
| 帧字段需要新绘制语义 | 先确认能否用既有 `WidgetFrameElement`（`Core/Widgets/WidgetModels.cs`）表达；不能才改 `Host/Rendering/WidgetSceneBuilder.cs` + `WidgetRenderer.cs`/`WidgetRenderer.Controls.cs` | DisplayList 命中/绘制/坐标同源（`Rendering/DisplayList.cs`） | `build.sh` + 用户目视 |
| 新增设置字段类型 | `Core/Widgets/WidgetSettingsSpec.cs`（模型）→ `LintIssue.cs`（`SettingTypes`）→ `WidgetSpecLinter.cs`（DP3xx）→ `DeclarativeFrameEngine.BuildSettingsFrame()`（表单出帧） | schema enum、spec、`SpecCheck --write`；注意 `settings.fields[].default` 一律字符串 | `SpecCheck`；`build.sh` |
| 新增数据源（`items.source`） | `LintIssue.cs`（`ItemSources`）→ `WidgetSpecLinter.cs`（DP217 等）→ `DeclarativeFrameEngine.cs` → 提供数据的 provider | 官方模块加注册（`ModuleRegistry.cs`）；schema enum；spec | 同上 |
| 改托盘外框/配色/字号/圆角 | `Host/Rendering/Fluent2.cs`（常量与色板）、`TrayChrome.cs`（外框与按钮布局）、`WidgetSceneBuilder.cs`（场景→DisplayList）、`WidgetRenderer.cs` / `WidgetRenderer.Controls.cs`（绘制） | 毛玻璃/高光：`LiquidGlass.cs`、`GlassSurface.cs`、`GlassLight.cs`、`HoverHighlight.cs` | `build.sh` + 用户目视 |
| 改窗口/拖动/透明命中 | 先读 `docs/ARCHITECTURE.md` §4（不变量 2）；改 `Host/Widgets/WidgetWindow.cs`（`_curX/_curY/_curW/_curH`、`SetWindowRgn`、`HTTRANSPARENT`、`GetOtherTargetRects`）、`ResidentHost.cs` | 不变量：全屏透明画布永不整体 `SetWindowPos`；命中/绘制/DisplayList 同源 | `build.sh` + 用户目视 |
| 改实例管理（增删/挂起恢复） | `Host/Widgets/WidgetManager*.cs`、`Host/Framework/InstanceStore.cs`、`WidgetRegistry.cs` | `Core/WidgetInstanceConfig.cs` 持久化结构；旧配置需可读入 | `build.sh` + 用户目视 |
| 改对话框（声明式 `dialogs[]` 或宿主自绘） | 校验 `WidgetSpecLinter.cs`（DP4xx）；声明式出帧 `DeclarativeFrameEngine`；宿主对话框全部走统一帧管线：统一入口 `Host/Widgets/DialogWindow.Frame.cs`（`DrawWidgetFrame` / `DrawEditUnified`）、`DialogWindow.Calendar.cs`、`DialogWindow.Manager.cs`、`DialogWindow.About.cs`、`DialogWindow.Settings.cs`（设置对话框：tab = "config" 标签组懒加载插件实例），经 `WidgetSceneBuilder` + `WidgetRenderer` 绘制与命中 | schema/spec 对话框章节；`DialogWindow` 纯自绘不得引入 GDI 子窗口；对话框面板必须用 `LiquidGlass.DialogPanelAlpha` 不透明基底；不再存在独立对话框渲染器 | `dp lint`；`build.sh`；用户目视 |
| 改 provider 管道 / 拉起协议 | `Host/Providers/ProviderProtocol.cs`、`ExternalProvider.cs`、`ProviderSdk/ProviderRunner.cs` 三处同步；契约说明 [provider-contract.md](provider-contract.md) | 固定 4 个 op（`init`/`frame`/`invoke`/`shutdown`），响应只写 `frameData`；字段新增须带默认；参考 `publish/widget-v4-templates/_sample-native/` | `build.sh`；宿主 `--list-widgets` 全插件出帧 |
| 新增/修改校验规则或错误码 | `Core/Widgets/LintIssue.cs`（`LintIssueCatalog` + `WidgetSpecVocabulary`）→ 触发点 `Core/Widgets/WidgetSpecLinter.cs` | `SpecCheck --write` 重生成 `docs/errors.md`；`docs/plugin-spec-v1.md` 对应章节；`docs/ai/errors-quickref.md` 分组数字 | `SpecCheck`；`dp lint` 抽查 |
| 新增 schema 字段 | 模型 `WidgetModels.cs`/`WidgetPackages.cs`/`WidgetSettingsSpec.cs` → 校验 `WidgetSpecLinter.cs` → 同步 `docs/schema/widget-manifest.schema.json` 与消费方（引擎/渲染/provider） | `docs/plugin-spec-v1.md` 语义 + §附录 A；`SpecCheck --write` 重生成 `docs/spec-fields.md` | `SpecCheck`；`dp lint publish/widget-v3/*` 全过 |
| 改 `dp` 子命令 / JSON 信封 | `src/DesktopPallet.Cli/Program.cs`、`Commands.cs`、`CliOutput.cs`（只引 `Core`，不引 `Host`） | 信封 `{schemaVersion, ok, command, subject, issues[], data{}}` 与退出码 `0/1/2/4` 保持稳定；`docs/errors.md` CLI 码、`widgets/README.md` | `build.sh`；`dp lint --json` |
| 改打包 / 配置路径 / 部署目录 | `Core/Widgets/WidgetPackages.cs`、`Core/ConfigStore.cs`（`ConfigPaths.RootDirectory`、`DESKTOPPALLET_HOME`） | 同输入 zip 字节一致；`--purge-widget` 清理路径一致；`docs/CONFIGURATION.md`、`widgets/README.md` | `dp pack` 两次哈希一致 |
| 改宿主旧命令行（`--lint/--pack/--list-widgets/--purge-widget`） | `Host/Probe/` 与 `Host/Program.cs` | 与 `dp` 共用 `Core` 的 `WidgetSpecLinter` / `WidgetPackages`，不要复制判断 | `build.sh` |

## 2. 契约变更检查清单（契约 v3：允许破坏性变更，新增字段带默认）

改 schema 字段、枚举值、错误码、provider op 时，按顺序走完：

1. `docs/schema/widget-manifest.schema.json`（结构真相源）。
2. `src/DesktopPallet.Core/Widgets/LintIssue.cs`：`WidgetSpecVocabulary` 枚举（`PrimitiveTypes` / `ItemSources` / `SettingTypes` / `ZoneKeys` / `DialogElementTypes` / `DialogBinds` / `ProviderKinds`）与 `LintIssueCatalog` 错误码。
3. `src/DesktopPallet.Core/Widgets/WidgetSpecLinter.cs`：新增/调整校验触发点。
4. 消费方：`ProviderSdk/Shared/DeclarativeFrameEngine.cs`、对应 `Host/Rendering/*` 或 `Providers.*`。
5. 语义文档：`docs/plugin-spec-v1.md`（字段含义、默认值、兼容说明）。
6. 运行 `dotnet tools/SpecCheck/bin/Debug/net8.0/SpecCheck.dll --write` 重生成 `docs/spec-fields.md`、`docs/errors.md`；再跑一次不带 `--write` 必须 0 差异。
7. `dp lint publish/widget-v3/*` 全部官方 manifest 必须仍然通过。

## 3. 上下文预算规则

- 默认上下文包 = `AGENTS.md`（4 KB）+ 本表命中 1 行 + 1–3 个目标文件。超出的文件先 grep 符号名定位，不整读。
- 研究类与历史路线文档已清理；不要在仓库中寻找 `*_ROUTE.md` / `MIGRATION_ROADMAP.md` / `WIDGET_EVO_PLAN.md` / `FRAMEWORK_RESEARCH.md`。
- 历史事实查 `docs/CHANGELOG.md` 或 `git log --oneline -20`，不要翻归档路线。
- 生成物只读不改：`docs/spec-fields.md`、`docs/errors.md` 由 `SpecCheck --write` 产生。
| 改设置页（组件管理 / 主题管理 / 关于） | 页面实现在 `src/DesktopPallet.ProviderHost/Modules/Pages/*.cs`（module 注册于 `ModuleRegistry.cs`，manifest `kind = "settings"`、`tab = "config"`，位于 `publish/builtin/dp.page.*/manifest.json` → 部署 `widget/builtin/`）；宿主外壳 `Host/Widgets/DialogWindow.Settings.cs`、`Host/Widgets/PageServices.cs`、`Host/Framework/PageContracts.cs` | 同 tab 值归入同一设置对话框标签组；懒加载实例；`@wheel/@scroll/@key/@activate` 与 `PageEffects.*`；`docs/plugin-spec-v1.md` §14 | `dp lint publish/builtin/dp.page.*`；`build.sh`；provider-host 无参列模块；用户目视 |
