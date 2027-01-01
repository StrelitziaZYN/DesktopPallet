# AGENTS.md — DesktopPallet 模型入口

> 首次接手本仓库的 AI/开发者：读本文件 + 按需求查 [docs/ai/change-map.md](docs/ai/change-map.md) 命中行即可动手，**不要通读整个仓库**。

## 仓库与硬约束

- Windows 桌面文件夹平铺托盘 + 声明式组件平台（.NET 10 / C#，宿主 NativeAOT，Win32 + D2D/DComp）。
- 分层（[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)）：`Core`（模型/校验/契约）→ `ProviderSdk` → `Host`（舞台）→ `Providers.*`（进程外模块）；`Cli`（`dp`，只依赖 `Core`）。
- **只增不改**：规范与 provider 契约不破坏既有字段；新增字段带默认值。改 schema/spec/错误码按 change-map「契约变更」一行同步，并运行 `SpecCheck`。
- 验收分工：目视效果由用户检查并描述；助手只做构建、lint、SpecCheck、pack 等静态验证。
- 不提交密钥、`bin/obj` 或本机环境改动（`Directory.Build.props`、`NuGet.Config`）。

## 常用命令

```bash
bash ../environments/build.sh Debug                 # 构建（Low IL 先删 obj/bin）
DP=src/DesktopPallet.Cli/bin/Debug/net8.0/dp.exe
"$DP" lint publish/widget-v3/notes [--json]         # 校验 manifest
"$DP" pack --dir <dir> --out <x.zip>                # 先 lint 后打包
dotnet tools/SpecCheck/bin/Debug/net8.0/SpecCheck.dll [--write]  # 一致性校验 / 重生成 docs/spec-fields.md、docs/errors.md
```

## 最小纯声明式组件（可 lint 通过）

`my-widget/manifest.json`：

```json
{
  "id": "dp.my-widget",
  "name": "我的组件",
  "version": "1.0.0",
  "minCoreAbi": 4,
  "columns": 3,
  "rows": 2,
  "ui": {
    "title": "我的组件",
    "emptyText": "暂无内容",
    "items": [
      { "text": "Hello, DesktopPallet", "spanCols": 3 },
      { "text": "文档", "subText": "只读", "icon": "folder", "commandId": "openDocs", "spanCols": 3 }
    ]
  }
}
```

- 声明式组件无脚本引擎。`settings.fields[].default` 一律写成字符串（如 `"30"`、`"true"`）。
- `ui` 即静态基础帧（与 `WidgetFrame` 同型）：静态条目放 `items`，外延槽位放 `slots`，顶中按钮放 `topButtons`；动态内容由插件 provider 在 `BuildFrame` 中改写这一张帧（无原语词汇、无 `zones`）。
- 布局：`spanCols`(1–12)、`spanRows`(1–16)、`cellAnchor`（九宫格，默认 `topCenter`，如 `center`/`centerLeft`）；复合布局用条目 `elements`。
- 图标别名：内置图标包 `dp.chrome-icons` 提供 `chrome.*` 与常用别名（`folder` `perf` `time` `media` `play` `pause` `playpause` `prev` `next` `settings` `gear` `service` `cpu` `mem` `gpu` `disk` `net` `volume` `battery` `back` `chevronLeft` `chevronRight` `chevronDown` `calendar` `add` `delete` `save` `edit` `copy` `paste` `refresh` `note` 等）；`glyph:` 与核心别名表已删除。插件自有图标用 `icons: { "<alias>": "assets/x.png" }`，未知别名运行时回退 `chrome.fallback`。
- 需要逻辑/外部数据再加 `provider`（`module` 或 `native`）；纯声明优先。完整字段见 [docs/spec-fields.md](docs/spec-fields.md)。

## 阅读范围（省 token）

1. 查 [docs/ai/change-map.md](docs/ai/change-map.md)：需求类型 → 必改文件 → 联动同步 → 验证。
2. 只读命中的 1–3 个文件；字段查 [docs/spec-fields.md](docs/spec-fields.md)，报错查 [docs/errors.md](docs/errors.md)。
3. 不整读全仓库；研究类/历史路线文档已清理，结论在 `docs/ARCHITECTURE.md` 与规范中。

## 工作流

1. 改 `manifest.json`（或按 change-map 改代码）→ `"$DP" lint <dir>` 直到 0 错误。
2. 涉及规范/schema/错误码 → `SpecCheck`（必要时 `--write` 重生成文档）。
3. 涉及 Host/Provider 代码 → `bash ../environments/build.sh Debug` 须 0 警告 0 错误。
4. 提交前更新被改动的语义文档（生成物交给 `SpecCheck --write`）。

## 进一步阅读（按需）

- [docs/ai/change-map.md](docs/ai/change-map.md) · [docs/ai/concepts.md](docs/ai/concepts.md) · [docs/ai/authoring.md](docs/ai/authoring.md) · [docs/ai/errors-quickref.md](docs/ai/errors-quickref.md)
- 规范全文：[docs/plugin-spec-v1.md](docs/plugin-spec-v1.md) · provider 契约：[docs/ai/provider-contract.md](docs/ai/provider-contract.md) · 索引：[llms.txt](llms.txt)
- 架构：[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · 构建：[docs/BUILDING.md](docs/BUILDING.md)
