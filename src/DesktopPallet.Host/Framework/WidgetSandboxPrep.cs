using System.Collections.Concurrent;
using DesktopPallet.Core;

namespace DesktopPallet.Host.Framework;

/// <summary>
/// 组件沙箱路径准备（注册期一次完成，进程内幂等）：
///   - 宿主程序目录：读执行（目录内继承，覆盖 exe 与同目录依赖）
///   - 组件缓存目录（widget.dll 与 assets）：读执行（目录内继承）
///   - 组件数据目录（LocalStorage）：修改 + 低完整性标签
///   - 祖先目录不授权（避免改写上层目录 DACL 触发整棵子树继承传播）
/// 授权结果写入 ACL 台账，供卸载时撤销。
/// </summary>
internal static class WidgetSandboxPrep
{
    private static readonly ConcurrentDictionary<string, bool> Prepared = new(StringComparer.OrdinalIgnoreCase);

    public static bool EnsureReady(string widgetId, string exePath, string dllPath, string dataDir, string logDir,
        Action<string>? log, out string sid, out string error)
    {
        error = "";
        if (!Isolation.TryGetAppContainerSidString(widgetId, out sid, out error)) return false;

        string key = string.Join('|', widgetId, exePath, dllPath, dataDir, logDir);
        if (Prepared.ContainsKey(key)) return true;

        var granted = new List<string>();
        bool ok = true;

        // 1) 宿主程序目录：读执行（目录内继承）。
        //    单文件 AOT 发布只有 exe；框架依赖构建还需要同目录的托管 DLL 与 deps/runtimeconfig，
        //    因此授权落在目录上（安装目录应只放宿主与 widgets/ 包）。
        string hostDir = Path.GetDirectoryName(exePath) ?? "";
        if (hostDir.Length > 0 && Isolation.GrantPath(hostDir, sid, Isolation.AccessReadExecute, inherit: true))
        {
            granted.Add(hostDir);
        }
        else
        {
            ok = false;
            log?.Invoke($"sandbox prep: cannot grant read/execute on host dir {hostDir}");
        }

        // 2) 组件缓存目录：读执行（目录内继承，覆盖 widget.dll 与 assets）
        string cacheDir = Path.GetDirectoryName(dllPath) ?? "";
        if (cacheDir.Length > 0 && Isolation.GrantPath(cacheDir, sid, Isolation.AccessReadExecute, inherit: true))
        {
            granted.Add(cacheDir);
        }
        else
        {
            ok = false;
            log?.Invoke($"sandbox prep: cannot grant read/execute on cache dir {cacheDir}");
        }

        // 3) 数据目录（LocalStorage）：修改 + 低完整性标签（AppContainer 令牌为 Low IL）
        if (dataDir.Length > 0)
        {
            try { Directory.CreateDirectory(dataDir); } catch { }
            bool acl = Isolation.GrantPath(dataDir, sid, Isolation.AccessModify, inherit: true);
            bool label = Isolation.SetLowIntegrityLabel(dataDir);
            if (acl && label)
            {
                granted.Add(dataDir);
            }
            else
            {
                ok = false;
                log?.Invoke($"sandbox prep: cannot prepare data dir {dataDir} (acl={acl}, label={label})");
            }
        }

        // 4) 诊断日志目录：修改 + 低完整性标签（子进程唯一可写的诊断出口）
        if (logDir.Length > 0)
        {
            try { Directory.CreateDirectory(logDir); } catch { }
            bool acl = Isolation.GrantPath(logDir, sid, Isolation.AccessModify, inherit: true);
            bool label = Isolation.SetLowIntegrityLabel(logDir);
            if (acl && label)
            {
                granted.Add(logDir);
            }
            else
            {
                log?.Invoke($"sandbox prep: cannot prepare log dir {logDir} (acl={acl}, label={label})");
            }
        }

        // 5) 祖先目录刻意不授权：改写上层目录（尤其盘符根、用户主目录）的 DACL 会触发整棵子树的
        //    ACL 继承传播（极慢且污染面大），而路径遍历本身可由默认 ACL / SeChangeNotifyPrivilege 满足。
        WidgetAclJournal.Upsert(widgetId, sid, granted);
        if (ok) Prepared[key] = true;
        return ok;
    }

    /// <summary>组件日志目录（子进程唯一可写的诊断出口）。</summary>
    public static string LogDirectory(string widgetId) =>
        Path.Combine(ConfigPaths.RootDirectory, "widget-logs", WidgetRegistry.SafeDirName(widgetId));

    /// <summary>卸载清理：撤销台账中的授权、删除 AppContainer 档案、删除数据/缓存/日志目录。</summary>
    public static bool Purge(string widgetId, Action<string>? log, out string report)
    {
        var lines = new List<string>();
        bool ok = true;

        var entry = WidgetAclJournal.Find(widgetId);
        string sid = entry?.Sid ?? "";
        if (sid.Length == 0 && Isolation.TryGetAppContainerSidString(widgetId, out var derived, out _)) sid = derived;

        if (entry != null)
        {
            foreach (string path in entry.Paths)
            {
                bool revoked = Isolation.RevokeSid(path, sid);
                lines.Add($"revoke {path}: {(revoked ? "ok" : "failed")}");
                if (!revoked) ok = false;
            }
        }
        else
        {
            lines.Add("no acl journal entry");
        }

        bool profile = Isolation.DeleteAppContainerProfile(widgetId);
        lines.Add($"appcontainer profile: {(profile ? "deleted" : "not found/failed")}");

        string safe = WidgetRegistry.SafeDirName(widgetId);
        string logDir = Path.Combine(ConfigPaths.RootDirectory, "widget-logs", safe);
        if (Directory.Exists(logDir))
        {
            try { Directory.Delete(logDir, recursive: true); lines.Add($"log dir removed: {logDir}"); }
            catch (Exception ex) { lines.Add($"log dir remove failed: {ex.Message}"); }
        }
        string dataDir = Path.Combine(ConfigPaths.RootDirectory, "widget-data", safe);
        if (Directory.Exists(dataDir))
        {
            try { Directory.Delete(dataDir, recursive: true); lines.Add($"data dir removed: {dataDir}"); }
            catch (Exception ex) { ok = false; lines.Add($"data dir remove failed: {ex.Message}"); }
        }

        string cacheRoot = Path.Combine(ConfigPaths.RootDirectory, "widget-cache");
        if (Directory.Exists(cacheRoot))
        {
            foreach (string dir in Directory.EnumerateDirectories(cacheRoot, safe + "-*"))
            {
                try { Directory.Delete(dir, recursive: true); lines.Add($"cache removed: {dir}"); }
                catch (Exception ex) { ok = false; lines.Add($"cache remove failed: {ex.Message}"); }
            }
        }

        WidgetAclJournal.Remove(widgetId);
        log?.Invoke($"purge {widgetId}: {(ok ? "ok" : "partial")}");
        report = string.Join(Environment.NewLine, lines);
        return ok;
    }
}
