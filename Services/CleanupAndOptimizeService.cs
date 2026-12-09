using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using DiskGuard.Models;
using Microsoft.Win32;

namespace DiskGuard.Services;

public sealed class CleanupExecutionReport
{
    public long CFreeBefore { get; init; }
    public long CFreeAfter { get; init; }
    public long DFreeBefore { get; init; }
    public long DFreeAfter { get; init; }
    public long ReportedFreedBytes { get; init; }
    public string LogFilePath { get; init; } = "";
    public List<string> Lines { get; init; } = [];
    public long CNetGainBytes => CFreeAfter - CFreeBefore;
    public long DNetGainBytes => DFreeAfter - DFreeBefore;
}

public static class CleanupAndOptimizeService
{
    private static readonly string LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    private static readonly string RoamingAppData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private static readonly string UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly string TempPath = Path.GetTempPath().TrimEnd('\\');

    public static List<CleanupCandidate> ScanCleanupCandidates(IProgress<string>? progress, CancellationToken ct)
    {
        var items = new List<CleanupCandidate>();
        const long MinThreshold = 1024 * 1024; // Show items >= 1 MB

        // 1. User %TEMP%
        progress?.Report("正在检查用户临时目录 (%TEMP%)...");
        long tempBytes = Win32Scanner.GetDirectorySizeFast(TempPath, ct);
        if (tempBytes >= MinThreshold)
        {
            items.Add(new CleanupCandidate
            {
                Id = "user-temp",
                GroupName = "系统临时文件",
                Title = "用户临时文件 (%TEMP%)",
                TargetPath = TempPath,
                SizeBytes = tempBytes,
                LastWriteText = SafeDirDate(TempPath),
                SafetyLevel = CleanupSafetyLevel.Safe,
                ActionKind = CleanupActionKind.CleanDirectoryContents,
                IsSelected = true,
                Description = "系统与应用解压残留，自动跳过正在占用的文件，不影响个人数据"
            });
        }

        // 2. Regenerable C-drive dev caches
        var devCaches = new (string Id, string Title, string Path, string Desc, bool CleanContentsOnly)[]
        {
            ("go-build", "Go 编译缓存 (go-build)", Path.Combine(LocalAppData, "go-build"), "等价于 go clean -cache，完全可再生", false),
            ("npm-cache", "npm 本地缓存 (C 盘)", Path.Combine(LocalAppData, "npm-cache"), "npm 下载包缓存，可自动重建", true),
            ("uv-cache", "uv Python 缓存 (C 盘)", Path.Combine(LocalAppData, "uv", "cache"), "uv 包管理缓存，可自动重建", true),
            ("pip-cache", "pip 下载缓存 (C 盘)", Path.Combine(LocalAppData, "pip", "cache"), "pip wheel 下载缓存，可自动重建", true),
            ("pnpm-cache", "pnpm 元数据缓存 (C 盘)", Path.Combine(LocalAppData, "pnpm-cache"), "pnpm 缓存目录，可自动重建", false),
            ("nuget-pkg", "NuGet 本地包缓存 (.nuget\\packages)", Path.Combine(UserProfile, ".nuget", "packages"), "dotnet/NuGet 包缓存，构建时按需恢复", true),
            ("google-crx", "Google 更新器安装包缓存 (crx_cache)", Path.Combine(LocalAppData, "Google", "GoogleUpdater", "crx_cache"), "浏览器更新组件下载残留，不影响 Chrome 使用与登录态", true),
            ("doubao-upd", "豆包更新下载残留 (update_download)", Path.Combine(LocalAppData, "Doubao", "User Data", "update", "update_download"), "仅清理下载的安装包残留，绝不动登录态与聊天数据", true),
            ("wb-tmp", "WorkBuddy 临时目录 (.workbuddy-ai\\tmp)", Path.Combine(UserProfile, ".workbuddy-ai", "tmp"), "纯临时目录，不动项目与程序文件", true),
            ("wb-cache", "WorkBuddy 缓存目录 (.workbuddy-ai\\cache)", Path.Combine(UserProfile, ".workbuddy-ai", "cache"), "纯缓存目录，跳过正在占用的文件", true),
        };

        foreach (var dc in devCaches)
        {
            if (ct.IsCancellationRequested) break;
            if (!Directory.Exists(dc.Path)) continue;
            progress?.Report($"正在检查 {dc.Title}...");
            long sz = Win32Scanner.GetDirectorySizeFast(dc.Path, ct);
            if (sz >= MinThreshold)
            {
                items.Add(new CleanupCandidate
                {
                    Id = dc.Id,
                    GroupName = "开发与系统缓存",
                    Title = dc.Title,
                    TargetPath = dc.Path,
                    SizeBytes = sz,
                    LastWriteText = SafeDirDate(dc.Path),
                    SafetyLevel = CleanupSafetyLevel.Safe,
                    ActionKind = dc.CleanContentsOnly ? CleanupActionKind.CleanDirectoryContents : CleanupActionKind.RemoveDirectory,
                    IsSelected = true,
                    Description = dc.Desc
                });
            }
        }

        // 3. Auto-discover desktop app *-updater caches in AppData\Local
        progress?.Report("正在自动扫描桌面软件更新包残留 (*-updater)...");
        if (Directory.Exists(LocalAppData))
        {
            foreach (var dir in Directory.GetDirectories(LocalAppData, "*-updater"))
            {
                if (ct.IsCancellationRequested) break;
                if (!LooksLikeSafeUpdaterCache(dir)) continue;
                long sz = Win32Scanner.GetDirectorySizeFast(dir, ct);
                if (sz >= 5 * 1024 * 1024) // >= 5 MB
                {
                    string folderName = Path.GetFileName(dir);
                    items.Add(new CleanupCandidate
                    {
                        Id = $"updater-{folderName}",
                        GroupName = "软件更新包残留",
                        Title = $"更新安装包缓存：{folderName}",
                        TargetPath = dir,
                        SizeBytes = sz,
                        LastWriteText = SafeDirDate(dir),
                        SafetyLevel = CleanupSafetyLevel.Safe,
                        ActionKind = CleanupActionKind.CleanDirectoryContents,
                        IsSelected = true,
                        Description = "桌面应用自动更新下载的 installer.exe / pending 安装包，删除不影响软件运行"
                    });
                }
            }
        }

        // 4. Smart old-version detection: GitHubDesktop app-* & packages/*.nupkg
        progress?.Report("正在检查旧版软件冗余 (GitHub Desktop / Codex)...");
        string ghRoot = Path.Combine(LocalAppData, "GitHubDesktop");
        if (Directory.Exists(ghRoot))
        {
            var appDirs = Directory.GetDirectories(ghRoot, "app-*")
                .Select(d => new DirectoryInfo(d))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .ThenByDescending(d => d.Name)
                .ToList();

            // Always preserve the newest app-* directory!
            foreach (var oldDir in appDirs.Skip(1))
            {
                long sz = Win32Scanner.GetDirectorySizeFast(oldDir.FullName, ct);
                if (sz >= 10 * 1024 * 1024)
                {
                    items.Add(new CleanupCandidate
                    {
                        Id = $"gh-old-{oldDir.Name}",
                        GroupName = "旧版本残留",
                        Title = $"GitHub Desktop 旧版本 ({oldDir.Name})",
                        TargetPath = oldDir.FullName,
                        SizeBytes = sz,
                        LastWriteText = oldDir.LastWriteTime.ToString("yyyy-MM-dd"),
                        SafetyLevel = CleanupSafetyLevel.Safe,
                        ActionKind = CleanupActionKind.RemoveDirectory,
                        GuardProcessKeyword = oldDir.Name,
                        IsSelected = true,
                        Description = $"已自动保留最新版本 {appDirs[0].Name}，清理历史旧版副本"
                    });
                }
            }

            string ghPkg = Path.Combine(ghRoot, "packages");
            if (Directory.Exists(ghPkg))
            {
                long nupkgBytes = Directory.GetFiles(ghPkg, "*.nupkg").Sum(f => new FileInfo(f).Length);
                if (nupkgBytes >= 10 * 1024 * 1024)
                {
                    items.Add(new CleanupCandidate
                    {
                        Id = "gh-nupkg",
                        GroupName = "旧版本残留",
                        Title = "GitHub Desktop 更新包缓存 (*.nupkg)",
                        TargetPath = ghPkg,
                        FilePattern = "*.nupkg",
                        SizeBytes = nupkgBytes,
                        LastWriteText = SafeDirDate(ghPkg),
                        SafetyLevel = CleanupSafetyLevel.Safe,
                        ActionKind = CleanupActionKind.RemoveMatchingFiles,
                        IsSelected = true,
                        Description = "仅清理 .nupkg 安装包缓存，保留 RELEASES 索引文件"
                    });
                }
            }
        }

        // 5. Smart old-version detection: .codex standalone releases (keep newest, never touch sessions/sqlite!)
        string codexRelDir = Path.Combine(UserProfile, ".codex", "packages", "standalone", "releases");
        if (Directory.Exists(codexRelDir))
        {
            var relDirs = Directory.GetDirectories(codexRelDir)
                .Select(d => new DirectoryInfo(d))
                .OrderByDescending(d => d.LastWriteTimeUtc)
                .ThenByDescending(d => d.Name)
                .ToList();

            foreach (var oldRel in relDirs.Skip(1))
            {
                long sz = Win32Scanner.GetDirectorySizeFast(oldRel.FullName, ct);
                if (sz >= 10 * 1024 * 1024)
                {
                    items.Add(new CleanupCandidate
                    {
                        Id = $"codex-old-{oldRel.Name}",
                        GroupName = "旧版本残留",
                        Title = $"Codex 旧版本二进制 ({oldRel.Name})",
                        TargetPath = oldRel.FullName,
                        SizeBytes = sz,
                        LastWriteText = oldRel.LastWriteTime.ToString("yyyy-MM-dd"),
                        SafetyLevel = CleanupSafetyLevel.Safe,
                        ActionKind = CleanupActionKind.RemoveDirectory,
                        GuardProcessKeyword = oldRel.Name,
                        IsSelected = true,
                        Description = $"已自动保留最新版本 {relDirs[0].Name} 及所有历史会话/数据库"
                    });
                }
            }
        }

        // 6. [Confirm tier - unchecked by default] Playwright browser cache
        string pwDir = Path.Combine(LocalAppData, "ms-playwright");
        if (Directory.Exists(pwDir))
        {
            long sz = Win32Scanner.GetDirectorySizeFast(pwDir, ct);
            if (sz >= 10 * 1024 * 1024)
            {
                items.Add(new CleanupCandidate
                {
                    Id = "ms-playwright",
                    GroupName = "需确认项",
                    Title = "Playwright 浏览器测试缓存 (ms-playwright)",
                    TargetPath = pwDir,
                    SizeBytes = sz,
                    LastWriteText = SafeDirDate(pwDir),
                    SafetyLevel = CleanupSafetyLevel.Confirm,
                    ActionKind = CleanupActionKind.RemoveDirectory,
                    GuardProcessKeyword = "ms-playwright",
                    IsSelected = false,
                    Description = "自动化测试浏览器内核，近期不跑 Playwright 测试可安全删除，后续可随时重下"
                });
            }
        }

        // 7. [Confirm tier - unchecked by default] Recycle Bin
        progress?.Report("正在检查回收站容量...");
        var (rbItems, rbBytes) = Win32Scanner.QueryRecycleBin();
        if (rbBytes > 0 || rbItems > 0)
        {
            items.Add(new CleanupCandidate
            {
                Id = "recycle-bin",
                GroupName = "需确认项",
                Title = $"系统回收站（共 {rbItems} 项）",
                TargetPath = "回收站",
                SizeBytes = rbBytes,
                LastWriteText = "实时",
                SafetyLevel = CleanupSafetyLevel.Confirm,
                ActionKind = CleanupActionKind.EmptyRecycleBin,
                IsSelected = false,
                Description = "请先确认回收站内无误删文件后再勾选清空"
            });
        }

        // 8. [Confirm tier] Uninstalled Qoder leftovers (only if Programs\Qoder is gone!)
        if (!Directory.Exists(Path.Combine(LocalAppData, "Programs", "Qoder")))
        {
            foreach (var qPath in new[]
            {
                Path.Combine(UserProfile, ".qoder"),
                Path.Combine(UserProfile, ".qodersec"),
                Path.Combine(RoamingAppData, "com.qoder.app.stable")
            })
            {
                if (!Directory.Exists(qPath)) continue;
                long sz = Win32Scanner.GetDirectorySizeFast(qPath, ct);
                if (sz >= MinThreshold)
                {
                    items.Add(new CleanupCandidate
                    {
                        Id = $"qoder-leftover-{Path.GetFileName(qPath)}",
                        GroupName = "已卸载软件残留",
                        Title = $"Qoder 卸载残留 ({Path.GetFileName(qPath)})",
                        TargetPath = qPath,
                        SizeBytes = sz,
                        LastWriteText = SafeDirDate(qPath),
                        SafetyLevel = CleanupSafetyLevel.Confirm,
                        ActionKind = CleanupActionKind.RemoveDirectory,
                        GuardProcessKeyword = "qoder",
                        IsSelected = false,
                        Description = "检测到主程序已卸载，但配置/插件目录仍残留"
                    });
                }
            }
        }

        // 9. [AdminOnly - unchecked by default] DISM WinSxS component cleanup
        items.Add(new CleanupCandidate
        {
            Id = "dism-winsxs",
            GroupName = "系统深度清理 (管理员)",
            Title = "Windows 更新旧组件清理 (DISM /StartComponentCleanup)",
            TargetPath = @"C:\Windows\WinSxS",
            SizeBytes = 0,
            LastWriteText = "官方安全维护",
            SafetyLevel = CleanupSafetyLevel.AdminOnly,
            ActionKind = CleanupActionKind.DismComponentCleanup,
            IsSelected = false,
            Description = "微软官方安全清理过期的系统更新组件备份（不影响 Windows Update 与 Defender，需管理员权限，耗时约 1-3 分钟）"
        });

        return items;
    }

