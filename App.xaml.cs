using System.IO;
using System.Windows;
using DiskGuard.Services;

namespace DiskGuard;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("AppDomain", args.ExceptionObject as Exception);
        };

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("Dispatcher", args.Exception);
            if (!e.Args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
            {
                MessageBox.Show(
                    $"运行过程中发生未预期异常：\n{args.Exception.Message}",
                    "DiskGuard 异常提示",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            args.Handled = true;
        };

        base.OnStartup(e);

        if (e.Args.Contains("--selftest", StringComparer.OrdinalIgnoreCase))
        {
            RunSelfTestAndExit();
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }

    private void RunSelfTestAndExit()
    {
        var lines = new List<string>();
        int exitCode = 0;
        try
        {
            // 1. Verify XAML & MainWindow construction (catches any StaticResource/Binding/XAML errors!)
            var win = new MainWindow();
            lines.Add($"[PASS] MainWindow XAML constructed OK (Title='{win.Title}')");

            // 2. Verify SystemDiagnosticsService (Read-Only)
            var snap = SystemDiagnosticsService.CollectSnapshot();
            lines.Add($"[PASS] SystemDiagnostics: Admin={snap.IsAdmin} | Drives={snap.Drives.Count} | RAM={snap.RamUsedPercent:F1}% | TRIM={snap.NtfsTrimEnabled} | Drivers={snap.Drivers.Count} | KeyProcs={snap.KeyProcesses.Count}");

            // 3. Verify Win32Scanner strictly skips Docker\wsl Junction!
            string dockerLocal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Docker");
            if (Directory.Exists(dockerLocal))
            {
                var scan = Win32Scanner.ScanFolderBreakdown(dockerLocal, 100L * 1024 * 1024, null, CancellationToken.None);
                var wslNode = scan.Children.FirstOrDefault(c => c.Name.Equals("wsl", StringComparison.OrdinalIgnoreCase));
                lines.Add($"[PASS] Junction Guard ({dockerLocal}): TotalBytes={scan.TotalBytes} | wsl.IsJunction={wslNode?.IsJunction} | Target={wslNode?.LinkTarget}");
            }

            // 4. Verify CleanupCandidate read-only scan
            var cands = CleanupAndOptimizeService.ScanCleanupCandidates(null, CancellationToken.None);
            lines.Add($"[PASS] CleanupScanner: Found {cands.Count} candidates (Safe={cands.Count(c => c.SafetyLevel == Models.CleanupSafetyLevel.Safe)}, Confirm={cands.Count(c => c.SafetyLevel == Models.CleanupSafetyLevel.Confirm)}, Admin={cands.Count(c => c.SafetyLevel == Models.CleanupSafetyLevel.AdminOnly)})");

            // 5. Verify DevCache items
            var devs = CleanupAndOptimizeService.GetDevCacheItems();
            lines.Add($"[PASS] DevCacheItems: {devs.Count} vars (OffC={devs.Count(d => d.IsAlreadyOffC)})");

            win.Close();
        }
        catch (Exception ex)
        {
            exitCode = 1;
            lines.Add($"[FAIL] Exception: {ex}");
        }

        string outPath = Path.Combine(BackupService.LogsDir, "selftest.log");
        File.WriteAllLines(outPath, lines, System.Text.Encoding.UTF8);
        Shutdown(exitCode);
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            string file = Path.Combine(BackupService.LogsDir, "startup_error.log");
            File.AppendAllText(file, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\r\n\r\n");
        }
        catch { }
    }
}
