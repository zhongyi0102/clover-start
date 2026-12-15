# 归位软件管理：产品与开发交接

本文记录软件管理的当前行为和验收范围。使用说明见 [README](../README.md) 和 [产品规则](PRODUCT-RULES.md)；第二阶段的安装路径建议仍待实施。

## 已定方案与交付顺序

归位仍是 Windows 启动器。主面板保持 **常用｜全部｜软件管理｜桌面收纳** 四个页签。「软件管理」原位替换「文件库」，不新增第五页，也不把「全部」改成软件清单。常用、全部回答「从哪打开应用」；软件管理回答「电脑上有哪些软件、装在哪、数据在哪、有哪些入口、以后安装放哪」。桌面收纳保持原职责。

1. 第一阶段：替换页签，移除文件库功能，完成与「全部」联动的应用清单、单软件详情和便携程序登记。
2. 第二阶段：复用同一套识别和路径证据规则，接入安装向导旁的路径建议。首阶段不要求实现向导识别。

## 第一阶段：软件清单与单软件详情

**移除文件库功能，不删除用户文件。** 移除专用页签、目录来源管理、搜索／筛选／刷新、预览、拖入来源及相关设置、提示和快捷键分支。不删除或改写旧 `config\file-folders.json`，不把旧目录来源迁成软件扫描目录。旧 `ShowFilesTab`／`showFilesTab` 不控制新页签；原来隐藏文件库的用户升级后仍能看到软件管理。桌面收纳的拖放、文件操作、回收站和撤销保留，外观的背景拖入也保留。

**应用清单跟随「全部」，详情按安装实例核对。** 默认清单沿用「全部」的应用名称、图标、顺序和隐藏状态。Windows 安装登记（用户／机器、32／64 位视图）、当前用户的 Windows 包、快捷方式和手动登记用于核对应用背后的安装实例。开始菜单入口可用于关联；几个入口可以指向同一个实例。安装标识、包身份或唯一的可执行目标可作为依据，不能只按同名、发布者、父目录或共用宿主合并。没有可见磁贴的普通安装登记和共享运行库不单独加入默认清单。

**只显示当前软件的信息。** 清单和「全部」的应用右键菜单都可直达详情。顶部显示图标、名称、版本、发布者、安装路径或程序所在目录、「已识别占用」，并提供「打开目录」「复制路径」。已知的用户数据、配置、缓存和日志列出用途、位置与大小，可按需浏览数据和配置目录。自启、计划任务和服务合为「后台行为」。「启动入口」直接显示所选应用的入口，其他入口按需展开；快捷方式分别显示自身路径和已知目标，直接或自定义入口显示实际 EXE，Windows 系统入口可只显示类型。路径和启动参数可拖选后按 `Ctrl+C`，或点进文字后用 `Ctrl+A` 全选再复制；自动换行不改变原值。右键可复制所选文字、复制整条或定位可访问的位置。空项不占位；注册表、共享组件、安装包、安装或运行记录、主程序文件名摘要和改动建议不显示。

**占用在后台统计。** 重叠路径只计一次，共用文件不计入单个实例。只统计到程序时标「仅程序」；已知位置未能完整计入时，在对应位置显示原因，无可读结果时不报零。Docker Desktop 的数据盘来自软件设置和当前账户的 WSL 登记，暂不可用时保留明确登记的路径，F5 可以重读。部分已知目录的本地联接可解析到实际位置；无法证实的自定义位置可能查不到。

「查其他已安装软件」提供额外范围，排除已在「全部」的应用、关联隐藏项和共享组件，返回恢复原列表状态。「补充数据位置…」按安装实例关联用户选定的本地文件夹并标注「用户补充」。该位置参与查看和统计；移除关联只更新归位的记录。桌面盘重连、面板入口和备份恢复的用法见 [README](../README.md)。

**软件详情用于查看，也可移除归位自定义入口。** 「合并说明」列出已归并的重复来源、路径和理由；「其他入口」用来查看相互独立的启动方式及其参数、起始位置和启动选项。确认移除汉化等自定义入口只更新归位记录，程序文件、原有入口和数据保留。页面不卸载应用、不清理缓存或残留；自启从独立的「启动项管理」修改。

**登记便携程序不搬文件，也不改默认。** 从原位置登记本地 EXE，不需要安装向导或系统快捷方式。只确认单个 EXE 时不把共享父目录归给它。只登记的项目在「便携」筛选中查看；可单独选择添加面板入口或固定到常用。登记本身不会启动程序或开启自启。

**复用已有启动入口和自启信息。** 一个实例可对应官方、汉化或其他启动方式。汉化／备用入口保存目标、参数、起始位置和人工用途，不借软件清单重新露出 `AppItem.Hidden` 的入口。详情只关联当前实例的自启，默认隐藏已禁用项，可展开查看，并区分原有入口与归位创建的入口；无权限或未知不算禁用。