    public static CleanupExecutionReport ExecuteCleanup(
        IEnumerable<CleanupCandidate> selectedItems,
        IProgress<string>? progress)
    {
        var list = selectedItems.Where(i => i.IsSelected).ToList();
        long cBefore = GetDriveFree("C");
        long dBefore = GetDriveFree("D");
        var lines = new List<string>
        {
            $"清理前 C 盘可用: {SizeFormatter.FormatBytes(cBefore)} | D 盘可用: {SizeFormatter.FormatBytes(dBefore)}"
        };

        var runningPaths = GetRunningProcessPaths();
        long totalFreed = 0;

        foreach (var item in list)
        {
            progress?.Report($"正在处理：{item.Title}...");

            // Process guard check
            if (!string.IsNullOrWhiteSpace(item.GuardProcessKeyword) &&
                runningPaths.Any(p => p.Contains(item.GuardProcessKeyword, StringComparison.OrdinalIgnoreCase)))
            {
                item.ResultText = "已跳过（检测到相关进程正在运行）";
                lines.Add($"[SKIP] {item.Title}: 进程占用中");
                continue;
            }

            if (item.ActionKind == CleanupActionKind.EmptyRecycleBin)
            {
                long before = item.SizeBytes;
                bool ok = Win32Scanner.EmptyRecycleBin();
                var (_, after) = Win32Scanner.QueryRecycleBin();
                long freed = Math.Max(0, before - after);
                totalFreed += freed;
                item.SizeBytes = after;
                item.ResultText = ok ? $"已释放 {SizeFormatter.FormatBytes(freed)}" : "部分项目未能清空";
                lines.Add($"[OK] {item.Title}: 释放 {SizeFormatter.FormatBytes(freed)}");
                continue;
            }

            if (item.ActionKind == CleanupActionKind.DismComponentCleanup)
            {
                if (!SystemDiagnosticsService.IsAdministrator())
                {
                    item.ResultText = "跳过（需以管理员身份运行）";
                    lines.Add($"[SKIP] {item.Title}: 非管理员权限");
                    continue;
                }
                var (code, output) = SystemDiagnosticsService.RunCommand(
                    "dism.exe",
                    "/Online /Cleanup-Image /StartComponentCleanup",
                    timeoutMs: 300000);
                item.ResultText = code == 0 ? "DISM 清理完成" : $"返回码 {code}";
                lines.Add($"[DISM] ExitCode={code} | {output.Trim().Replace("\r", " ").Replace("\n", " ")}");
                continue;
            }

            long beforeBytes = Win32Scanner.GetDirectorySizeFast(item.TargetPath);
            try
            {
                switch (item.ActionKind)
                {
                    case CleanupActionKind.CleanDirectoryContents:
                        CleanDirectoryContentsSafe(item.TargetPath);
                        break;
                    case CleanupActionKind.RemoveDirectory:
                        DeleteDirectorySafe(item.TargetPath);
                        break;
                    case CleanupActionKind.RemoveMatchingFiles:
                        DeleteMatchingFilesSafe(item.TargetPath, item.FilePattern);
                        break;
                }
            }
            catch { }

            long afterBytes = Directory.Exists(item.TargetPath) ? Win32Scanner.GetDirectorySizeFast(item.TargetPath) : 0;
            long delta = Math.Max(0, beforeBytes - afterBytes);
            totalFreed += delta;
            item.SizeBytes = afterBytes;
            item.ResultText = $"已释放 {SizeFormatter.FormatBytes(delta)}";
            lines.Add($"[OK] {item.Title} ({item.TargetPath}): {SizeFormatter.FormatBytes(beforeBytes)} -> {SizeFormatter.FormatBytes(afterBytes)} (释放 {SizeFormatter.FormatBytes(delta)})");
        }

        long cAfter = GetDriveFree("C");
        long dAfter = GetDriveFree("D");
        lines.Add($"清理后 C 盘可用: {SizeFormatter.FormatBytes(cAfter)} (净变化 {SignedBytes(cAfter - cBefore)})");
        lines.Add($"清理后 D 盘可用: {SizeFormatter.FormatBytes(dAfter)} (净变化 {SignedBytes(dAfter - dBefore)})");
        string logPath = BackupService.WriteCleanupLog("DiskGuard 安全清理报告", lines);

        return new CleanupExecutionReport
        {
            CFreeBefore = cBefore,
            CFreeAfter = cAfter,
            DFreeBefore = dBefore,
            DFreeAfter = dAfter,
            ReportedFreedBytes = totalFreed,
            LogFilePath = logPath,
            Lines = lines
        };
    }

