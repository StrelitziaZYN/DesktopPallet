# 改名方案：DesktopPallet → AuroraPallet（极光托盘）

> 状态：**待执行**（rebuild-r2 路线完成后进行）。本次仅记录方案与已完成的图标重绘；代码、程序集、仓库名仍为 DesktopPallet，可继续发布。
> 记录日期：2026-12-25。

## 1. 目标

- 产品名：**AuroraPallet**（极光托盘）
- 图标：沿用现有「圆角方块 + 黄色文件夹」整体造型，背景改为**红绿极光渐变**（左上洋红 → 黄绿 → 翠绿/青绿，右下），已替换 `src/DesktopPallet.Host/app.ico` 与 `preview/desktop-pallet-icon.png`（本次完成）。
- 改名目标为**全量重命名**（目录 / 命名空间 / 程序集 / exe 名 / 环境变量 / 仓库名 / 文档），但在 r2 完成后一次性执行，避免与 r2 的 WinUI/MSIX 结构改造交叉冲突。

## 2. 上次评估到的引用范围（2026-12-25，89 个文件）

| 类别 | 位置 | 说明 |
|---|---|---|
| 项目目录 | `src/DesktopPallet.Core`、`src/DesktopPallet.Host` | 目录名 + `.csproj` 文件名 |
| 解决方案 | `DesktopPallet.sln` | 项目路径引用 |
| 命名空间 | `DesktopPallet.Core.*`、`DesktopPallet.Host.*`（约 66 个 .cs） | `using` / 声明 |
| 程序集 | `DesktopPallet.Core.dll`、`DesktopPallet.dll` | `AssemblyName` |
| exe | `DesktopPallet.exe` | `AssemblyName`（Host）→ `AuroraPallet.exe` |
| 环境变量 | `DESKTOPPALLET_HOME` | `ConfigPaths` / 启动脚本 / 文档 |
| 类名 | `DesktopPalletWidgetWindow`（窗口类名）、`DesktopPalletTray` | `WidgetWindow.cs` / `TrayIcon.cs` |
| 配置目录 | `%LOCALAPPDATA%\DesktopPallet`、`<exeDir>\config` | 迁移逻辑已存在，改名需兼容旧目录 |
| 文档 | `README.md`、`docs/*`、`widgets/README.md` | 品牌文案 + 链接 |
| 仓库/链接 | `github.com/StrelitziaZYN/DesktopPallet`、Releases URL | GitHub 仓库改名会自动重定向，但文档链接需更新 |
| 图标资源 | `src/DesktopPallet.Host/app.ico`、`preview/desktop-pallet-icon.png` | 已更新（本次） |

## 3. 执行清单（r2 完成后）

1. **代码层**：`git mv src/DesktopPallet.Core src/AuroraPallet.Core`、`git mv src/DesktopPallet.Host src/AuroraPallet.Host`；`git mv DesktopPallet.sln AuroraPallet.sln`；全量替换命名空间 `DesktopPallet.` → `AuroraPallet.`、程序集名、窗口类名、环境变量 `DESKTOPPALLET_HOME` → `AURORAPALLET_HOME`。
2. **兼容迁移**：`ConfigPaths.ResolveRoot()` 增加旧路径回退（`%LOCALAPPDATA%\DesktopPallet`、`<exeDir>\config` 旧布局），首次启动自动迁移并留底（沿用现有迁移机制）；环境变量旧名 `DESKTOPPALLET_HOME` 可保留为兼容别名。
3. **配置与审计**：`host.log`、配置 schema、`widgets/` 目录约定不变（避免破坏插件与用户数据）。
4. **文档**：`README.md` 品牌文案、`docs/*` 链接、`preview` 图标引用；`CONTRIBUTING`（若后续新增）。
5. **仓库**：GitHub 仓库改名 `StrelitziaZYN/DesktopPallet` → `StrelitziaZYN/AuroraPallet`（自动重定向旧链接）；更新 README/Release 链接与徽章。
6. **发布**：版本号按 `V x.y.z` 递增；AOT 重新构建（`AuroraPallet.exe`）；分发 zip 结构 `AuroraPallet/AuroraPallet.exe + AuroraPallet/widgets/*.zip`。
7. **验证**：`--list-widgets`、`--lint`、三插件加载、Win+D 常驻、旧配置迁移、`host.log` 无异常。

## 4. 图标规格（本次已完成）

- 尺寸集合：16/20/24/32/40/48/64/128/256（ICO 多分辨率）。
- 造型不变：圆角方块背景 + 黄色文件夹主体（保留原有明暗层次与高光）。
- 背景：**极光红绿渐变**，沿左上 → 右下对角线过渡（最终版 v5，饱和度优先）：
  - 左上：纯洋红（`#FF0A82`，HSV hue≈328°、s≈0.89）
  - 过渡：亮洋红 `#FF28A0` → 亮珊瑚 `#FF8C69` → 亮黄绿 `#D7FF50`
  - 右下：鲜艳翠绿 `#14F578` → 亮青绿 `#00E1B4`（s≈0.95）
  - 叠加一道克制的斜向极光光带（t≈0.55 处，+12% 提亮），保留原图明暗层次。
- 生成脚本思路：从原始蓝色图标逐像素判定背景蓝（`b > r+25 && b > g+10`），用对角参数 `t=(x+y)/(w+h)` 取极光色，并按原蓝色亮度做明暗调制，保留渐变与立体感；文件夹黄色像素保持不变。
- 复现：见 `.workbuddy/memory/2026-12-25.md` 或重跑上述方法（蓝底备份可从 git 历史取 `HEAD~` 版本）。
