# widgets/ —— 外部组件目录约定

> **v3 已实施（2026-12-20）**：组件模型已切换为 Core / Host / Widget 三层，第三方组件是 `manifest.json + widget.js + assets/` 的签名脚本包，在 Host 子进程的 QuickJS 中运行、能力逐项门控，**不再使用原生 DLL 与 AppContainer 沙箱**。**下方第 27 行起的「组件要求（C ABI v1）」与「隔离模型（统一 AppContainer）」两节描述的是已退役的 v2 代码，仅作历史参考，不再适用。** 现行规则以 [v3 架构文档](../docs/widget-architecture-v3.md) 与 [框架文档](../docs/widget-framework.md) 为准。

DesktopPallet 启动时会自动扫描**与本 exe 同目录**的 `widgets/` 文件夹，加载其中所有符合约定的组件。放入即生效，无需安装、无需注册到系统、无需接触源码目录。

## v3 快速上手

- 包内容：`manifest.json`（`entry: "widget.js"`、`entrySha256`、`capabilities`）+ `widget.js` + `publisher.pub` + `signature.txt`。
- 脚本是 IIFE，返回 `{ init, onTick, onCommand }`；`onTick()` 返回 display-list 帧（title/status/items），`dp` 为宿主注入的只读能力快照（`dp.sys` / `dp.theme` / `dp.metrics` / `dp.grant`）。
- 首批授予基础能力 + System + Performance（能力位合计 831）；`dp.http` / `dp.fs` 为 undefined，调用即抛错（能力门拒绝）。
- 打包：`DesktopPallet.exe --pack --dir publish/widget-v3 --key <publisher.key> --pub <publisher.pub> --out <x.dpwpkg> --entry widget.js --caps 831 --min-abi 2 ...`（其余参数同旧流程）。
- 示例：`publish/widget-v3/widget.js`（已在仓库跟踪，私钥与打包产物不入库）与已打包的 `system-resource.dpwpkg`（部署到 `E:\系统工具\DesktopPallet\widgets\`）。
- `--list-widgets` 输出隔离档位 `quickjs-vm`；`--purge-widget <id>` 仅删除数据与缓存目录，不再有 ACL 撤销。

## 目录结构

```
DesktopPallet.exe                  <- core 框架（NativeAOT 单文件）
widgets/
  <组件Id>.dpwpkg                  <- 推荐：带签名的封闭组件包
  <组件Id>/widget.dll              <- 仅开发模式（--allow-unsigned）
