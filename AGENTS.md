# AGENTS.md — DesktopPallet 模型入口

> 首次接手本仓库的 AI/开发者：仅读本文件即可写出通过 `dp lint` 的纯声明式组件；细节按指针查阅。

## 仓库与硬约束

- Windows 桌面文件夹平铺托盘 + 声明式组件平台（.NET 10 / C#，宿主 NativeAOT，Win32 + D2D/DComp）。
- 分层（[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)）：`Core`（模型/校验/契约）→ `ProviderSdk` → `Host`（舞台）→ `Providers.*`（进程外模块）；`Render` + `Cli`（`dp`，不引用 `Host`）。
- **只增不改**：规范与 provider 契约不破坏既有字段；新增字段带默认值。改规范/错误码须同步 `docs/plugin-spec-v1.md`、schema，并运行 `SpecCheck` 防文档漂移。
- 不提交密钥、`bin/obj` 或本机环境改动（`Directory.Build.props`、`NuGet.Config`）。

## 常用命令

```bash
bash ../environments/build.sh Debug        # 构建（Low IL 目录先删 obj/bin）
DP=src/DesktopPallet.Cli/bin/Debug/net8.0-windows/dp.exe
"$DP" lint   examples/hello-text           # 校验 manifest
"$DP" render examples/hello-text --out out.json   # 无头取帧；--out out.png 出 PNG
"$DP" test   examples/hello-text           # 快照回归；--update 重写基线
"$DP" test   .                              # 官方插件快照（module 需先构建 provider-host）
dotnet tools/SpecCheck/bin/Debug/net8.0/SpecCheck.dll   # schema/spec/错误码一致性
```

无头渲染默认离线并固定时钟 `2026-01-02T12:00:00+08:00`；`--fixture <file>` 注入数据、`--live` 用真实数据、`--now <ISO8601>` 改时钟。详见 [docs/HEADLESS_RENDER.md](docs/HEADLESS_RENDER.md)、[docs/SNAPSHOT_TESTING.md](docs/SNAPSHOT_TESTING.md)。

## 最小纯声明式组件（可 lint 通过）

`my-widget/manifest.json`：

```json
{
  "id": "dp.my-widget",
  "name": "我的组件",
  "version": "1.0.0",
  "minCoreAbi": 4,
  "capabilities": 55,
  "columns": 3,
  "rows": 2,
  "entry": "",
  "ui": {
    "title": "我的组件",
    "emptyText": "暂无内容",
    "primitives": [
      { "type": "text", "text": "Hello, DesktopPallet" },
      { "type": "items", "source": "static", "items": [
        { "text": "文档", "subText": "只读", "icon": "folder", "commandId": "openDocs" }
      ] },
      { "type": "button", "text": "打开设置", "command": "openSettings", "spanCols": 2 }
    ]
  }
}
```

- `entry` 必须为空；声明式组件无脚本引擎。
- 原语 `type`：`items`（`source`：`static`/`fs`/`perf`/`media`）、`text`、`button`、`value`、`progress`、`media`、`media-control`。
- 布局：`spanCols`(1–12)、`spanRows`(1–16)、`cellAnchor`（九宫格，默认 `topCenter`，如 `center`/`centerLeft`）。
- 图标别名：`back` `chevron` `cpu` `mem` `gpu` `disk` `net` `time` `volume` `battery` `perf` `settings` `service` `gear` `folder` `prev` `next` `play` `pause` `playpause` `media`（或 `glyph:EXXX`）。
- 需要逻辑/外部数据再加 `provider`（`module` 或 `native`）；纯声明优先。完整字段见 [docs/spec-fields.md](docs/spec-fields.md)。

## 工作流

1. 写/改 `manifest.json` → `"$DP" lint <dir>`（错误码见 [docs/errors.md](docs/errors.md)）。
2. 验证：`"$DP" render <dir> --out x.png`，或 `--out out.json` 查看 DisplayList。
3. 回归：在 `<dir>/preview/cases.json` 声明用例 → `"$DP" test <dir> --update` 生成基线，再 `"$DP" test <dir>` 确认通过（仅有意变更才 `--update`）。
4. 提交前：`SpecCheck` 通过、构建 0 警告 0 错误，更新相关文档与生成文档（`SpecCheck --write`）。

## 进一步阅读（按需）

- [docs/ai/concepts.md](docs/ai/concepts.md) · [docs/ai/authoring.md](docs/ai/authoring.md) · [docs/ai/errors-quickref.md](docs/ai/errors-quickref.md)
- 规范全文：[docs/plugin-spec-v1.md](docs/plugin-spec-v1.md) · 机器索引：[llms.txt](llms.txt)
- 架构：[docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) · 构建：[docs/BUILDING.md](docs/BUILDING.md)
