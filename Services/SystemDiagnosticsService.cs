using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using DiskGuard.Models;
using Microsoft.Win32;

namespace DiskGuard.Services;

public static class SystemDiagnosticsService
{
    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool RestartAsAdministrator()
    {
        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath)) return false;
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void OpenInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            }
            else if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            }
        }
        catch { }
    }

    public static SystemSnapshot CollectSnapshot()
    {
        bool isAdmin = IsAdministrator();

        // 1. Drives
        var drives = new List<DriveHealthItem>();
        foreach (var d in DriveInfo.GetDrives())
        {
            if (d.DriveType != DriveType.Fixed || !d.IsReady) continue;
            drives.Add(new DriveHealthItem
            {
                DriveLetter = d.Name.TrimEnd('\\').TrimEnd(':'),
                VolumeLabel = d.VolumeLabel,
                TotalBytes = d.TotalSize,
                FreeBytes = d.AvailableFreeSpace
            });
        }

        // 2. Memory (GlobalMemoryStatusEx)
        var mem = new Win32Scanner.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Win32Scanner.MEMORYSTATUSEX>() };
        double ramTotalGB = 0, ramFreeGB = 0, commitTotalGB = 0, commitUsedGB = 0;
        if (Win32Scanner.GlobalMemoryStatusEx(ref mem))
        {
            ramTotalGB = mem.ullTotalPhys / (1024.0 * 1024 * 1024);
            ramFreeGB = mem.ullAvailPhys / (1024.0 * 1024 * 1024);
            commitTotalGB = mem.ullTotalPageFile / (1024.0 * 1024 * 1024);
            commitUsedGB = (mem.ullTotalPageFile - mem.ullAvailPageFile) / (1024.0 * 1024 * 1024);
        }

        // 3. Key processes
        var keyProcesses = CollectKeyProcesses();

        // 4. Drivers from Registry (instant, zero WMI/NuGet overhead)
        var drivers = ReadCoreDriversFromRegistry();

        // 5. TRIM status
        bool? trimEnabled = QueryNtfsTrim();

        // 6. SMART (Admin only)
        var (smartSummary, smartWarn) = isAdmin
            ? QueryNvmeSmartAdmin()
            : ("需管理员权限读取 NVMe 温度与寿命（点击右上角“以管理员重启”即可查看）", false);

        // 7. Power AC/DC USB & PCIe
        var (usbAc, usbDc) = QueryPowerSetting(
            "2a737441-1930-4402-8d77-b2bebba308a3",
            "48e6b7a6-50f5-4782-a5d4-53bb8f07e226");
        var (pcieAc, pcieDc) = QueryPowerSetting(
            "501a4d13-42af-4429-9fd1-a8218c268e20",
            "ee12f906-d277-404b-b6da-e5fa1a576df5");

        // 8. GameDVR
        bool gameDvr = ReadGameDvrEnabled();

        // 9. .wslconfig
        string wslPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");
        bool wslExists = File.Exists(wslPath);
        string wslText = "";
        if (wslExists)
        {
            try { wslText = File.ReadAllText(wslPath); } catch { }
        }

        // 10. Defender (strictly read-only status check)
        bool defenderOk = CheckDefenderRunning();

        return new SystemSnapshot
        {
            IsAdmin = isAdmin,
            Drives = drives,
            RamTotalGB = ramTotalGB,
            RamFreeGB = ramFreeGB,
            CommitTotalGB = commitTotalGB,
            CommitUsedGB = commitUsedGB,
            KeyProcesses = keyProcesses,
            Drivers = drivers,
            NtfsTrimEnabled = trimEnabled,
            SmartSummary = smartSummary,
            SmartIsWarning = smartWarn,
            DefenderRealTimeEnabled = defenderOk,
            DefenderNote = defenderOk ? "Windows Defender 实时保护正常运行（本工具绝不关闭安全组件）" : "未检测到 WinDefend 运行，请在 Windows 安全中心核查",
            UsbSuspendAc = usbAc,
            UsbSuspendDc = usbDc,
            PcieAspmAc = pcieAc,
            PcieAspmDc = pcieDc,
            GameDvrEnabled = gameDvr,
            WslConfigExists = wslExists,
            WslConfigText = wslText
        };
    }

    private static List<ProcessMetricItem> CollectKeyProcesses()
    {
        var list = new List<ProcessMetricItem>();
        var targets = new (string ProcName, string DisplayName, double WarnPrivateMB, string WarnMsg, string OkMsg)[]
        {
            ("dwm", "dwm.exe (桌面窗口管理器)", 900, "私有内存偏高，留意核显驱动是否泄漏", "正常"),
            ("vmmemWSL", "vmmemWSL (Docker / WSL2)", 5120, "占用超过 5 GB，建议检查 .wslconfig 限额", "已受控"),
            ("chrome", "Chrome 浏览器", 3072, "内存较高，可精简重复扩展或关闭闲置标签", "正常"),
            ("msedge", "Edge 浏览器", 2560, "内存较高，可检查休眠标签与扩展", "正常"),
        };

        foreach (var t in targets)
        {
            var procs = Process.GetProcessesByName(t.ProcName);
            if (procs.Length == 0) continue;
            long ws = 0, pm = 0;
            foreach (var p in procs)
            {
                try { ws += p.WorkingSet64; pm += p.PrivateMemorySize64; } catch { }
                finally { p.Dispose(); }
            }
            double wsMB = ws / (1024.0 * 1024);
            double pmMB = pm / (1024.0 * 1024);
            bool warn = pmMB >= t.WarnPrivateMB;
            list.Add(new ProcessMetricItem
            {
                Name = t.DisplayName,
                ProcessCount = procs.Length,
                WorkingSetMB = wsMB,
                PrivateMB = pmMB,
                IsWarning = warn,
                StatusNote = warn ? t.WarnMsg : t.OkMsg
            });
        }
        return list;
    }

    private static List<DriverStatusItem> ReadCoreDriversFromRegistry()
    {
        var results = new List<DriverStatusItem>();
        ReadClassDrivers(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}", "显卡驱动", results, filterVirtual: true);
        ReadClassDrivers(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}", "网卡驱动", results, filterVirtual: true);
        return results;
    }

    private static void ReadClassDrivers(string regPath, string category, List<DriverStatusItem> list, bool filterVirtual)
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(regPath);
            if (root == null) return;
            foreach (string subName in root.GetSubKeyNames())
            {
                if (!Regex.IsMatch(subName, @"^\d{4}$")) continue;
                using var sub = root.OpenSubKey(subName);
                if (sub == null) continue;
                string desc = sub.GetValue("DriverDesc")?.ToString() ?? "";
                string ver = sub.GetValue("DriverVersion")?.ToString() ?? "";
                string dateStr = sub.GetValue("DriverDate")?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(desc) || string.IsNullOrWhiteSpace(ver)) continue;
                if (filterVirtual && Regex.IsMatch(desc, @"WAN Miniport|Hyper-V|Bluetooth|Virtual|Kernel Debug|TAP-|Wintun|Microsoft Basic|Loopback", RegexOptions.IgnoreCase))
                    continue;

                bool outdated = false;
                if (DateTime.TryParse(dateStr, out var dt))
                {
                    outdated = (DateTime.Now - dt).TotalDays > 540; // > 18 months
                    dateStr = dt.ToString("yyyy-MM-dd");
                }

                list.Add(new DriverStatusItem
                {
                    Category = category,
                    DeviceName = desc,
                    DriverVersion = ver,
                    DriverDate = dateStr,
                    IsOutdated = outdated
                });
            }
        }
        catch { }
    }

    public static bool? QueryNtfsTrim()
    {
        var (_, stdout) = RunCommand("fsutil.exe", "behavior query DisableDeleteNotify");
        var m = Regex.Match(stdout, @"NTFS\s+DisableDeleteNotify\s*=\s*(\d)");
        if (m.Success) return m.Groups[1].Value == "0";
        return null;
    }

    private static (int? Ac, int? Dc) QueryPowerSetting(string subgroupGuid, string settingGuid)
    {
        var (_, stdout) = RunCommand("powercfg.exe", $"/q SCHEME_CURRENT {subgroupGuid} {settingGuid}");
        int? ac = null, dc = null;
        var acMatch = Regex.Match(stdout, @"(?:Current AC Power Setting Index|当前交流电源设置索引)\s*:\s*0x([0-9a-fA-F]+)");
        var dcMatch = Regex.Match(stdout, @"(?:Current DC Power Setting Index|当前直流电源设置索引)\s*:\s*0x([0-9a-fA-F]+)");
        if (acMatch.Success) ac = Convert.ToInt32(acMatch.Groups[1].Value, 16);
        if (dcMatch.Success) dc = Convert.ToInt32(dcMatch.Groups[1].Value, 16);
        return (ac, dc);
    }

    private static bool ReadGameDvrEnabled()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore");
            var v = k?.GetValue("GameDVR_Enabled");
            return v != null && Convert.ToInt32(v) == 1;
        }
        catch { return false; }
    }

    private static bool CheckDefenderRunning()
    {
        try
        {
            return Process.GetProcessesByName("MsMpEng").Length > 0;
        }
        catch { return true; }
    }

    private static (string Summary, bool IsWarning) QueryNvmeSmartAdmin()
    {
        string ps = @"Get-PhysicalDisk | ForEach-Object { $r = $_ | Get-StorageReliabilityCounter -ErrorAction SilentlyContinue; if($r){ Write-Output ""$($_.FriendlyName)|$($_.HealthStatus)|$($r.Temperature)|$($r.TemperatureMax)|$($r.Wear)|$($r.ReadErrorsTotal)|$($r.WriteErrorsTotal)"" } }";
        var (_, stdout) = RunCommand("powershell.exe", $"-NoProfile -Command \"{ps}\"", timeoutMs: 8000);
        var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
            return ("未获取到 NVMe SMART 详细计数", false);

        var parts = lines[0].Split('|');
        if (parts.Length >= 7)
        {
            string disk = parts[0];
            string health = parts[1];
            int.TryParse(parts[2], out int temp);
            int.TryParse(parts[3], out int tempMax);
            int.TryParse(parts[4], out int wear);
            bool warn = !health.Equals("Healthy", StringComparison.OrdinalIgnoreCase) || (temp > 0 && temp >= 65) || wear >= 70;
            string tempText = temp > 0 ? $"{temp}°C (阈值 {tempMax}°C)" : "未上报";
            return ($"{disk} · 健康度: {health} · 温度: {tempText} · 磨损: {wear}%", warn);
        }
        return (lines[0], false);
    }

    public static (int ExitCode, string Output) RunCommand(string fileName, string arguments, int timeoutMs = 10000)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p == null) return (-1, "");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return (-2, "Timeout");
            }
            return (p.ExitCode, string.IsNullOrWhiteSpace(stdout) ? stderr : stdout);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
