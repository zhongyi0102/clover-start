# AGENTS.md — CloverStart 开发约定

> 本文件供 AI agent（Claude Code / Codex / DeepSeek Harness 等）读取。
> 人工开发同样适用。

## 构建与测试：必须用 Windows PowerShell 5.1

**不要用 PowerShell 7（`pwsh`）跑 `build.ps1` 或 `tests\run-tests.ps1`。**

```powershell
# ✅ 正确
C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File build.ps1
C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1

# ❌ 错误（会报 CS0012）
pwsh -File build.ps1
```

### 为什么

`build.ps1:59` 的 `Resolve-Refs` 逻辑：

1. 先找 `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\<name>.dll`
2. 找不到就回退 `[System.Reflection.Assembly]::LoadWithPartialName($name)`

WPF 的三个程序集**不在第 1 步那个目录**：

| 程序集 | Framework64\v4.0.30319\ 下有吗 |
|---|---|
| `System.dll` | ✅ |
| `PresentationFramework.dll` | ❌ |
| `PresentationCore.dll` | ❌ |
| `WindowsBase.dll` | ❌ |

它们在 GAC：`C:\Windows\Microsoft.NET\assembly\GAC_MSIL\PresentationFramework\v4.0_4.0.0.0__31bf3856ad364e35\`

于是走第 2 步回退，而 **PowerShell 7 的 `LoadWithPartialName` 解析到它自己携带的 .NET 10 WPF**：

```
<PowerShell 安装目录>\PresentationFramework.dll   (.NET 10)
```

`csc.exe` 是 .NET Framework 4.8 的编译器，与 .NET 10 程序集不兼容：

```
error CS0012: 类型"System.Object"在未引用的程序集中定义
  System.Runtime, Version=10.0.0.0
```

## 编译前必须关闭正在运行的程序

```powershell
Get-Process -Name "CloverStart" -ErrorAction SilentlyContinue | Stop-Process -Force
```

否则：

```
error CS0016: 无法写入输出文件 ... 另一个进程正在使用此文件
```

## 项目结构

```
src\core\        纯逻辑层（零 WPF 依赖，可单独编译成 DLL 做分层校验）
src\ui\          界面层（依赖 WPF）
tests\           测试套件（run-tests.ps1 统一驱动）
build.ps1        编译（直接调 csc.exe，不用 MSBuild / csproj）
dev-run.ps1      改完即跑：停进程 → 编译 → 重启 → 弹面板
install.ps1      创建开机自启
```

- **无 csproj / sln / NuGet 清单**，构建完全靠 `build.ps1`
- `src\core\Version.cs` 由 `build.ps1` 每次重写，**不入库**（在 `.gitignore` 里）
- 因此 `git clone` 后必须先跑一次 `build.ps1`，否则缺 `BuildInfo` 类

## 两道闸门

改动完成前必须两道都过：

| 闸门 | 命令 | 通过标准 |
|---|---|---|
| 1. 分层校验 + 编译 | `build.ps1` | exit 0，输出 `OK: ...\CloverStart.exe` |
| 2. 全部测试 | `tests\run-tests.ps1` | 输出「通过 N 项，失败 0 项」 |

分层校验的含义：`src\core` 只允许引用 `System` / `System.Core` / `System.Web.Extensions`，
不允许出现 `Window`、`BitmapImage`、`DispatcherTimer`、`Ui.Log` 等 WPF/UI 层内容。
违反即编译失败并中止。

## 改代码的边界

- **`src\core` 不许依赖 WPF**：分层校验会拦下来
- **不要手动改 `src\core\Version.cs`**：它由构建生成
- **`tests\run-tests.ps1` 里新增套件**要同时加 `Invoke-Suite` 调用，否则不会被跑到
- 隐藏语义（`AppItem.Hidden`）是「不在任何分类里显示」，任何列表渲染都要过滤它

## 全局窗口交互约定（2026-11-18，覆盖旧“长期窗口仅关闭”规则）

- 所有新普通窗口必须通过 `AppWindows.Create(AppWindowKind)`，禁止直接 `new Window`；专用主面板、悬浮按钮、迷你任务栏必须登记 `Overlay`，故障恢复登记 `Recovery`。
- 长期设置、管理、外观使用 `Workspace`：单例非模态、任务栏可找回、完整最小化／最大化／还原、系统贴靠；不得继承隐藏悬浮窗口的 Topmost Owner。
- 新增多分类设置复用缓存页导航；返回保留输入、筛选、选择、滚动。添加／编辑优先宿主内页面，未保存先确认，长任务保留结果核对及安全收尾。
- 短确认使用 `Confirmation` 或宿主的 `AppDialogs.ConfirmAsync`；危险操作取消默认，长详情可选择复制。原生文件选择器与最小故障恢复为明确例外。
- Esc由内向外处理：菜单／下拉／搜索／编辑先处理，禁止窗口 PreviewKeyDown 抢先关闭；业务忙碌与待核对关闭保护不得移除。
- WPF UI 4.3.0及支持DLL固定在 `vendor/wpf-ui`，构建和UI测试核SHA256并嵌入EXE；禁止引到core、运行时下载或写用户目录加载DLL。
- 新窗口须扩展 `WindowInteractionTest` 的行为覆盖；兼容层不得添加吞最小化／最大化或强行解禁模态Owner的钩子。

## 提交前自检命令

```powershell
# 1. 编译
powershell.exe -NoProfile -ExecutionPolicy Bypass -File build.ps1

# 2. 测试
powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1

# 3. 工作区干净
git status --porcelain
```