    public static List<DevCacheVarItem> GetDevCacheItems(string targetBaseDir = @"D:\DevCache")
    {
        var specs = new (string VarName, string Label, string SubDir)[]
        {
            ("GOCACHE", "Go 编译缓存", "go-build"),
            ("NPM_CONFIG_CACHE", "npm 包缓存", "npm-cache"),
            ("UV_CACHE_DIR", "uv (Python) 缓存", "uv-cache"),
            ("PIP_CACHE_DIR", "pip (Python) 缓存", "pip-cache"),
            ("NUGET_PACKAGES", "NuGet (.NET) 包缓存", "nuget-packages"),
            ("PLAYWRIGHT_BROWSERS_PATH", "Playwright 浏览器缓存", "ms-playwright"),
        };

        var result = new List<DevCacheVarItem>();
        foreach (var s in specs)
        {
            string cur = Environment.GetEnvironmentVariable(s.VarName, EnvironmentVariableTarget.User) ?? "";
            bool alreadyOffC = !string.IsNullOrWhiteSpace(cur) && !cur.StartsWith("C:", StringComparison.OrdinalIgnoreCase);
            result.Add(new DevCacheVarItem
            {
                VarName = s.VarName,
                ToolLabel = s.Label,
                CurrentValue = cur,
                TargetValue = Path.Combine(targetBaseDir, s.SubDir),
                IsSelected = !alreadyOffC
            });
        }
        return result;
    }

