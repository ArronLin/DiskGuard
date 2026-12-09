using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;

namespace DiskGuard.Models;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public static class SizeFormatter
{
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "0 B";
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024L)
            return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}

public sealed class DriveHealthItem
{
    public string DriveLetter { get; init; } = "";
    public string VolumeLabel { get; init; } = "";
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double FreePercent => TotalBytes > 0 ? FreeBytes * 100.0 / TotalBytes : 0;
    public double UsedPercent => TotalBytes > 0 ? UsedBytes * 100.0 / TotalBytes : 0;
    public string Title => string.IsNullOrWhiteSpace(VolumeLabel) ? $"{DriveLetter} 盘" : $"{DriveLetter} 盘 ({VolumeLabel})";
    public string SummaryText => $"可用 {SizeFormatter.FormatBytes(FreeBytes)} / 共 {SizeFormatter.FormatBytes(TotalBytes)}  ({FreePercent:F1}% 空闲)";
    public string HealthTag => FreePercent < 10 ? "空间告急" : FreePercent < 15 ? "偏紧" : "健康";
    public Brush AccentBrush => FreePercent < 10
        ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
        : FreePercent < 15
            ? new SolidColorBrush(Color.FromRgb(217, 119, 6))
            : new SolidColorBrush(Color.FromRgb(5, 150, 105));
    public Brush BadgeBgBrush => FreePercent < 10
        ? new SolidColorBrush(Color.FromRgb(254, 242, 242))
        : FreePercent < 15
            ? new SolidColorBrush(Color.FromRgb(255, 251, 235))
            : new SolidColorBrush(Color.FromRgb(236, 253, 245));
}

public sealed class ProcessMetricItem
{
    public string Name { get; init; } = "";
    public int ProcessCount { get; init; }
    public double WorkingSetMB { get; init; }
    public double PrivateMB { get; init; }
    public string StatusNote { get; init; } = "";
    public bool IsWarning { get; init; }
    public string WorkingSetText => $"{WorkingSetMB:F0} MB";
    public string PrivateText => PrivateMB >= 1024 ? $"{PrivateMB / 1024.0:F2} GB" : $"{PrivateMB:F0} MB";
    public Brush StatusBrush => IsWarning
        ? new SolidColorBrush(Color.FromRgb(217, 119, 6))
        : new SolidColorBrush(Color.FromRgb(5, 150, 105));
}

public sealed class DriverStatusItem
{
    public string Category { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string DriverVersion { get; init; } = "";
    public string DriverDate { get; init; } = "";
    public bool IsOutdated { get; init; }
    public string StatusLabel => IsOutdated ? "建议升级" : "版本较新";
    public Brush StatusBrush => IsOutdated
        ? new SolidColorBrush(Color.FromRgb(217, 119, 6))
        : new SolidColorBrush(Color.FromRgb(5, 150, 105));
}

public enum CleanupSafetyLevel
{
    Safe,
    Confirm,
    AdminOnly
}

public enum CleanupActionKind
{
    CleanDirectoryContents,
    RemoveDirectory,
    RemoveMatchingFiles,
    EmptyRecycleBin,
    DismComponentCleanup
}

public sealed class CleanupCandidate : ObservableObject
{
    private bool _isSelected;
    private long _sizeBytes;
    private string _resultText = "";