软件页独立搜索、按安装类型筛选和刷新。输入名称、拼音、缩写、版本或路径，可同时搜索面板应用、其他已发现的安装和登记的便携程序，名称命中优先。筛选后零结果可一键恢复全部类型并保留关键词。点软件管理标签或 Ctrl+F 聚焦搜索，Enter 查看首条结果，↓ 进入结果列表。全局应用搜索结果也可右键查看软件详情。清单和详情沿用「全部」的壁纸和主题。全屏与约 1059 宽的还原窗口并排显示，内容宽度有上限；进一步缩窄时，清单和详情各占一屏。窄窗详情中输入新关键词会回到结果。宽窄切换保留当前软件和已展开的内容。从磁贴、搜索结果或登记结果直达被筛除的应用时单独标明，退出后恢复原列表。扫描在后台；刷新及返回保留筛选、选择和浏览位置。

## 第二阶段：在安装时建议路径

用户照常打开安装包。能确认软件、安装方式和当前目录字段的用途时，才在安装向导旁显示**推荐路径、为什么推荐、复制路径**，由用户自行决定是否使用。识别不准、读取受限或没有可选目录页时，不自动提示；可以到软件管理手动查。安装前的建议和装后重新扫描核实的实际路径分别显示；向导关闭不等于安装成功。

| 场景 | 建议规则 |
| --- | --- |
| 支持换盘的普通新装 | 优先建议 `D:\Program Files\<厂商或软件子目录>`。归位推荐根目录，保留合理的厂商子目录，不按办公、开发等用途分小类。D 盘不可用、权限受限或安装器不支持时，解释原因，保留厂商默认。 |
| 升级或修复 | 对已确认的同一实例沿用实际安装位置。不要把升级当迁移，也不要把并行安装的新版本误认作升级。 |
| 系统组件、商店应用、共享运行库、受管安装 | 尊重 Windows、安装器或版本管理器的支持范围；不能独立选位置就说明原因，不因在 C 盘就建议搬走。 |
| Python、Node.js、npm 等开发工具 | 先区分独立安装与版本管理器，再区分程序本体、版本目录、命令入口／`PATH`、虚拟环境或全局包、项目依赖和下载缓存。npm 的全局安装位置和缓存是两回事；Python 解释器、虚拟环境和 pip 缓存也分开。只建议工具明确支持的位置。 |
| 用户数据、配置、缓存 | 只有软件支持单独配置时才推荐，例如 `D:\SoftwareData\<软件名>`、`D:\SoftwareCache\<软件名>`。说明哪些数据需备份、哪些缓存可重建、哪些位置与其他实例共享。证据不足就展示已知位置或标记待核实，不建议整体迁移 AppData 或系统目录。 |

安装路径建议只读，不代填或点击向导，不执行安装器、不创建目录、不改注册表、`PATH` 或软件配置。支持的安装器范围和贴窗方式在第二阶段验证后确定；无向导的便携软件仍走登记流程。

## 接手时从哪里开始

| 目标 | 仓库线索 |
| --- | --- |
| 替换原页签和搜索作用域 | [PanelWindow.Nav.cs](../src/ui/PanelWindow.Nav.cs)、[PanelWindow.Ui.cs](../src/ui/PanelWindow.Ui.cs)、[PanelWindow.Search.cs](../src/ui/PanelWindow.Search.cs)。核对路由、懒加载、快捷键、刷新、拖放和状态恢复。 |
| 文件库升级兼容 | [Settings.cs](../src/core/Settings.cs) 保存时保留旧键的值；升级行为见 [UPGRADE.md](UPGRADE.md)。 |
| 桌面收纳与外观 | 桌面文件夹图标由 [DesktopFileIcons.cs](../src/ui/DesktopFileIcons.cs) 提供；[DropSpec.cs](../src/core/DropSpec.cs) 继续供桌面收纳和外观使用。 |
| 复用识别与入口 | [Catalog.cs](../src/core/Catalog.cs)、[NativeScanner.cs](../src/core/NativeScanner.cs)、[StoreAppScanner.cs](../src/core/StoreAppScanner.cs)、[PortableScanner.cs](../src/core/PortableScanner.cs)、[LaunchEntries.cs](../src/core/LaunchEntries.cs)、[StartupManager.cs](../src/core/StartupManager.cs)。复用已有发现证据、启动和授权，不把 `AppItem` 强行当作安装清单行。 |
| 核对软件详情 | [SoftwareInventory.cs](../src/core/SoftwareInventory.cs) 建立安装实例，[SoftwareDetails.cs](../src/core/SoftwareDetails.cs) 提供位置规则和目录预览，[SoftwareSystemLinks.cs](../src/core/SoftwareSystemLinks.cs) 补查后台行为，[SoftwareStorage.cs](../src/core/SoftwareStorage.cs) 统计占用，[SoftwareManagementView.Detail.cs](../src/ui/SoftwareManagementView.Detail.cs) 渲染详情。 |
| 复用窗口交互 | 沿用现有主题和缓存页导航。如需独立的长期窗口，通过 [AppWindows](../src/ui/AppWindows.cs) 创建 `Workspace`。键盘、Esc、确认、未保存保护按 `AGENTS.md`；核心规则不依赖 WPF。 |

