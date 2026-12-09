using System.IO;
using System.Text;
using System.Text.Json;
using DiskGuard.Models;
using Microsoft.Win32;

namespace DiskGuard.Services;

public sealed class BackupManifest
{
    public string Timestamp { get; set; } = "";
    public string ActionSummary { get; set; } = "";
    public string DetailsText { get; set; } = "";
    public Dictionary<string, string?>? OriginalEnvVars { get; set; }
    public bool? WslConfigExistedBefore { get; set; }
    public int? OriginalUsbSuspendAc { get; set; }
    public int? OriginalPcieAspmAc { get; set; }
    public bool? OriginalGameDvrEnabled { get; set; }
}

public static class BackupService
{
    public static string BackupRoot
    {
        get
        {
            string preferred = Directory.Exists(@"D:\")
                ? @"D:\DiskGuardBackups"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "DiskGuardBackups");
            Directory.CreateDirectory(preferred);
            return preferred;
        }
    }

    public static string LogsDir
    {
        get
        {
            string dir = Path.Combine(BackupRoot, "logs");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string CreateConfigBackup(string tag, BackupManifest manifest)
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string folder = Path.Combine(BackupRoot, $"{stamp}_{tag}");
        Directory.CreateDirectory(folder);

        manifest.Timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

        // Export registry snapshots
        SystemDiagnosticsService.RunCommand("reg.exe", $"export \"HKCU\\Environment\" \"{Path.Combine(folder, "HKCU_Environment.reg")}\" /y");
        SystemDiagnosticsService.RunCommand("reg.exe", $"export \"HKCU\\System\\GameConfigStore\" \"{Path.Combine(folder, "HKCU_GameConfigStore.reg")}\" /y");

        // Backup .wslconfig if present
        string wslPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");
        if (File.Exists(wslPath))
        {
            File.Copy(wslPath, Path.Combine(folder, "wslconfig.bak"), overwrite: true);
        }

        string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(folder, "manifest.json"), json, new UTF8Encoding(true));
        return folder;
    }

    public static string WriteCleanupLog(string title, IEnumerable<string> lines)
    {
        string file = Path.Combine(LogsDir, $"cleanup_{DateTime.Now:yyyyMMdd_HHmmss}.log");
        var sb = new StringBuilder();
        sb.AppendLine($"=== {title} ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        foreach (var l in lines) sb.AppendLine(l);
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
        return file;
    }

    public static List<BackupSnapshotItem> ListBackups()
    {
        var items = new List<BackupSnapshotItem>();
        if (!Directory.Exists(BackupRoot)) return items;

        foreach (var dir in Directory.GetDirectories(BackupRoot).OrderByDescending(d => d))
        {
            string name = Path.GetFileName(dir);
            if (name.Equals("logs", StringComparison.OrdinalIgnoreCase)) continue;

            string manifestPath = Path.Combine(dir, "manifest.json");
            if (File.Exists(manifestPath))
            {
                try
                {
                    var m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath));
                    if (m != null)
                    {
                        items.Add(new BackupSnapshotItem
                        {
                            Timestamp = m.Timestamp,
                            FolderPath = dir,
                            ActionSummary = m.ActionSummary,
                            DetailsText = m.DetailsText,
                            CanRestore = true
                        });
                    }
                }
                catch { }
            }
        }
        return items;
    }

    public static (bool Success, string Message) RestoreSnapshot(string backupFolder)
    {
        string manifestPath = Path.Combine(backupFolder, "manifest.json");
        if (!File.Exists(manifestPath))
            return (false, "未找到备份清单 manifest.json");

        try
        {
            var m = JsonSerializer.Deserialize<BackupManifest>(File.ReadAllText(manifestPath));
            if (m == null) return (false, "备份清单解析失败");

            var actions = new List<string>();

            // 1. Restore User Environment variables
            if (m.OriginalEnvVars != null)
            {
                foreach (var kv in m.OriginalEnvVars)
                {
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value, EnvironmentVariableTarget.User);
                    actions.Add($"环境变量 {kv.Key} 已还原为: {(kv.Value ?? "(未设置)")}");
                }
            }

            // 2. Restore .wslconfig
            if (m.WslConfigExistedBefore.HasValue)
            {
                string wslPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig");
                string bakPath = Path.Combine(backupFolder, "wslconfig.bak");
                if (m.WslConfigExistedBefore.Value && File.Exists(bakPath))
                {
                    File.Copy(bakPath, wslPath, overwrite: true);
                    actions.Add("已从备份恢复 .wslconfig");
                }
                else if (!m.WslConfigExistedBefore.Value && File.Exists(wslPath))
                {
                    File.Delete(wslPath);
                    actions.Add("已删除新建的 .wslconfig（备份前该文件不存在）");
                }
            }

            // 3. Restore AC Power settings
            if (m.OriginalUsbSuspendAc.HasValue || m.OriginalPcieAspmAc.HasValue)
            {
                if (m.OriginalUsbSuspendAc.HasValue)
                {
                    SystemDiagnosticsService.RunCommand("powercfg.exe",
                        $"/setacvalueindex SCHEME_CURRENT 2a737441-1930-4402-8d77-b2bebba308a3 48e6b7a6-50f5-4782-a5d4-53bb8f07e226 {m.OriginalUsbSuspendAc.Value}");
                    actions.Add($"交流插电 USB 选择性暂停已还原为 {m.OriginalUsbSuspendAc.Value}");
                }
                if (m.OriginalPcieAspmAc.HasValue)
                {
                    SystemDiagnosticsService.RunCommand("powercfg.exe",
                        $"/setacvalueindex SCHEME_CURRENT 501a4d13-42af-4429-9fd1-a8218c268e20 ee12f906-d277-404b-b6da-e5fa1a576df5 {m.OriginalPcieAspmAc.Value}");
                    actions.Add($"交流插电 PCIe ASPM 已还原为 {m.OriginalPcieAspmAc.Value}");
                }
                SystemDiagnosticsService.RunCommand("powercfg.exe", "/setactive SCHEME_CURRENT");
            }

            // 4. Restore GameDVR
            if (m.OriginalGameDvrEnabled.HasValue)
            {
                int val = m.OriginalGameDvrEnabled.Value ? 1 : 0;
                using var k1 = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore");
                k1.SetValue("GameDVR_Enabled", val, RegistryValueKind.DWord);
                using var k2 = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR");
                k2.SetValue("AppCaptureEnabled", val, RegistryValueKind.DWord);
                actions.Add($"GameDVR_Enabled 已还原为 {val}");
            }

            if (actions.Count == 0)
                return (true, "该备份为只读记录，无需回退系统配置。");

            return (true, "还原成功：\n• " + string.Join("\n• ", actions));
        }
        catch (Exception ex)
        {
            return (false, $"还原失败：{ex.Message}");
        }
    }
}
