# 归位 v1.0.7 — 架构对称分层、资源瘦身、拼音二进制懒加载与稳定性基线

本版聚焦仓库与运行时的架构治理、体积瘦身与自动化契约护航，在不改变零 SDK 单文件 `CloverStart.exe` 使用体验与现有配置兼容性的前提下，全面降低内存/体积开销与长期维护成本。

## 本版变化

### 1. 体积瘦身与运行时懒加载
- **拼音表二进制化与按需懒加载**：将 140.7 KB 的 `PinyinData.cs` 源码硬编码替换为 83.5 KB 紧凑二进制嵌入资源 `res/pinyin.bin`（20,936 汉字 / 407 音节），首次搜索时按需懒加载，单文件 EXE 体积缩减至 **8,293 KB**。
- **静态资源清理与压缩**：移除未引用的旧版截图（1.38 MB），高质量压缩默认固定图 `background-cyangray.png`（2,047 KB → 852 KB），用 PNG-in-ICO 重建 `clover.ico`（361 KB → 11.3 KB），`res/` 静态资源总体积下降约 **2.9 MB**。
- **文档单一事实源**：移除重复的根目录 `项目说明.md`，历史更新日志归档至 `docs/CHANGELOG-ARCHIVE.md`。

### 2. Core & UI 对称业务域分层与核心解耦
- **`src/core/` 与 `src/ui/` 全面按 9 个业务域目录组织**：
  - `src/core/`：`Catalog` / `Desktop` / `FileSafety` / `Software` / `Startup` / `Appearance` / `Search` / `Settings` / `Platform`
  - `src/ui/`：`Panel` / `Desktop` / `Software` / `Startup` / `Settings` / `Appearance` / `Search` / `Overlay` / `Chrome`
- **纯逻辑下沉至零 WPF 的 Core 层**：从 `PanelWindow` 抽离 `PanelAppSorter`、`TileMenuSpec`、`PanelViewProjection` 与 `TileDragPlanner` 并全面接入线上 UI，新增纯 Core 单元测试 `TileMenuSpecTest` 纳入 CI `-CoreOnly` 门禁。
- **拆解超长核心/UI 与测试文件**：拆分 `AppDedup`、`Settings`、`DesktopCleaner`、`SoftwareInventory`、`Ui`、`PanelWindow.Ui`、`AcceptanceTest` 与 `FileOpsTest`，同时顺手清除了 `TaskbarVisibility.cs` 残留的 `using System.Windows;`。

### 3. 工程门禁与资源压测基线
- **架构契约红线（`ProjectContractTest`）**：固化 `src/core` 递归零 WPF 依赖、单文件 EXE ≤ 10 MB、`res/` ≤ 2 MB、`CloverStart.pinyin.bin` 嵌入与 `Program.cs` 引导期零 `Wpf.Ui` 类型引用。
- **工程规范与 CI**：新增 `.editorconfig`，升级 `.github/workflows/windows-ci.yml` 增加并发取消、构建耗时/EXE 体积基线与 `-CoreOnly` 单测汇总。
- **资源稳定性压测基线（`ResourceStressTest`，30 轮开关面板循环）**：
  - `private = +9.1 MB`，`managed = -0.5 MB`，`handles = -1`，`gdi = -5`，`user = 0`（零托管内存泄漏、零 GDI/USER 句柄泄漏）。

## 下载选择

- **CloverStart-v1.0.7.zip（推荐）**：便携完整包，包含程序、资源、README、更新脚本、许可证、更新清单及完整测试证据。
- **CloverStart.exe**：嵌入图标、依赖与拼音表的单文件程序，可独立启动；已有安装推荐使用完整包的更新流程。
- 对应的 **.sha256**：用于核对下载完整性，不等于发布者数字签名。

需要 Windows 10 / 11 和 .NET Framework 4.8。解压后运行 `Launch.bat` 或 `app\CloverStart.exe`；开机自启由用户主动开启。

## 从旧版更新

1. 从右键菜单退出旧程序，不只是收起面板。
2. 解压新 ZIP，保留旧目录，不直接覆盖旧安装。
3. 用 Windows PowerShell 5.1 运行新包的 `tools\update.ps1`，指定新包和旧安装目录，先加 `-DryRun` 检查，再执行更新。

完整命令及程序回退说明见 [安全更新与退出使用](https://github.com/zhongyi0102/clover-start/blob/v1.0.7/docs/UPGRADE.md)。更新不覆盖配置、分类、排序、收纳文件和自定义背景。

**桌面收纳存放的是真实用户文件。不要删除整个安装目录来更新或卸载。**

## 验证与已知限制

本版已通过 Windows PowerShell 5.1 分层校验（`src\core` 零 WPF 依赖）、编译、全量 **86 个自动化测试套件（0 失败）**及 `ResourceStressTest` 压测基线（详见随包附带的 `test-summary.json`）。测试全部在隔离临时目录中运行，不对用户真实桌面或系统自启做任何修改。