已调研的成熟参考，尚未集成：

- [BCUninstaller](https://github.com/BCUninstaller/Bulk-Crap-Uninstaller)：参考多来源建立软件清单和区分已登记／推断发现。
- [BleachBit 的 Chrome 规则](https://github.com/bleachbit/bleachbit/blob/master/cleaners/google_chrome.xml)：参考按软件、按用途描述路径；不执行清理规则，也不把规则匹配当成目录归属的证明。
- [WinGet 安装工作流](https://github.com/microsoft/winget-cli/blob/master/src/AppInstallerCLICore/Workflows/InstallFlow.cpp)：参考受控安装过程的前后核对，并非对任意已打开向导的识别方案。
- [PowerToys](https://github.com/microsoft/PowerToys)：参考浮层与目标窗口配合的交互。没有找到能覆盖任意第三方安装向导的可直接复用方案。
- 已落地的位置规则参考 [VS Code 命令行](https://code.visualstudio.com/docs/configure/command-line)、[VS Code 便携模式](https://code.visualstudio.com/docs/setup/portable)、[pip 配置](https://pip.pypa.io/en/stable/topics/configuration/) 和 [pip 缓存](https://pip.pypa.io/en/stable/cli/pip_cache/)。MSI 缓存通过 Windows Installer 的产品信息接口读取。规则只查询路径和元数据，不执行第三方软件。

## 验收与交付

第一阶段至少验收以下场景：

1. 新装以及从 `showFilesTab=false` 的旧配置升级，都显示四个正确页签。文件库的入口退场，但原目录、文件及旧来源配置不变；旧来源不被软件扫描接管。
2. 默认清单与「全部」的可见应用、名称、图标和顺序一致。同一安装的多来源证据合并到同一实例；同名不同版本或路径的安装不误合并。没有磁贴的共享运行库不进入默认清单。
3. 在面板登记单文件便携程序，能核对实际 EXE 与登记来源；重复登记同一个实例不新增一条。不移动文件、不建系统快捷方式、不改默认。汉化或备用入口只在用户明确选择时启动。
4. 从清单或磁贴进入详情只看到当前实例。空项和去除的技术栏目不占位；占用不重复计算，后台行为不重复显示同一个任务。约 1059 宽仍使用双栏，更窄时切到单栏，切换保留当前应用和已展开的栏目。刷新和返回保留筛选、选择与滚动；隐藏、启动和自启行为无回归。
5. 详情无卸载、清理或修改自启的按钮。已知路径的缺项说明找不到、磁盘未就绪、权限、链接或统计上限等原因；位置恢复后刷新，保留当前软件并更新统计。宽窗和窄窗都可选择复制完整路径或一段文字，右键的整条复制和定位仍可用。
6. 桌面收纳仍可显示图标、拖放、操作文件及撤销；外观的背景拖放照常。新界面支持键盘访问和返回。

第二阶段另验：支持换盘的新装、沿用已有目录的升级、D 盘不可用、不允许自行选目录的组件、Python／Node.js／npm，以及无法确认身份的向导。提示不代替用户操作；推荐位置与装后实际位置始终可区分。向导跟随、混合 DPI／多屏等实机行为单独验收。

实现后同步更新 [README.md](../README.md)、[产品规则](PRODUCT-RULES.md) 和必要的升级说明。调整页签、设置和窗口行为测试，区分文件库专属断言与桌面收纳等共享行为；新增套件在 `tests/run-tests.ps1` 中登记 `Invoke-Suite`。编译前按 `AGENTS.md` 关闭正在运行的 CloverStart，再用 **Windows PowerShell 5.1** 跑两道闸门：

```powershell
C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File build.ps1
C:\WINDOWS\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1
```

通过标准：构建退出 0、输出 `OK: ...\CloverStart.exe`，全量测试失败 0 项。

## 新对话可直接粘贴

> 请在 `E:\CloverStart` 阅读 `E:\CloverStart\AGENTS.md` 和 `E:\CloverStart\docs\SOFTWARE-MANAGEMENT-HANDOFF.md`。以本文「第一阶段」为软件管理现行规则，按当前任务修改；只有明确要求时才接入第二阶段的安装路径建议。修改行为后同步 README 和产品规则，用 Windows PowerShell 5.1 跑构建和全量测试。