    public string Id { get; init; } = "";
    public string GroupName { get; init; } = "";
    public string Title { get; init; } = "";
    public string TargetPath { get; init; } = "";
    public string FilePattern { get; init; } = "*";
    public string Description { get; init; } = "";
    public string LastWriteText { get; init; } = "";
    public CleanupSafetyLevel SafetyLevel { get; init; }
    public CleanupActionKind ActionKind { get; init; }
    public string GuardProcessKeyword { get; init; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public long SizeBytes
    {
        get => _sizeBytes;
        set
        {
            if (SetProperty(ref _sizeBytes, value))
                OnPropertyChanged(nameof(SizeDisplay));
        }
    }

    public string ResultText
    {
        get => _resultText;
        set => SetProperty(ref _resultText, value);
    }

    public string SizeDisplay => ActionKind == CleanupActionKind.DismComponentCleanup
        ? "系统自动评估 (通常 1-5 GB)"
        : SizeFormatter.FormatBytes(SizeBytes);

    public string SafetyBadge => SafetyLevel switch
    {
        CleanupSafetyLevel.Safe => "无风险",
        CleanupSafetyLevel.Confirm => "需确认",
        CleanupSafetyLevel.AdminOnly => "需管理员",
        _ => ""
    };

    public Brush SafetyFg => SafetyLevel switch
    {
        CleanupSafetyLevel.Safe => new SolidColorBrush(Color.FromRgb(5, 150, 105)),
        CleanupSafetyLevel.Confirm => new SolidColorBrush(Color.FromRgb(217, 119, 6)),
        CleanupSafetyLevel.AdminOnly => new SolidColorBrush(Color.FromRgb(37, 99, 235)),
        _ => Brushes.Gray
    };

    public Brush SafetyBg => SafetyLevel switch
    {
        CleanupSafetyLevel.Safe => new SolidColorBrush(Color.FromRgb(236, 253, 245)),
        CleanupSafetyLevel.Confirm => new SolidColorBrush(Color.FromRgb(255, 251, 235)),
        CleanupSafetyLevel.AdminOnly => new SolidColorBrush(Color.FromRgb(239, 246, 255)),
        _ => Brushes.Transparent
    };

    public bool CanOpenFolder => !string.IsNullOrWhiteSpace(TargetPath) && ActionKind != CleanupActionKind.EmptyRecycleBin && ActionKind != CleanupActionKind.DismComponentCleanup;
}

public sealed class FolderSpaceItem
{
    public string Name { get; init; } = "";
    public string FullPath { get; init; } = "";
    public long SizeBytes { get; init; }
    public double Percent { get; init; }
    public bool IsDirectory { get; init; }
    public bool IsJunction { get; init; }
    public string LinkTarget { get; init; } = "";
    public string LastWriteText { get; init; } = "";
    public string TypeLabel => IsJunction ? "软链(已跳过)" : IsDirectory ? "目录" : "文件";
    public string SizeDisplay => IsJunction ? $"→ {LinkTarget}" : SizeFormatter.FormatBytes(SizeBytes);
    public string PercentText => IsJunction ? "-" : $"{Percent:F1}%";
}

public sealed class DevCacheVarItem : ObservableObject
{
    private bool _isSelected;
    private string _currentValue = "";
    private string _targetValue = "";

    public string VarName { get; init; } = "";
    public string ToolLabel { get; init; } = "";

    public string CurrentValue
    {
        get => _currentValue;
        set
        {
            if (SetProperty(ref _currentValue, value))
            {
                OnPropertyChanged(nameof(CurrentDisplay));
                OnPropertyChanged(nameof(StatusLabel));
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public string TargetValue
    {
        get => _targetValue;
        set => SetProperty(ref _targetValue, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public string CurrentDisplay => string.IsNullOrWhiteSpace(CurrentValue) ? "(未设置，默认占用 C 盘)" : CurrentValue;
    public bool IsAlreadyOffC => !string.IsNullOrWhiteSpace(CurrentValue) && !CurrentValue.StartsWith("C:", StringComparison.OrdinalIgnoreCase);
    public string StatusLabel => IsAlreadyOffC ? "已迁离 C 盘" : "默认在 C 盘";
    public Brush StatusBrush => IsAlreadyOffC
        ? new SolidColorBrush(Color.FromRgb(5, 150, 105))
        : new SolidColorBrush(Color.FromRgb(217, 119, 6));
}

public sealed class BackupSnapshotItem
{
    public string Timestamp { get; init; } = "";
    public string FolderPath { get; init; } = "";
    public string ActionSummary { get; init; } = "";
    public string DetailsText { get; init; } = "";
    public bool CanRestore { get; init; }
}

public sealed class SystemSnapshot
{
    public bool IsAdmin { get; init; }
    public List<DriveHealthItem> Drives { get; init; } = [];
    public double RamTotalGB { get; init; }
    public double RamFreeGB { get; init; }
    public double RamUsedGB => Math.Max(0, RamTotalGB - RamFreeGB);
    public double RamUsedPercent => RamTotalGB > 0 ? RamUsedGB * 100.0 / RamTotalGB : 0;
    public double CommitTotalGB { get; init; }
    public double CommitUsedGB { get; init; }
    public List<ProcessMetricItem> KeyProcesses { get; init; } = [];
    public List<DriverStatusItem> Drivers { get; init; } = [];
    public bool? NtfsTrimEnabled { get; init; }
    public string SmartSummary { get; init; } = "";
    public bool SmartIsWarning { get; init; }
    public bool DefenderRealTimeEnabled { get; init; } = true;
    public string DefenderNote { get; init; } = "";
    public int? UsbSuspendAc { get; init; }
    public int? UsbSuspendDc { get; init; }
    public int? PcieAspmAc { get; init; }
    public int? PcieAspmDc { get; init; }
    public bool GameDvrEnabled { get; init; }
    public bool WslConfigExists { get; init; }
    public string WslConfigText { get; init; } = "";
}
