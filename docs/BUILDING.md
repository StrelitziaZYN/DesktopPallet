# 构建指南

## 环境要求

- Windows 10/11 x64（后续版本计划仅支持 Windows 11）
- .NET 8 SDK
- Visual Studio 2022 Build Tools（MSVC + Windows SDK，用于 NativeAOT 本地链接）
- 无需任何第三方原生静态库（QuickJS 已移除）

## 常规构建

```powershell
dotnet build DesktopPallet.sln -c Release
```

## NativeAOT 单文件发布

```powershell
dotnet publish src/DesktopPallet.Host/DesktopPallet.Host.csproj -c Release -r win-x64 -p:PublishAot=true -p:SelfContained=true -p:IlcUseEnvironmentalTools=true
```

产物为不依赖 .NET / WinUI 运行时的单文件 `DesktopPallet.exe`（约 8.4 MiB）。

在 Git Bash 环境中，ILC 生成的链接命令调用 `link` 时可能被 GNU `link` 抢占 PATH（`link: extra operand`），此时改用 MSVC 工具链手工执行 ILC 生成的 `link.rsp`：

```bash
cd src/DesktopPallet.Host
MSVC="C:/Program Files (x86)/Microsoft Visual Studio/2022/BuildTools/VC/Tools/MSVC/14.44.35207"
SDK="C:/Program Files (x86)/Windows Kits/10"
export LIB="$MSVC/lib/x64;$SDK/Lib/10.0.26100.0/um/x64;$SDK/Lib/10.0.26100.0/ucrt/x64"
"$MSVC/bin/Hostx64/x64/link.exe" '@obj\Release\net8.0-windows10.0.19041.0\win-x64\native\link.rsp'
```

若工作区目录带 **Low 强制标签**（沙箱策略），Medium IL 的 `dotnet` 无法覆盖 `obj/bin` 下的 Low IL 中间产物；构建前清理这些中间文件即可绕过，详见仓库根目录的 `environments/build.sh`（或 `build.ps1`）。

## 组件包校验与打包

```bash
DesktopPallet.exe --lint publish/widget-v3/folder-tray/manifest.json
DesktopPallet.exe --pack --dir publish/widget-v3/folder-tray --out publish/widget-v3/folder-tray.zip
```

`--pack` 会先执行 lint，产出的 `.zip` 包含 `manifest.json` 与 `provider` 声明的实现文件（`native`/`module` 载体同构；纯声明式若声明 `provider.file` 亦会一并打包）。注意：`module` 载体的 zip 仍可携带 `provider.exe` 作为向后兼容的随包副本，但运行时由共享底座 `provider-host.exe` 按模块 id 分派，不执行 zip 内副本。

## 发布产物

GitHub Release 提供单文件组件分发与整合包两种形式：

- `DesktopPallet.exe`：主程序
- `folder-tray.zip` / `media-control.zip` / `system-resource.zip`：三个官方插件
- `DesktopPallet-V<version>-win-x64.zip`：整合包，结构为 `DesktopPallet/DesktopPallet.exe` + `DesktopPallet/widget/packages/*.zip` + `DesktopPallet/widget/providers/provider-host.exe`，解压即可运行（旧布局在首次启动时自动归位到 `widget/` 与 `config/`）

## 项目结构

```text
src/DesktopPallet.Core/      配置模型、布局几何、组件契约（ABI/能力/DTO）
src/DesktopPallet.Host/      NativeAOT 宿主：Framework / Interop / Native / Rendering / Widgets / Probe
widgets/                     组件包目录（见 widgets/README.md）
publish/widget-v3/           三个官方声明式插件源码：folder-tray / media-control / system-resource（各含 manifest.json）
docs/                        架构、框架、官方插件规范（plugin-spec-v1.md，v2.1）、JSON Schema（schema/）、迁移路线图（MIGRATION_ROADMAP.md）
```