```

- **签名包 `.dpwpkg`**：默认加载方式。包内包含 `manifest.json`、`publisher.pub`（发布者公钥）、`signature.txt`（ECDSA P-256 签名）、`widget.dll`（必需）与可选的 `assets/`。
- **裸目录**：只有显式传 `--allow-unsigned`（或设置环境变量 `DESKPALLET_ALLOW_UNSIGNED=1`）时才加载；否则被拒绝并记录错误。
- core 只读取 `widgets/` 这一层，不递归、不扫描其它路径；`--allow-unsigned` 不跳过 `.dpwpkg` 的签名校验。

## 安全校验链（`.dpwpkg`）

1. `manifest.minCoreAbi <= 当前 core ABI`
2. 用包内公钥验证 `manifest.json` 原始字节的 ECDSA P-256 / SHA-256 签名
3. 公钥的 SHA-256 指纹在信任列表 `%LOCALAPPDATA%\DesktopPallet\trusted-keys.json` 中
   - 首次遇到未知发布者：宿驻模式弹出 MessageBox 显示指纹与发布者名，确认后写入信任列表
   - 诊断命令不弹框，默认拒绝，需先 `--trust-key`
4. `widget.dll` 的 SHA-256 与 `manifest.dllSha256` 一致

## 组件要求（C ABI v1）

原生 DLL 必须导出以下符号（Cdecl 调用约定）：

| 导出 | 签名 | 说明 |
| --- | --- | --- |
| `dpw_abi_version` | `int ()` | 返回 `1`，与 core ABI 版本一致 |
| `dpw_describe` | `int (char* buf, int cap)` | 写入描述 JSON，返回字节数；不足返回 `-2` |
| `dpw_init` | `int (char* ctx, int len)` | 初始化，入参为宿主上下文 JSON；`0` 成功 |
| `dpw_frame` | `int (char* buf, int cap)` | 写入一帧内容 JSON |
| `dpw_invoke` | `int (char* cmd, int len, char* out, int cap)` | 处理交互命令 |
| `dpw_config` | `int (char* cfg, int len)` | 配置热更新 |
| `dpw_shutdown` | `void ()` | 可选，释放资源 |

所有字符串为 UTF-8，缓冲区由 core 分配（避免跨模块堆所有权问题）；结构化数据用 JSON，字段可向后增补。

契约的托管真相源位于 `src/DesktopPallet.Core/Widgets/WidgetAbi.cs`、`WidgetModels.cs`、`WidgetPackages.cs`。组件可用任意语言实现（C/C++/Rust/C# NativeAOT），**不依赖 core 程序集**。

## 隔离模型（统一 AppContainer）

所有外部组件一律运行在 **AppContainer 子进程**中，`manifest.isolation` 不再有档位区分：

- 独立进程 + Job Object（内存 ≤512MB、单进程、父退出整树终止）+ 按组件专属 AppContainer SID（`DesktopPallet.<id>`）的受限令牌；
- 通过命名管道 IPC 与 core 通信，**懒启动**（首次取帧/交互才启动，未使用零占用）；组件进程不接触窗口，帧由 core 代理渲染；
- 默认无网络：仅当清单声明 `Network` 能力且宿主授予时才附加 `internetClient`；**环回（localhost）不可用**（已知限制）；
- 文件系统只放行三处：宿主 exe（读执行）、组件缓存目录（读执行）、组件数据目录 `widget-data/<id>`（仅 `LocalStorage` 能力时，修改权限）；其余一律拒绝；
- 管道与共享画布的安全描述符只授予 SYSTEM / Administrators / 当前用户 / 本组件 AppContainer SID，**组件之间互相不可见**；
- `manifest.isolation` 兼容读取历史值 `sandbox` / `strict`（等价于 `appcontainer`）；第三方包声明 `inproc` 会被宿主拒绝。

卸载清理（撤销授权 + 删除 AppContainer 档案 + 删除数据/缓存目录）：

```
DesktopPallet.exe --purge-widget <id>
```

## 打包与验证

```powershell
# 1) 生成发布者密钥
DesktopPallet.exe --make-key publish/keys

# 2) 打包（.dpwpkg）
DesktopPallet.exe --pack --dir publish/widget-sample --dll DesktopPallet.Widget.Sample.dll `
  --key publish/keys/publisher.key --pub publish/keys/publisher.pub `
  --out widgets/system-resource.dpwpkg --id sample.system-resource --name "系统资源" `
  --kind system-resource --version 1.0.0 --publisher "Your Name" `
  --columns 3 --rows 3 --interval 2000 --isolation appcontainer

# 3) 信任发布者并验证
DesktopPallet.exe --trust-key publish/keys/publisher.pub --publisher "Your Name"
DesktopPallet.exe --list-widgets
```

`--list-widgets` 会列出发现的组件 Id、Kind、能力位、ABI 版本，并实际取一帧验证数据面；加载失败会显示具体原因（签名无效、未信任、ABI 过高、哈希不符等）。运行日志见 `%LOCALAPPDATA%\DesktopPallet\host.log`。

## 在宿主中使用

在 `%LOCALAPPDATA%\DesktopPallet\config.json` 的 `widgets` 数组增加条目：

```json
{
  "id": "my-system-resource",
  "kind": "system-resource",
  "widgetId": "sample.system-resource",
  "folderPath": "",
  "displayName": "系统资源",
  "form": 0,
  "columns": 3,
  "rows": 3,
  "x": 160,
  "y": 160,
  "visible": true,
  "backgroundOpacity": 0.8
}
```

`kind` 缺省或为 `"folder"` 即传统文件夹托盘；`widgetId` 对应组件 `dpw_describe` 返回的 `id`。

## 内置示例

`src/DesktopPallet.Widget.Sample` 是系统资源组件的完整参考实现。发布后按上面的打包流程生成 `.dpwpkg` 放入 `widgets/` 即可加载。
