# DiskGuard

轻量级原生 Windows 10/11 C 盘体检与安全清理助手（`.NET 10` + WPF + Win32 原生 API，**零第三方 NuGet 依赖**）。

面向普通用户与开发者设计，遵循 **“先只读诊断 → 严格排软链 → 分级确认清理 → 改动前自动备份 → 一键无损还原”** 的安全闭环，帮你快速找出真正占满 C 盘的元凶并防止其反复爆满。

---

## 核心特性

1. **系统体检总览（纯只读）**
   * 实时展示所有固定分区可用容量与健康等级（`<10%` 告急 / `10–15%` 偏紧 / `≥15%` 健康）。
   * 监控物理内存与系统提交（Commit），重点预警 `dwm.exe` 核显内存泄漏、`vmmemWSL` 内存膨胀与浏览器占用。
   * 自动检测 **NTFS SSD TRIM**（`DisableDeleteNotify`）开关状态、**NVMe SMART** 温度/寿命（管理员模式）、**核心显卡与网卡驱动**是否超过 18 个月未更新，以及 Windows Defender 实时保护状态。
2. **一键安全清理（三级分级）**
   * 严格划分 **无风险（默认勾选） / 需确认（默认不勾） / 需管理员** 三类，执行前二次弹窗确认。
   * 自动扫描：`%TEMP%`、`go-build` / `npm` / `uv` / `pip` / `pnpm` / `.nuget` 缓存、桌面应用 `*-updater` 安装包残留、浏览器更新器缓存、旧版软件副本（自动保留最新版与全部会话/配置数据）、已卸载软件常见残留、回收站及微软官方 `DISM /StartComponentCleanup`。
   * 自动检测运行中进程、安全跳过被占用文件，完成后展示 **清理前后 C/D 盘净释放对比** 并输出详细日志。
3. **C 盘空间剖析（Win32 排软链高速引擎）**
   * 基于 Win32 `FindFirstFileExW` + `FIND_FIRST_EX_LARGE_FETCH`，**严格跳过 `FILE_ATTRIBUTE_REPARSE_POINT`（Junction / 符号链接）**，绝不把已迁移到其他盘的目录（如 `AppData\Local\Docker\wsl → D:\Docker\wsl`）误计入 C 盘。
   * 支持双击目录逐层下钻、查看 Top 35 单体大文件（`≥100 MB`）及已自动跳过的软链清单，任意条目可一键在资源管理器中定位。
4. **开发缓存迁移与系统安全优化**
   * 一键将 `GOCACHE`、`NPM_CONFIG_CACHE`、`UV_CACHE_DIR`、`PIP_CACHE_DIR`、`NUGET_PACKAGES`、`PLAYWRIGHT_BROWSERS_PATH` 迁移至非系统盘（默认自动选择 `D:\DevCache` 或首个非系统数据盘），应用前自动备份 `HKCU\Environment`。
   * 可视化管理 `~/.wslconfig`（严格 **UTF-8 无 BOM** 写入，避免 WSL2 解析异常），内置 `docker system df`、`wsl --shutdown` 及 `diskpart` 压缩 VHDX 命令一键复制。
   * 仅针对**交流插电（AC）**优化 USB 选择性暂停与 PCIe 节能（电池直流 DC 省电策略保持原样不伤续航），支持开关 Xbox GameDVR 与开启 NTFS SSD TRIM。
5. **自动备份与一键还原**
   * 所有配置改动前均自动在备份目录（`D:\DiskGuardBackups\` 或 `Documents\DiskGuardBackups\`）生成时间戳快照（含 `.reg` 导出、`wslconfig.bak` 与 `manifest.json`），支持在界面内一键无损还原。

---

## 安全红线

* **绝不关闭** Windows Defender、Windows Update 或任何系统安全防护组件。
* **绝不删除** 个人文档、密码/登录凭据或浏览器 Cookie。
* **绝不跟随** 符号链接/目录联接执行删除，防止误伤已迁移到数据盘的文件。
* **不绕过权限**：普通权限即可使用大部分功能；需要查看 NVMe SMART、开启 TRIM 或运行 DISM 时，可通过应用右上角 **“以管理员重启”** 触发标准 Windows UAC 提权。

---

## 环境要求与构建运行

* **操作系统**：Windows 10 / Windows 11 (x64)
* **SDK**：[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
# 克隆仓库
git clone https://github.com/<your-username>/DiskGuard.git
cd DiskGuard

# 方式一：直接编译并运行
dotnet run -c Release

# 方式二：使用发布脚本生成独立可执行目录（含自动自检）
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
```

发布产物位于 `publish\DiskGuard.exe`（基于系统已安装的 .NET 10 桌面运行时，体积仅约 300 KB，内存占用约 40 MB）。

### 命令行只读自检

```powershell
.\publish\DiskGuard.exe --selftest
```

将依次验证主窗口 XAML 构建、系统体检采集、Win32 排软链引擎、只读清理扫描与开发缓存环境变量检测，并将结果写入日志目录中的 `selftest.log`（退出码 `0` 表示全部通过）。

---

## 项目结构

```text
DiskGuard/
├── .github/workflows/build.yml      # GitHub Actions Windows 构建 CI
├── Models/
│   └── Models.cs                    # 视图模型、格式化与状态定义
├── Services/
│   ├── Win32Scanner.cs              # Win32 FindFirstFileExW 排软链扫描 / 回收站 / 内存 P/Invoke
│   ├── SystemDiagnosticsService.cs  # 磁盘、内存、驱动、TRIM、SMART、电源状态只读诊断
│   ├── CleanupAndOptimizeService.cs # 分级清理、开发缓存迁移、WSL 配置与安全微调
│   └── BackupService.cs             # 自动时间戳快照备份、日志与一键还原
├── Styles/
│   └── Theme.xaml                   # 极简高对比度 WPF 样式与语义色板
├── scripts/
│   └── publish.ps1                  # 一键编译、发布与自检脚本
├── App.xaml / App.xaml.cs           # 应用入口、异常捕获与 --selftest 支持
├── MainWindow.xaml / .cs            # 五大功能页桌面界面与交互逻辑
├── DiskGuard.csproj                 # .NET 10 WPF 项目配置（零外部依赖）
└── LICENSE                          # MIT License
```

---

## 免责声明

本工具提供的清理与系统优化均限定在安全可再生缓存及可回退配置范围内，并内置改动前自动备份机制。执行清理前请核对勾选列表（尤其是“需确认”分类下的回收站及历史测试目录）。

## License

[MIT](./LICENSE)