    public static (bool Success, string Message, string BackupFolder) ApplyDevCacheMigration(IEnumerable<DevCacheVarItem> items)
    {
        var selected = items.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
            return (false, "请先勾选至少一项要迁移的开发缓存环境变量。", "");

        var origMap = new Dictionary<string, string?>();
        foreach (var it in selected)
            origMap[it.VarName] = Environment.GetEnvironmentVariable(it.VarName, EnvironmentVariableTarget.User);

        string backupFolder = BackupService.CreateConfigBackup("env_migration", new BackupManifest
        {
            ActionSummary = $"迁移 {selected.Count} 项开发缓存环境变量",
            DetailsText = string.Join(", ", selected.Select(s => $"{s.VarName}={s.TargetValue}")),
            OriginalEnvVars = origMap
        });

        foreach (var it in selected)
        {
            Directory.CreateDirectory(it.TargetValue);
            Environment.SetEnvironmentVariable(it.VarName, it.TargetValue, EnvironmentVariableTarget.User);
            it.CurrentValue = it.TargetValue;
            it.IsSelected = false;
        }

        return (true, $"已备份原环境变量并成功配置 {selected.Count} 项至目标目录（新打开的终端与 IDE 立即生效）。", backupFolder);
    }

    public static (bool Success, string Message, string BackupFolder) SaveWslConfig(int memoryGB, int swapGB, bool autoReclaim)
    {
        string wslPath = Path.Combine(UserProfile, ".wslconfig");
        bool existed = File.Exists(wslPath);

        string backupFolder = BackupService.CreateConfigBackup("wslconfig", new BackupManifest
        {
            ActionSummary = $"配置 WSL2 内存上限 ({memoryGB}GB / Swap {swapGB}GB)",
            DetailsText = $"路径: {wslPath} | 自动回收: {(autoReclaim ? "gradual" : "disabled")}",
            WslConfigExistedBefore = existed
        });

        var sb = new StringBuilder();
        sb.AppendLine($"# Managed by DiskGuard ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine("[wsl2]");
        sb.AppendLine($"memory={memoryGB}GB");
        sb.AppendLine($"swap={swapGB}GB");
        if (autoReclaim)
        {
            sb.AppendLine();
            sb.AppendLine("[experimental]");
            sb.AppendLine("autoMemoryReclaim=gradual");
        }

        // CRITICAL: WSL2 requires UTF-8 WITHOUT BOM!
        File.WriteAllText(wslPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return (true, $"已备份并写入 {wslPath}（UTF-8 无 BOM）。重启 WSL（点击“关闭 WSL”）后正式生效。", backupFolder);
    }

    public static (bool Success, string Message, string BackupFolder) ApplyAcPowerAndGameDvr(
        bool disableUsbSuspendAc,
        bool moderatePcieAc,
        bool disableGameDvr,
        SystemSnapshot current)
    {
        string backupFolder = BackupService.CreateConfigBackup("power_gamedvr", new BackupManifest
        {
            ActionSummary = "调整交流插电防卡顿电源参数与 GameDVR",
            DetailsText = $"AC USB暂停={(disableUsbSuspendAc ? "关闭" : "开启")} | AC PCIe={(moderatePcieAc ? "中等" : "最大省电")} | GameDVR={(disableGameDvr ? "关闭" : "开启")}",
            OriginalUsbSuspendAc = current.UsbSuspendAc,
            OriginalPcieAspmAc = current.PcieAspmAc,
            OriginalGameDvrEnabled = current.GameDvrEnabled
        });

        int usbVal = disableUsbSuspendAc ? 0 : 1;
        int pcieVal = moderatePcieAc ? 1 : 2;
        SystemDiagnosticsService.RunCommand("powercfg.exe",
            $"/setacvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 {usbVal}");
        SystemDiagnosticsService.RunCommand("powercfg.exe",
            $"/setacvalueindex SCHEME_CURRENT 501a4d13-42af-4429-9fd1-a8218c268e20 ee12f906-d277-404b-b6da-e5fa1a576df5 {pcieVal}");
        SystemDiagnosticsService.RunCommand("powercfg.exe", "/setactive SCHEME_CURRENT");

        int gdvrVal = disableGameDvr ? 0 : 1;
        using (var k1 = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore"))
            k1.SetValue("GameDVR_Enabled", gdvrVal, RegistryValueKind.DWord);
        using (var k2 = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR"))
            k2.SetValue("AppCaptureEnabled", gdvrVal, RegistryValueKind.DWord);

        return (true, "已备份原设置并即时生效（电池直流 DC 省电策略保持原样未动）。", backupFolder);
    }

    public static (bool Success, string Message) EnableNtfsTrim()
    {
        if (!SystemDiagnosticsService.IsAdministrator())
            return (false, "开启 NTFS SSD TRIM 需要管理员权限，请先点击右上角“以管理员重启”。");
        var (code, output) = SystemDiagnosticsService.RunCommand("fsutil.exe", "behavior set DisableDeleteNotify 0");
        return code == 0
            ? (true, "NTFS SSD TRIM 已成功开启并立即生效！")
            : (false, $"开启失败：{output}");
    }

    private static bool LooksLikeSafeUpdaterCache(string dir)
    {
        try
        {
            var entries = Directory.GetFileSystemEntries(dir);
            if (entries.Length == 0) return false;
            foreach (var e in entries)
            {
                string n = Path.GetFileName(e).ToLowerInvariant();
                if (n is "pending" or "installer.exe" or "current.blockmap" or "update.exe" or "releases" or "temp")
                    return true;
                if (n.EndsWith(".exe") || n.EndsWith(".nupkg") || n.EndsWith(".blockmap"))
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    private static void CleanDirectoryContentsSafe(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var entry in Directory.GetFileSystemEntries(dir))
        {
            try
            {
                var attr = File.GetAttributes(entry);
                if ((attr & FileAttributes.ReparsePoint) != 0) continue; // Never follow symlinks!
                if ((attr & FileAttributes.Directory) != 0)
                    DeleteDirectorySafe(entry);
                else
                {
                    File.SetAttributes(entry, FileAttributes.Normal);
                    File.Delete(entry);
                }
            }
            catch { /* Safely skip locked files */ }
        }
    }

    private static void DeleteDirectorySafe(string dir)
    {
        if (!Directory.Exists(dir)) return;
        try
        {
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return;
        }
        catch { return; }

        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch { }
        }
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            DeleteDirectorySafe(sub);
        }
        try { Directory.Delete(dir, false); } catch { }
    }

    private static void DeleteMatchingFilesSafe(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var file in Directory.EnumerateFiles(dir, pattern))
        {
            try
            {
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            catch { }
        }
    }

    private static List<string> GetRunningProcessPaths()
    {
        var paths = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string? fn = p.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(fn)) paths.Add(fn);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return paths;
    }

    private static long GetDriveFree(string letter)
    {
        try
        {
            var di = new DriveInfo(letter);
            return di.IsReady ? di.AvailableFreeSpace : 0;
        }
        catch { return 0; }
    }

    private static string SafeDirDate(string path)
    {
        try { return Directory.GetLastWriteTime(path).ToString("yyyy-MM-dd"); }
        catch { return "-"; }
    }

    private static string SignedBytes(long delta) =>
        delta >= 0 ? $"+{SizeFormatter.FormatBytes(delta)}" : $"-{SizeFormatter.FormatBytes(-delta)}";
}
