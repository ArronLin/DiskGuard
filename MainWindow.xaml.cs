using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DiskGuard.Models;
using DiskGuard.Services;

namespace DiskGuard;

public partial class MainWindow : Window
{
    private SystemSnapshot? _lastSnapshot;
    private readonly ObservableCollection<CleanupCandidate> _cleanupItems = [];
    private readonly ObservableCollection<DevCacheVarItem> _devCacheItems = [];
    private CancellationTokenSource? _spaceScanCts;
    private string _lastCleanupLogPath = "";

    public MainWindow()
    {
        InitializeComponent();
        GridCleanup.ItemsSource = _cleanupItems;
        GridDevCache.ItemsSource = _devCacheItems;
        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        TxtBackupDirInfo.Text = $"备份保存位置：{BackupService.BackupRoot}（所有配置改动前都会自动生成时间戳快照）";
        TxtCacheBaseDir.Text = DetectDefaultDevCacheDir();
        LoadDevCacheTable();
        RefreshBackupList();
        await RefreshSystemOverviewAsync();
    }

    private static string DetectDefaultDevCacheDir()
    {
        try
        {
            var dataDrive = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady && !d.Name.StartsWith("C:", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.AvailableFreeSpace)
                .FirstOrDefault();
            if (dataDrive != null)
                return Path.Combine(dataDrive.RootDirectory.FullName, "DevCache");
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DevCache");
    }

    // ==================== NAVIGATION ====================
    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (PageOverview == null) return;
        PageOverview.Visibility = NavOverview.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageCleanup.Visibility = NavCleanup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageAnalyzer.Visibility = NavAnalyzer.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageOptimize.Visibility = NavOptimize.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageBackup.Visibility = NavBackup.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavOverview.IsChecked == true)
        {
            TxtPageTitle.Text = "系统体检总览";
            TxtPageSubtitle.Text = "只读实时监控磁盘健康、SSD TRIM、内存与驱动版本";
        }
        else if (NavCleanup.IsChecked == true)
        {
            TxtPageTitle.Text = "一键安全清理";
            TxtPageSubtitle.Text = "按“无风险 / 需确认 / 需管理员”严格分级，先只读扫描再手动确认执行";
            if (_cleanupItems.Count == 0) _ = ScanCleanupItemsAsync();
        }
        else if (NavAnalyzer.IsChecked == true)
        {
            TxtPageTitle.Text = "C 盘空间剖析 (排软链引擎)";
            TxtPageSubtitle.Text = "Win32 原生高速扫描，严格跳过 Junction/软链，精准定位真实大文件夹与大文件";
        }
        else if (NavOptimize.IsChecked == true)
        {
            TxtPageTitle.Text = "缓存迁移与系统优化";
            TxtPageSubtitle.Text = "迁移开发缓存至非系统盘、管理 WSL2 内存上限、控制插电防卡顿参数（自动备份可还原）";
        }
        else if (NavBackup.IsChecked == true)
        {
            TxtPageTitle.Text = "备份与一键还原";
            TxtPageSubtitle.Text = "查看所有自动创建的配置快照与清理日志，支持一键无损回滚";
            RefreshBackupList();
        }
    }

    private void SetBusy(bool busy, string status)
    {
        TxtGlobalStatus.Text = status;
        GlobalProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BtnRefreshAll.IsEnabled = !busy;
    }

    private void AppendLog(string msg)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
        TxtOperationLog.AppendText(line + Environment.NewLine);
        TxtOperationLog.ScrollToEnd();
    }

    // ==================== PAGE 1: SYSTEM OVERVIEW ====================
    private async void BtnRefreshAll_Click(object sender, RoutedEventArgs e) =>
        await RefreshSystemOverviewAsync();

    private async Task RefreshSystemOverviewAsync()
    {
        SetBusy(true, "正在只读采集磁盘、内存、驱动、TRIM 与安全基线...");
        try
        {
            var snap = await Task.Run(SystemDiagnosticsService.CollectSnapshot);
            _lastSnapshot = snap;

            // Privilege Badge
            if (snap.IsAdmin)
            {
                TxtPrivilege.Text = "管理员模式";
                TxtPrivilege.Foreground = (Brush)FindResource("SafeBrush");
                BadgePrivilege.Background = (Brush)FindResource("SafeBgBrush");
                BtnElevate.Visibility = Visibility.Collapsed;
            }
            else
            {
                TxtPrivilege.Text = "普通用户模式";
                TxtPrivilege.Foreground = (Brush)FindResource("WarnBrush");
                BadgePrivilege.Background = (Brush)FindResource("WarnBgBrush");
                BtnElevate.Visibility = Visibility.Visible;
            }

            ListDrives.ItemsSource = snap.Drives;

            // Memory
            TxtRamHeadline.Text = $"{snap.RamUsedPercent:F1}%  ({snap.RamUsedGB:F1}/{snap.RamTotalGB:F1} GB)";
            TxtRamSub.Text = $"物理可用 {snap.RamFreeGB:F2} GB  |  系统提交 {snap.CommitUsedGB:F1} / {snap.CommitTotalGB:F1} GB";

            // TRIM & SMART
            if (snap.NtfsTrimEnabled == true)
            {
                TxtTrimStatus.Text = "NTFS TRIM 已开启 (健康)";
                TxtTrimStatus.Foreground = (Brush)FindResource("SafeBrush");
                BtnQuickEnableTrim.Visibility = Visibility.Collapsed;
                TxtOptTrimDetail.Text = "当前状态：已开启 (DisableDeleteNotify = 0)，SSD 正常执行垃圾回收";
            }
            else if (snap.NtfsTrimEnabled == false)
            {
                TxtTrimStatus.Text = "NTFS TRIM 已禁用 (高风险)";
                TxtTrimStatus.Foreground = (Brush)FindResource("DangerBrush");
                BtnQuickEnableTrim.Visibility = Visibility.Visible;
                TxtOptTrimDetail.Text = "当前状态：已禁用 (DisableDeleteNotify = 1)！强烈建议点击右侧开启";
            }
            else
            {
                TxtTrimStatus.Text = "TRIM 状态未知";
                TxtOptTrimDetail.Text = "未能查询 fsutil DisableDeleteNotify";
            }

            TxtSmartSummary.Text = snap.SmartSummary;
            TxtSmartSummary.Foreground = snap.SmartIsWarning
                ? (Brush)FindResource("WarnBrush")
                : (Brush)FindResource("TextMutedBrush");

            // Security & WSL
            TxtDefenderStatus.Text = snap.DefenderRealTimeEnabled ? "Windows Defender 正常运行" : "请检查安全中心状态";
            TxtDefenderStatus.Foreground = snap.DefenderRealTimeEnabled
                ? (Brush)FindResource("SafeBrush")
                : (Brush)FindResource("WarnBrush");
            TxtWslQuickStatus.Text = snap.WslConfigExists
                ? "已配置 ~/.wslconfig 内存上限（可在“缓存迁移与优化”调整）"
                : "尚未配置 ~/.wslconfig（WSL2 默认最多占用 50% 内存）";

            GridProcesses.ItemsSource = snap.KeyProcesses;
            GridDrivers.ItemsSource = snap.Drivers;

            // Sync Optimize tab controls
            ChkDisableUsbSuspendAc.IsChecked = snap.UsbSuspendAc == 0;
            ChkModeratePcieAc.IsChecked = snap.PcieAspmAc is 0 or 1;
            ChkDisableGameDvr.IsChecked = !snap.GameDvrEnabled;
            TxtPowerDcNote.Text = $"当前电池模式 (DC) 状态：USB 选择性暂停 = {(snap.UsbSuspendDc == 1 ? "已启用(省电)" : snap.UsbSuspendDc?.ToString() ?? "-")}"
                + $"，PCIe 链接节能 = {(snap.PcieAspmDc == 2 ? "最大省电" : snap.PcieAspmDc?.ToString() ?? "-")}（本工具不改电池省电策略）。";

            if (snap.WslConfigExists && string.IsNullOrWhiteSpace(TxtWslOutput.Text))
                TxtWslOutput.Text = snap.WslConfigText;

            SetBusy(false, $"系统体检完成 ({DateTime.Now:HH:mm:ss}) — 所有指标均为只读采集。");
        }
        catch (Exception ex)
        {
            SetBusy(false, $"体检采集出错：{ex.Message}");
        }
    }

    private void BtnElevate_Click(object sender, RoutedEventArgs e)
    {
        if (SystemDiagnosticsService.RestartAsAdministrator())
            Application.Current.Shutdown();
        else
            MessageBox.Show("未能启动管理员权限（可能取消了 UAC 确认）。", "提权提示", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ==================== PAGE 2: SAFE CLEANUP ====================
    private async void BtnScanCleanup_Click(object sender, RoutedEventArgs e) =>
        await ScanCleanupItemsAsync();

    private async Task ScanCleanupItemsAsync()
    {
        BtnScanCleanup.IsEnabled = false;
        BtnRunCleanup.IsEnabled = false;
        SetBusy(true, "正在只读扫描可安全清理的临时文件、开发缓存、软件更新包与旧版残留...");
        try
        {
            var prog = new Progress<string>(s => TxtGlobalStatus.Text = s);
            var list = await Task.Run(() => CleanupAndOptimizeService.ScanCleanupCandidates(prog, CancellationToken.None));
            _cleanupItems.Clear();
            foreach (var it in list) _cleanupItems.Add(it);
            UpdateCleanupSelectionSummary();
            SetBusy(false, $"只读扫描完成：共发现 {_cleanupItems.Count} 项候选清理目标。");
        }
        finally
        {
            BtnScanCleanup.IsEnabled = true;
            BtnRunCleanup.IsEnabled = true;
        }
    }

    private void UpdateCleanupSelectionSummary()
    {
        var selected = _cleanupItems.Where(i => i.IsSelected).ToList();
        long sum = selected.Sum(i => i.SizeBytes);
        bool hasDism = selected.Any(i => i.ActionKind == CleanupActionKind.DismComponentCleanup);
        string dismExtra = hasDism ? " + DISM 系统更新组件" : "";
        TxtCleanupSummary.Text = selected.Count > 0
            ? $"已勾选 {selected.Count} 项，预计可安全释放：{SizeFormatter.FormatBytes(sum)}{dismExtra}"
            : $"扫描完成（共 {_cleanupItems.Count} 项），当前未勾选清理项";
    }

    private void CleanupCheckBox_Changed(object sender, RoutedEventArgs e) => UpdateCleanupSelectionSummary();

    private void BtnSelectSafeOnly_Click(object sender, RoutedEventArgs e)
    {
        foreach (var it in _cleanupItems)
            it.IsSelected = it.SafetyLevel == CleanupSafetyLevel.Safe;
        UpdateCleanupSelectionSummary();
    }

    private void BtnClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var it in _cleanupItems) it.IsSelected = false;
        UpdateCleanupSelectionSummary();
    }

    private async void BtnRunCleanup_Click(object sender, RoutedEventArgs e)
    {
        var selected = _cleanupItems.Where(i => i.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先勾选需要清理的项目。", "未选择项目", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (selected.Any(i => i.SafetyLevel == CleanupSafetyLevel.AdminOnly) && !SystemDiagnosticsService.IsAdministrator())
        {
            MessageBox.Show("您勾选了需要管理员权限的项目（如 DISM 系统更新清理）。请先点击右上角“以管理员重启”，或取消勾选该项后重试。", "需要管理员权限", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        long estBytes = selected.Sum(i => i.SizeBytes);
        string namesPreview = string.Join("\n", selected.Take(10).Select(s => $"• [{s.SafetyBadge}] {s.Title} ({s.SizeDisplay})"));
        if (selected.Count > 10) namesPreview += $"\n... 等共 {selected.Count} 项";

        var confirm = MessageBox.Show(
            $"即将安全清理以下 {selected.Count} 项（预计释放 {SizeFormatter.FormatBytes(estBytes)}）：\n\n{namesPreview}\n\n确认继续执行吗？（不会删除个人文件、登录状态或浏览器 Cookie）",
            "执行前最终确认",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        BtnScanCleanup.IsEnabled = false;
        BtnRunCleanup.IsEnabled = false;
        SetBusy(true, "正在执行安全清理（自动跳过被占用文件）...");

        try
        {
            var prog = new Progress<string>(s => TxtGlobalStatus.Text = s);
            var report = await Task.Run(() => CleanupAndOptimizeService.ExecuteCleanup(selected, prog));
            _lastCleanupLogPath = report.LogFilePath;

            string cDelta = report.CNetGainBytes >= 0 ? $"+{SizeFormatter.FormatBytes(report.CNetGainBytes)}" : SizeFormatter.FormatBytes(report.CNetGainBytes);
            string dDelta = report.DNetGainBytes >= 0 ? $"+{SizeFormatter.FormatBytes(report.DNetGainBytes)}" : SizeFormatter.FormatBytes(report.DNetGainBytes);
            TxtCleanupResultBanner.Text =
                $"清理完成！共释放 {SizeFormatter.FormatBytes(report.ReportedFreedBytes)}  |  " +
                $"C 盘可用：{SizeFormatter.FormatBytes(report.CFreeBefore)} → {SizeFormatter.FormatBytes(report.CFreeAfter)} ({cDelta})  |  " +
                $"D 盘净变化：{dDelta}";
            BannerCleanupResult.Visibility = Visibility.Visible;

            AppendLog($"安全清理完成，累计释放 {SizeFormatter.FormatBytes(report.ReportedFreedBytes)}，日志：{report.LogFilePath}");
            UpdateCleanupSelectionSummary();
            await RefreshSystemOverviewAsync();
            SetBusy(false, "安全清理完成，前后空间对比已更新。");
        }
        finally
        {
            BtnScanCleanup.IsEnabled = true;
            BtnRunCleanup.IsEnabled = true;
        }
    }

    private void BtnOpenCleanupPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
            SystemDiagnosticsService.OpenInExplorer(path);
    }

    private void BtnOpenLastLog_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastCleanupLogPath))
            SystemDiagnosticsService.OpenInExplorer(_lastCleanupLogPath);
    }

    // ==================== PAGE 3: SPACE ANALYZER ====================
    private void BtnQuickScanPath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        TxtScanPath.Text = tag switch
        {
            "USER" => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "LOCALAPPDATA" => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "APPDATA" => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            _ => tag
        };
        _ = RunSpaceScanAsync(TxtScanPath.Text);
    }

    private async void BtnStartSpaceScan_Click(object sender, RoutedEventArgs e) =>
        await RunSpaceScanAsync(TxtScanPath.Text.Trim());

    private async void BtnScanUp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var cur = TxtScanPath.Text.Trim().TrimEnd('\\');
            var parent = Directory.GetParent(cur);
            if (parent != null)
            {
                TxtScanPath.Text = parent.FullName;
                await RunSpaceScanAsync(parent.FullName);
            }
        }
        catch { }
    }

    private void BtnCancelSpaceScan_Click(object sender, RoutedEventArgs e) =>
        _spaceScanCts?.Cancel();

    private async Task RunSpaceScanAsync(string path)
    {
        if (!Directory.Exists(path))
        {
            MessageBox.Show($"目录不存在：{path}", "路径无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _spaceScanCts?.Cancel();
        _spaceScanCts = new CancellationTokenSource();
        var ct = _spaceScanCts.Token;

        BtnStartSpaceScan.IsEnabled = false;
        BtnCancelSpaceScan.IsEnabled = true;
        SetBusy(true, $"正在执行排软链高速扫描：{path} ...");

        try
        {
            var prog = new Progress<string>(s => TxtGlobalStatus.Text = s);
            const long BigFileThreshold = 100L * 1024 * 1024; // 100 MB
            var res = await Task.Run(() => Win32Scanner.ScanFolderBreakdown(path, BigFileThreshold, prog, ct));

            GridSpaceChildren.ItemsSource = res.Children;
            GridLargeFiles.ItemsSource = res.LargestFiles;
            GridSkippedLinks.ItemsSource = res.SkippedJunctions;
            TxtScanStats.Text = res.WasCanceled
                ? $"已中止扫描（部分结果，已扫 {SizeFormatter.FormatBytes(res.TotalBytes)}）"
                : $"扫描完成：{res.RootPath} 真实占用 {SizeFormatter.FormatBytes(res.TotalBytes)}（耗时 {res.ElapsedSeconds:F1} 秒，已自动排除 {res.SkippedJunctions.Count} 处软链）";

            SetBusy(false, TxtScanStats.Text);
        }
        finally
        {
            BtnStartSpaceScan.IsEnabled = true;
            BtnCancelSpaceScan.IsEnabled = false;
        }
    }

    private async void GridSpaceChildren_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GridSpaceChildren.SelectedItem is FolderSpaceItem { IsDirectory: true, IsJunction: false } item)
        {
            TxtScanPath.Text = item.FullPath;
            await RunSpaceScanAsync(item.FullPath);
        }
    }

    private void BtnOpenSpacePath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string path })
            SystemDiagnosticsService.OpenInExplorer(path);
    }

    // ==================== PAGE 4: DEV CACHE & OPTIMIZE ====================
    private void LoadDevCacheTable()
    {
        string baseDir = string.IsNullOrWhiteSpace(TxtCacheBaseDir.Text) ? @"D:\DevCache" : TxtCacheBaseDir.Text.Trim();
        _devCacheItems.Clear();
        foreach (var it in CleanupAndOptimizeService.GetDevCacheItems(baseDir))
            _devCacheItems.Add(it);
    }

    private void BtnReloadDevCache_Click(object sender, RoutedEventArgs e) => LoadDevCacheTable();

    private void BtnApplyDevCache_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg, backup) = CleanupAndOptimizeService.ApplyDevCacheMigration(_devCacheItems);
        if (ok)
        {
            AppendLog($"{msg}（备份：{backup}）");
            RefreshBackupList();
        }
        MessageBox.Show(msg, ok ? "迁移成功" : "提示", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void BtnSaveWslConfig_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TxtWslMemGB.Text.Trim(), out int mem) || mem < 2 || mem > 64)
        {
            MessageBox.Show("请输入合理的内存上限（2 ~ 64 GB，16 GB 笔记本推荐 4 GB）。", "参数无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(TxtWslSwapGB.Text.Trim(), out int swap) || swap < 0 || swap > 32)
        {
            MessageBox.Show("请输入合理的 Swap 大小（0 ~ 32 GB，推荐 2 GB）。", "参数无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var (ok, msg, backup) = CleanupAndOptimizeService.SaveWslConfig(mem, swap, ChkWslAutoReclaim.IsChecked == true);
        if (ok)
        {
            TxtWslOutput.Text = File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".wslconfig"));
            AppendLog($"{msg}（备份：{backup}）");
            RefreshBackupList();
            _ = RefreshSystemOverviewAsync();
        }
        MessageBox.Show(msg, "WSL 配置已保存", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async void BtnWslShutdown_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show("将执行 wsl --shutdown 停止所有运行中的 WSL / Docker 后端实例，确认继续吗？", "确认关闭 WSL", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        SetBusy(true, "正在执行 wsl --shutdown ...");
        var (code, output) = await Task.Run(() => SystemDiagnosticsService.RunCommand("wsl.exe", "--shutdown", 15000));
        TxtWslOutput.Text = code == 0 ? "wsl --shutdown 执行成功！下次启动 Docker Desktop 或 WSL 时，.wslconfig 限额将生效。" : $"返回码 {code}: {output}";
        AppendLog(TxtWslOutput.Text);
        await RefreshSystemOverviewAsync();
        SetBusy(false, "WSL 已关闭。");
    }

    private async void BtnDockerDf_Click(object sender, RoutedEventArgs e)
    {
        SetBusy(true, "正在查询 docker system df ...");
        var (code, output) = await Task.Run(() => SystemDiagnosticsService.RunCommand("docker.exe", "system df", 10000));
        TxtWslOutput.Text = string.IsNullOrWhiteSpace(output) ? $"无输出（ExitCode={code}，请确认 Docker Desktop 已启动）" : output.Trim();
        SetBusy(false, "docker system df 查询完成。");
    }

    private void BtnCopyVhdxCmd_Click(object sender, RoutedEventArgs e)
    {
        string vhdxPath = DetectDockerVhdxPath();

        string cmds =
            $"# 先退出 Docker Desktop 并执行 wsl --shutdown，再在管理员终端运行 diskpart 后逐行粘贴：\r\n" +
            $"select vdisk file=\"{vhdxPath}\"\r\n" +
            $"attach vdisk readonly\r\n" +
            $"compact vdisk\r\n" +
            $"detach vdisk\r\n" +
            $"exit";

        Clipboard.SetText(cmds);
        TxtWslOutput.Text = "已复制到剪贴板！\r\n\r\n" + cmds;
    }

    private static string DetectDockerVhdxPath()
    {
        string localWsl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Docker\wsl");
        var searchRoots = new List<string>();
        try
        {
            if (Directory.Exists(localWsl))
            {
                string? target = new DirectoryInfo(localWsl).LinkTarget;
                if (!string.IsNullOrWhiteSpace(target) && Directory.Exists(target))
                    searchRoots.Add(target);
                searchRoots.Add(localWsl);
            }
        }
        catch { }

        foreach (string root in searchRoots)
        {
            foreach (string rel in new[] { @"disk\docker_data.vhdx", @"data\ext4.vhdx" })
            {
                string candidate = Path.Combine(root, rel);
                if (File.Exists(candidate)) return candidate;
            }
        }

        return Path.Combine(localWsl, @"disk\docker_data.vhdx");
    }

    private async void BtnQuickEnableTrim_Click(object sender, RoutedEventArgs e)
    {
        var (ok, msg) = CleanupAndOptimizeService.EnableNtfsTrim();
        AppendLog(msg);
        MessageBox.Show(msg, ok ? "TRIM 已开启" : "需要管理员权限", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        if (ok) await RefreshSystemOverviewAsync();
    }

    private async void BtnApplyPowerGameDvr_Click(object sender, RoutedEventArgs e)
    {
        var snap = _lastSnapshot ?? SystemDiagnosticsService.CollectSnapshot();
        var (ok, msg, backup) = CleanupAndOptimizeService.ApplyAcPowerAndGameDvr(
            ChkDisableUsbSuspendAc.IsChecked == true,
            ChkModeratePcieAc.IsChecked == true,
            ChkDisableGameDvr.IsChecked == true,
            snap);

        AppendLog($"{msg}（备份：{backup}）");
        RefreshBackupList();
        await RefreshSystemOverviewAsync();
        MessageBox.Show(msg, "优化已生效", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ==================== PAGE 5: BACKUP & RESTORE ====================
    private void RefreshBackupList()
    {
        GridBackups.ItemsSource = BackupService.ListBackups();
    }

    private void BtnRefreshBackups_Click(object sender, RoutedEventArgs e) => RefreshBackupList();

    private void BtnOpenBackupDir_Click(object sender, RoutedEventArgs e) =>
        SystemDiagnosticsService.OpenInExplorer(BackupService.BackupRoot);

    private void BtnOpenLogsDir_Click(object sender, RoutedEventArgs e) =>
        SystemDiagnosticsService.OpenInExplorer(BackupService.LogsDir);

    private async void BtnRestoreSnapshot_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string folder }) return;
        var confirm = MessageBox.Show(
            $"确认从以下备份快照一键还原配置吗？\n{folder}",
            "确认还原",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var (ok, msg) = BackupService.RestoreSnapshot(folder);
        AppendLog(msg.Replace("\n", " | "));
        LoadDevCacheTable();
        await RefreshSystemOverviewAsync();
        MessageBox.Show(msg, ok ? "还原完成" : "还原失败", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }
}
