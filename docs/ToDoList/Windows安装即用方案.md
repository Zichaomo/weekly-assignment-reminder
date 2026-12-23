# Windows 安装即用方案

评审稿 · 2026-12-03 · 源码基线 `5f608b9`。本方案接续 [Windows 桌面迁移方案](Windows桌面迁移方案.md)，规定从同学拿到安装包，到第一次看到作业，再到应用内升级的交付方式。

## 首版交付给谁，怎样算完成

**交给同学一个完整安装包。** 北化学生在个人 Windows x64 电脑上双击安装，用普通用户权限打开 WPF 桌面程序，在学校认证窗口完成登录。程序自动刷新课程、检索作业并生成本地预览。没有近期作业时，成功检索后的空清单和“近期无作业”预览也算完成。

| 已确认的取舍 | 对首版的影响 |
| --- | --- |
| 目标为校内 Windows 10/11 x64 个人电脑，首发 WPF | 开发阶段可借现有 Web 控制台验证打包。对外以能走完首次引导的 WPF 安装包验收 |
| 接受较大的完整安装包 | 随包交付桌面与 Python 运行依赖，复用系统 Edge。安装过程可离线完成，首次登录与作业检索需要连接学校平台 |
| 看到作业及本地预览即可完成 | 群机器人、个人提醒和定时发布留在向导末尾按需配置。首次安装成功与向群里发送消息无关 |
| 首版包含应用内自动更新 | 第一版安装时就要具备发现、下载和应用第二版的能力。发布前用两个真实版本演练 |
| 首版只做全新安装 | 安装版使用独立的用户数据和任务归属，同机源码版独立使用。后续安装版之间的升级保留安装版数据 |

**Windows 10 需要单独验证。** Playwright 当前的 Python 系统要求列出 Windows 11+。建议选定实际要覆盖的 Windows 10 版本（首测 22H2 x64），在该版本上运行整套随包驱动、Edge 登录、检索和更新用例。若失败，记录失败组件与版本，再决定适配方案。发布页只标注通过验收的系统，Win10 的结果单独列出。[Playwright 系统要求](https://playwright.dev/python/docs/intro#system-requirements)

## 同学第一次打开会看到什么

| 用户看到的步骤 | 程序完成的工作 | 中断后怎样继续 |
| --- | --- | --- |
| ① 双击安装，选择“打开每周作业提醒” | 为当前 Windows 用户安装，建立开始菜单入口。自动检测系统版本、空间、随包后台和 Edge，启动后验证连接的是本安装实例 | 空间不足提示所需空间。缺 Edge 时提供微软官方下载入口和“重新检测”。学校或更新服务暂时不可达时仍能安装、打开程序 |
| ② 点击“登录北化在线” | 使用自己的学校账号登录，按学校页面提示完成验证码。保存凭据时沿用当前 Windows 用户的 DPAPI 加密，向导显示验证结果。用户无需填写解释器路径 | 取消、超时或账号错误时停在登录步骤，保留“重新登录”。使用已验证的会话续办 |
| ③ 看到“正在读取课程和作业” | 顺序执行课程表刷新、检索和已有的按需补正文流程。显示正在处理的课程与进度。默认使用当前产品的日期和受众规则 | 保存当前账号、步骤与关联任务 ID。窗口重开先查运行记录，避免重复检索。部分课程失败时显示具体课程，可重试或先查看已读结果 |
| ④ 看到作业列表和“预览提醒” | 自动生成本地预览，可查看班级与个人两份文案。有作业展示作业，无作业显示已检查的范围。末页提供“开始使用”和可选的“配置推送与定时” | 学校访问失败、预览失败和成功的空结果分别呈现。未完成步骤可在下次启动或管理菜单继续 |

现有 `complete_setup` 只写入完成标志，现有向导要求用户关掉指引后手动检索。安装版需把“稍后继续”和“已完成”分开。仅在当前账号已验证、首轮检索覆盖符合要求、对应预览已生成时记录完成。沿用 revision 冲突检查，换账号后重新判断。源码版控制台的部署行为另有测试覆盖。[首次部署接口](../../data/local_settings.py) · [现有引导](../../data/ui/js/settings.js) · [后台任务入口](../../data/server.py)

## 安装包里装什么

建议首版采用 **Velopack + WPF 自包含发布 + 私有 Python 运行时**。安装和更新使用同一个产品标识、一套版本号、一份发布内容。学校认证仍使用 Playwright 控制已有 Edge。当前 `setup.bat` 需要用户已有 Python 并在线运行 pip，适合继续作为源码开发入口。[现有部署脚本](../../setup.bat) · [Velopack 的 WPF 集成](https://docs.velopack.io/getting-started/csharp) · [发布产物](https://docs.velopack.io/distributing/overview)

| 随包内容 | 打包和验证方式 |
| --- | --- |
| WPF 主程序与 .NET Desktop 运行时 | 生成 `win-x64` 自包含发布目录。桌面程序与后端作为一版发布，关于页面显示安装版本。在没有 .NET SDK、未配置开发工具 PATH 的干净试装机验证 |
| 应用私有 CPython、项目模块、Playwright、Pillow | 在构建机锁定解释器、wheel 和传递依赖版本，按 x64 ABI 将依赖放入应用目录。包含 Playwright 的 Node 驱动、Pillow 原生模块与所需 DLL。若采用官方嵌入包，显式配置 `._pth`，验证 `python.exe` 和 `pythonw.exe` 均能导入项目模块、启动子进程、打开 Edge 和解码图片。[Python 嵌入分发](https://docs.python.org/3.14/using/windows.html#the-embeddable-package) · [Playwright 浏览器渠道](https://playwright.dev/python/docs/browsers) |
| 后端脚本、界面资源和功能依赖 | 以构建清单收集运行文件，逐项检查可选渠道。例如桌面微信模块另用 `uiautomation` 和 `pywinauto`，安装包展示该渠道前须随包验证这些依赖。包内只含公开默认配置，检查无开发机凭据、会话、数据库、日志和课程材料。[渠道实现](../../data/wechat_send.py) |

构建产物分两类。同学只需下载一个稳定版 `Setup.exe`。发布者另外上传用于客户端更新的版本索引、完整更新包及校验材料。先上传并验证包，最后切换索引。首版用完整更新包验证可靠性，记录下载体积、展开空间和低带宽耗时，再决定是否启用差分。

## 用户数据、后台和定时任务怎样跨版本工作

| 当前代码约束 | 安装版设计与检查点 |
| --- | --- |
| 配置支持部分环境变量，登录资料、名单、手动作业、图片和台账仍多处按脚本目录定位 | 增加统一的“程序目录”和“用户数据目录”。安装版数据固定放在 `%LOCALAPPDATA%\BUCTHomeworkReminder\UserData\`，位于包管理器可替换或卸载的程序树之外。Web、WPF、登录子进程与无人值守的定时入口使用同一解析方式。SQLite、图片、Edge profile、设置、日志和锁逐项归位。源码运行沿用旧路径。[登录路径](../../data/login.py) · [课程和名单](../../data/scrape.py) · [缓存](../../data/cache_store.py) · [通知台账](../../data/notify.py) |
| 源码后台默认在本机 8277，已安装的另一份程序可能占用该端口 | 安装版与桌面迁移方案共用实例识别。先校验用户、安装实例及兼容 API。端口冲突时为本安装版选择可用的回环端口并把实际地址交给 WPF。验收时同时启动源码版，核对两边列表、设置和停止操作的归属 |
| 计划任务使用固定名称、当前解释器和脚本绝对路径。现有归属检查也比对脚本路径 | 安装版按产品及 Windows 用户区分任务，任务动作使用跨版本稳定的运行入口。注册、状态查询、授权助手和卸载清理须一起识别新归属。首次引导只展示可选配置。已有源码任务的触发、目标和启用状态保持原值，安装、更新和卸载均核对任务定义。[任务定义与归属](../../data/schedule_control.py) · [任务状态](../../data/schedule_status.py) · [定时执行](../../data/task_run.py) |

## 应用内自动更新与卸载

建议的默认体验是**启动后自动检查并下载，下一次空闲启动自动生效**。下载期间可以继续用。用户也可以点“现在重启更新”。在首次向导、学校登录、抓取、定时发布或编辑未保存时延后切换。这个时机和下述卸载默认值属于方案建议。

1. **检查和下载。** 使用固定 HTTPS 稳定版发布地址，为校内用户实测校园网和校外网络的可达性。超时或断网时继续使用当前版本，之后自动重试。在管理页显示当前版本、待安装版本和最近失败原因。发布者签署安装程序及更新组件。发布索引也需有客户端可验证的发布者签名，索引绑定包的版本、架构及摘要。索引验签属于项目发布流程，构建时只向客户端嵌入验证公钥。校验失败时丢弃候选包，继续使用已知可用版本。[Velopack 签名说明](https://docs.velopack.io/packaging/signing)
2. **切换。** 在 WPF 启动入口尽早接入 Velopack，并通过 `SetAutoApplyOnStartup(false)` 接管默认应用时机。更新器与 Python 后台、定时执行入口使用同一把跨进程维护锁。原子检查空闲并进入维护状态，忙时延期。进入维护状态后暂停接收新任务，正常关闭本安装实例的后台及文件句柄，再调用更新器。维护窗口碰到定时触发时保留待执行信息，退出维护后按原有补推与去重规则处理。源码版的“更新后台”只重载本地代码，安装版的“检查更新”更新整套桌面与后台。[Velopack 更新流程](https://docs.velopack.io/integrating/overview) · [现有后台重启](../../data/restart_backend.py)
3. **健康检查与回退。** 新版首次启动先验证后台握手、数据库可读和本地列表，再恢复正常任务调度。数据库结构升级前备份一致的 SQLite 快照与需要迁移的设置。保留一个经验证的旧完整包及对应快照，健康检查失败时由独立恢复入口还原，并跳过该故障版本。保持维护互斥直到切换成功或回退完成，避免回退覆盖已产生的新作业或发送台账。用故障注入验证该流程，回退能力需要项目实现。
4. **卸载。** 建议系统卸载入口默认保留用户数据，同一 Windows 用户重装可恢复。同学需要清除个人数据时，在应用内选“清除本机数据并卸载”，先显示清除范围并确认。两条路径都先处理运行中的后台，仅清理经归属校验的本产品计划任务。若任务清理被拒，提示原因并允许重试，避免留下指向已删除程序的任务。UI 交互放在应用正常流程，卸载钩子只做能快速完成的清理。

## 开发顺序与发布验收

| 阶段 | 可检查的交付物与通过条件 |
| --- | --- |
| 1 · 打包验证，可与 WPF 开发并行 | 先写目录隔离和子进程路径回归。在无开发工具、无系统 Python 的普通用户环境，从完整安装包启动随包后台并读取隔离数据。报告 Windows 10/11 的具体版本、包大小和展开空间 |
| 2 · 首次使用 | 先把首次引导验收写成失败用例。WPF 在干净账户走通安装、登录、刷新、检索、空/非空列表和双预览。另测无 Edge、断网、验证码取消、检索部分失败、关窗续办及中文用户名。完成指引时群发送次数和新增计划任务数均为零 |
| 3 · 真实更新链 | 从已安装 A 版在应用内自动获取 B 版，同时更新前台和私有后台。验证下载中断、签名错误、磁盘不足、更新碰到定时运行、重启失败与回退。检查已保存账号可用、手动作业、图片和发送台账完整，定时执行入口可解析，重复发送为零 |
| 4 · 对外交付 | 在普通用户干净 Windows 环境从实际候选安装包验收，分别记录 Win10/11 结果。演练保留/清除数据卸载、重装，以及源码版与安装版并存。用隔离 fixture 和替身完成自动化。学校登录走专用测试账号或本人授权的真机交互。实发验证仅限测试群 |

既有 [部署与冲突用例](../../tests/test_local_settings.py)、[运行路径用例](../../tests/test_runtime_paths.py) 和 [定时任务用例](../../tests/test_schedule_control.py) 可作回归基线。各阶段的本机验收结果见下方记录。

### 第一阶段本机记录

`0.1.0-trial.3` 使用 Velopack 1.2.161 打包。CPython 3.14.11 取自 Python 官方 Windows x64 NuGet 包，打包时排除随包 pip 和开发文件。Python 模块路径由 `python314._pth` 固定。Playwright、Pillow 及传递依赖使用锁定的本地 wheel，安装包构建过程中可从本地依赖完成还原和组装。[构建脚本](../../packaging/buildWindows.py) · [后端文件清单](../../packaging/backend-files.json) · [Python 依赖锁](../../packaging/requirements-win-x64.txt) · [Velopack 打包文档](https://docs.velopack.io/packaging/overview)

默认程序目录为 `%LOCALAPPDATA%\BUCTHomeworkReminder.Desktop`，用户数据目录为同级 `%LOCALAPPDATA%\BUCTHomeworkReminder\UserData`。安装版后台使用独立的回环端口和实例标识。试用包的定时面板不接管源码版计划任务，桌面微信渠道留待完成随包依赖验证。

Windows 11 25H2（26200）上的同版便携包验收覆盖中文安装路径、无开发工具的 PATH、端口冲突、自带 Python 和 Pythonw、Pillow 解码、Edge 离线页面、手动作业持久化、后台重启及与源码版共存。安装器约 128.4 MiB，便携包约 121.3 MiB，便携目录展开约 293.1 MiB。最终安装器在两个试装目录解包时均收到 Windows 的拒绝访问错误。前一候选包已通过安装钩子，随后因系统拒绝写入开始菜单和卸载注册表而退出。完整普通用户安装及 Windows 10 仍待独立环境验收。候选包未签名。

复验脚本 `tests/windows_installer_smoke.ps1` 接收 `-Installer` 和新的 `-TrialDirectory`。使用便携 ZIP 时添加 `-PortableArchive`。测试的 Edge 页面不访问学校服务，测试数据写入试装目录。

### 第二阶段首次使用记录

安装版 WPF 首次打开时显示引导，也可以在主窗口点击「首次使用」续办。学校账号保存后依次验证登录、刷新课程、检索作业和在线测试，再按现有桌面规则补正文。缺少 Edge 时可以打开微软下载页，安装后点击「重新检测」。[Microsoft Edge 下载](https://explore.microsoft.com/en-us/edge/download)

「稍后继续」保留后台任务和已完成步骤。关窗重开后显示同一任务的进度。课程检索不完整时显示需要重试的课程名称，预览失败时可直接重试预览。更换学校账号后从登录重新开始。默认检查未来 7 天，近期没有作业也会生成班级和个人两份本地预览。只有点击「开始使用」才记录完成。向导也提供查看推送设置的入口。

隔离验收用真实 WPF 窗口及本地后台，覆盖缺 Edge、取消登录、关窗重开、同一任务续办、部分课程重试、两份可见的本地预览和显式完成。后端回归另覆盖课程刷新失败、旧检索结果、预览失败、空清单及账号更换。测试期间无真实群发送及计划任务注册。学校实际验证码、独立普通用户完整安装和 Windows 10 仍需真机走查。[桌面验收](../../tests/desktop_first_use.ps1) · [后端回归](../../tests/test_first_use.py)

`0.1.0-trial.4` 的独立解压包和 Velopack 便携包均在 Windows 11 25H2（26200）上通过运行验证，覆盖中文路径、纯系统 PATH、首次打开向导、端口冲突时启动独立后台、手动作业持久化、自带 Python 和 Pythonw、Edge 离线页面及后台重启。复验脚本分别接受 `-StandaloneArchive -ExpectFirstUse` 和 `-PortableArchive -ExpectFirstUse`。[试用包验收脚本](../../tests/windows_installer_smoke.ps1)

2026-12-12，管理员权限下完成 Velopack 1.2.161 打包。360 于 11:04 将未签名的 `Setup.exe` 以 `HEUR/QVM202.0.0251.Malware.Gen` 隔离，试装暂停。该安装器的 SHA-256 为 `13250f641193968082647a162c0862228e081e87285596b92505fef016e934e3`。`Setup.zip` 含同一安装器，作为本地核查样本。两个文件均暂停交付。

静态核查确认安装器和启动器的机器代码与通过 NuGet 签名验证的 Velopack 模板一致。安装器中的完整包与同版 `.nupkg` 逐字节一致，包内 1,741 个应用文件与此前验收的构建目录一致。安装器的只读数据段变化对应嵌入包的偏移与长度，另有资源变化。静态核查不足以确认误报。该候选包的中文显示名另有编码错误，重新打包时需要纠正并复验签名与安装。[Velopack 签名说明](https://docs.velopack.io/packaging/signing) · [360 官方申诉入口](https://fuwu.360.cn/shensu)

同日按离线构建流程重新生成 `0.1.0-trial.5`。发布元数据和启动器文件名中的「每周作业提醒」均已核对。Velopack 和 .NET 依赖的 NuGet 签名通过验证，CPython 包的 SHA-256 与构建锁定值一致。新安装器和启动器的机器代码与官方模板一致，安装器、便携包和构建目录的 1,741 个应用文件一致。`Setup.exe` 未签名，SHA-256 为 `f1cd3b46611550b768fc7fb345eb539acb551d4cf1888e07958bf80f586842f7`。

用户确认 360 放行后，在 Windows 11 25H2（26200）试装。安装器起初沿用了管理员打包目录的 NTFS 权限。恢复该安装器对发布目录的权限继承后，SHA-256 保持一致，普通用户可以启动 Setup。普通用户试装完成解包和安装钩子，写入开始菜单快捷方式和卸载注册表时收到拒绝访问。复用该次解包结果以普通权限运行，首次使用引导、随包 Python 和 Edge、手动作业持久化及后台重启全部通过。管理员权限下在新的试装目录完成整套安装和运行验收，系统卸载项已核对指向该试装目录。普通用户完整安装仍待独立环境验收。复验解包后的程序可使用 `-ReuseExtraction -ExpectFirstUse`。[验收脚本](../../tests/windows_installer_smoke.ps1)

拒绝访问复查使用同一 SHA-256 的 `trial.5`。受限执行环境无法以写入权限打开试装快捷方式和卸载项。经授权的普通 Windows 进程可以请求开始菜单目录的创建文件权限、卸载父键的创建子键权限和试装卸载项的写入权限。保留用户原生环境直接启动 Setup 后，确认安装器没有提权，解包与安装钩子成功，但 Setup 自身保存快捷方式和写注册表仍分别返回 `0x80070005` 和系统错误 `5`。资源管理器启动试装在限时内未生成安装日志。现有记录尚未定位拒绝 Setup 写入的组件，普通用户完整试装仍未通过。[Velopack 的每用户安装说明](https://docs.velopack.io/packaging/operating-systems/windows)

### 12 月 13 日安装修复与验收方案

1. **诊断分阶段留证。** 完整 Setup 试装开启详细日志并产生 `setup-diagnostics.json`。分别记录启动、解包、安装钩子、快捷方式写入、卸载项写入及最终退出码。两个系统入口都必须指向本次试装目录，才能继续验证桌面和后台。使用原 `trial.5` 重现了退出码 `1`，解包与钩子成功，两个系统入口仍指向旧试装。Velopack 1.2.161 源码确认卸载项写入 `HKCU`。普通用户进程可以用完整权限打开该卸载父键。系统跟踪的管理员提示被取消，尚无法确定 Setup 中被拒的具体系统调用。[试装脚本](../../tests/windows_installer_smoke.ps1) · [Velopack 注册表实现](https://raw.githubusercontent.com/velopack/velopack/1.2.161/src/bins/src/windows/registry.rs)
2. **修复发布目录的文件继承。** Velopack 先在打包临时目录生成产物，再按原字节复制为发布目录中的新文件。新文件继承父目录权限，生成校验清单后再发布整套文件。所选安装器缺失时不会发布。文件身份、校验清单和候选包缺失回归通过。Windows 上另以受保护 ACL 的测试文件验证了发布文件继承权限且 SHA-256 一致。[构建脚本](../../packaging/buildWindows.py) · [打包回归](../../tests/test_windows_packaging.py)
3. **验证每用户 MSI 作为备选。** `--per-user-msi` 使用 Velopack 的 `PerUser` 模式，同时保留同版 Setup。构建后核对安装上下文和校验值，再用普通 Windows 账户在隔离目录安装。验收包含开始菜单、卸载项、首次使用、后台独立性和本地数据，应用内更新及卸载另需真机复验。两次普通打包在复制 `vcruntime140.dll` 时被 Windows 拒绝，后续管理员打包提示被取消。`trial.6` 尚未生成 MSI，试装待打包后继续。[Velopack 安装器说明](https://docs.velopack.io/packaging/installer)

### 12 月 15 日每用户 MSI 试装

获批后以管理员权限重新编译并打包 `trial.6`，随后用同一已编译目录直接启动 Velopack 复验。两次都在 Velopack 预处理复制 `python/vcruntime140.dll` 时收到拒绝访问，`trial.6` 发布目录未生成。DLL 的 Microsoft 签名有效。普通用户进程用 .NET 将同一文件复制到独立的同层级中文路径，复制与 SHA-256 核对均成功。

从此前已放行的 `trial.5` Setup 读取内嵌完整包，并核对二者的 SHA-256。用 Velopack 1.2.161 自带的 MSI 构建器，以原样应用文件生成独立试装样本。MSI 声明每用户安装、无需提权，并支持传入独立安装目录。样本未签名，SHA-256 为 `b0f8e0e5eda91f351c51462b569ac3a2b0624893de907642426bc49e2c9cc86f`。

普通用户执行样本时，Windows Installer 在写入 `current/python/vcruntime140.dll` 报错 `1310`，退出码为 `1603`。已核对回滚后没有本次试装的程序文件、开始菜单快捷方式或卸载项。所查 Windows Defender、代码完整性和 AppLocker 日志没有对应记录，尚未定位拒绝写入的组件。系统级跟踪应以这次可复现的 DLL 写入为目标。普通用户完整安装仍未通过。[MSI 试装诊断](../../tests/artifacts/installer-trial5-msi-b975b1855fbe4d76abe68411e9148c2c/msi-diagnostics.json) · [Windows Installer 错误说明](https://learn.microsoft.com/en-us/windows/win32/msi/windows-installer-error-messages)

### 文件跟踪与 `trial.6` 普通用户试装

Windows 文件跟踪的采集进程以管理员权限运行，Velopack 复现进程保持普通权限。首轮跟踪丢失了部分记录。随后按进程 ID 复验，找到了目标 DLL 的 9 次打开或创建操作，返回状态均为 `0x00000000`。这次没有复现此前的拒绝访问，现有证据无法确认哪一组件造成了早先的拒绝。[DLL 跟踪摘要](../../packaging/.work/installer-diagnosis-617b0fe8/dll-pid-trace-c0a7f3ba/dll-events.json)

Velopack 在限时内未结束，但其临时目录中的 `trial.6` MSI 已可读取并通过每用户安装标志、文件表和内容校验。试装 MSI 未签名，SHA-256 为 `0c9e4aa3ef864d0d318629bca683c9d3022a8d8ef1c2a1803f2350ac92b5cf95`。它在 Windows 11 25H2（26200）的普通用户会话中安装成功，退出码为 `0`。开始菜单快捷方式、应用卸载项和 Windows Installer 的当前用户产品登记均已核对。已安装 `vcruntime140.dll` 的 SHA-256 与原文件一致。首次使用向导、随包 Python 和 Edge、本地作业持久化及后台重启通过运行验收。试装条目暂留在本机并指向隔离目录，`trial.6` 尚未成为正式发布目录，也尚未验收安装版更新和卸载流程。[普通用户 MSI 诊断](../../tests/artifacts/installer-trial6-msi-c73e7b3817804439b06ebd02150ea9bc/msi-diagnostics.json)

原登录与部署优化留下三项实机验收：在另一台 Windows 电脑从零安装并核对课程初始化，测试新录入账号实际遇到的验证码，复测源码版后台更新后能否自动恢复。最后一项曾出现旧进程退出后服务未恢复的情况，可用独立进程演练与安装版更新一并验证。[原始记录](../history/登录与部署优化.md)

### 第三阶段 · 签名检查和下载

安装版启动后自动检查，每 30 分钟重试。管理与设置的后台维护页显示当前版本、已下载版本和最近检查失败原因，并支持手动检查。客户端从随包配置指定的 HTTPS 目录读取索引和签名，拒绝重定向，并用发布公钥校验索引。下载先写入隔离的临时文件，核对产品、版本、频道、架构、包大小及 SHA-256 后移入用户数据下的更新缓存。离线重开会重新验证缓存，缺少发布配置时不发出请求。[更新检查](../../desktop/HomeworkReminder.Desktop/InstalledUpdates.cs) · [下载校验](../../desktop/HomeworkReminder.Desktop/AppUpdateFeed.cs)

构建时用 `--update-feed` 和 `--update-public-key` 指定固定发布目录及 RSA 公钥。PowerShell 发布脚本接受已有 RSA 签名对象，把同一版本的 Velopack 完整包、`update.json` 和独立的 RSA-PSS/SHA-256 签名写入一个新目录。发布时完整包应先可用，再公开索引和签名。生产发布地址和发布者公钥尚待配置。[构建选项](../../packaging/buildWindows.py) · [发布索引脚本](../../packaging/New-WindowsUpdateFeed.ps1) · [回环 HTTPS 验收](../../tests/windows_update_feed.ps1)

Windows 11 本机隔离验收以 `0.1.0-trial.5` 作为检查端的当前版本，用临时发布密钥签署索引，经回环 HTTPS 下载真实 `0.1.0-trial.6` 完整包。下载大小为 127,161,017 字节，SHA-256 与原包一致。回归覆盖签名错误、下载中断、取消、磁盘不足、同版本变包和缓存损坏。新版普通用户 WPF 的更新状态可见，本地手动作业和随包后台通过既有重启冒烟。[更新回归](../../tests/windows_updates/Program.cs) · [安装冒烟](../../tests/windows_installer_smoke.ps1)

### 第三阶段 · 同卷切换和回退

维护页的「重启安装更新」启动随包的单文件更新程序。新版先由 Velopack 展开到安装盘上的独立目录，更新程序核对签名索引、完整包摘要、版本和展开后的程序文件。原桌面和后台在准备期间继续运行。准备通过后，更新程序获取维护锁，让后台和桌面正常退出，并生成一致的 SQLite 快照。已经安装的 Python 分别处理切换前的准备和切换后的检查，独立更新程序负责目录操作。 [Windows 更新器参数](https://docs.velopack.io/reference/cli/content/update-windows) · [单文件部署说明](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/)

更新程序在事务中记录准备、旧版保留、新版检查及结果，以同卷目录改名保留旧版。新版在独立数据副本上检查桌面启动、后台握手和作业列表。失败时恢复旧目录并记录该候选版本；更新进程中断后，可从该次更新目录运行 Recover.cmd 读取事务并恢复。 [切换事务](../../desktop/HomeworkReminder.UpdateWorker/Transaction.cs) · [阶段检查](../../data/update_worker.py) · [Windows 切换和回退验收](../../tests/windows_update_switch.ps1)

拆分运行库前的 Windows 隔离测试通过了单文件更新程序启动自检与切换中断恢复。完整包展开报 Windows 错误 5。360 的记录对应 Velopack 在暂存目录创建随包 Python 的 `vcruntime140.dll`，归类为关键 DLL 文件创建行为。核对该 ZIP 条目与原安装目录的 SHA-256 一致，原文件的微软数字签名有效。[当时的展开日志](../../tests/artifacts/switch-e6c9a7e5e5fb/Profile/BUCTHomeworkReminder/UserData/updates/bb2e413693994fef9a378a5f142787a1/velopack.log)

完整离线安装包继续提供私有 Python 和依赖。使用构建脚本的 `--update-only` 生成应用更新包，输出到 `packaging/releases/updates/<version>/`，供发布签名脚本使用。Windows 更新程序在展开前核对 Python 发行包、依赖锁及模块路径设置对应的运行库标识。同一个安装首次成功切换时，将私有运行库同卷改名到版本化的安装子目录，后续版本复用它。运行库版本需要改变时，通过对应的完整离线安装包更新。应用更新需从包含这个更新程序和运行库标识的安装版开始。[打包脚本](../../packaging/buildWindows.py) · [更新包发布脚本](../../packaging/New-WindowsUpdateFeed.ps1)

同机隔离验收中，用具备新版更新器的 `trial.6` 基线成功安装了正式构建脚本生成的 `trial.8` 应用更新包。原 `vcruntime140.dll` 和旧版桌面的文件标识保持一致，手动作业、图片和推送台账通过核对。[成功切换事务](../../tests/artifacts/switch-8cd17820c89e/Profile/BUCTHomeworkReminder/UserData/updates/afc45b90d96b448c883006622183f333/transaction.json)

已有独立运行库的基线也成功升级，事务跳过了运行库迁移。候选后台故障触发的自动回退和模拟迁移后中断时的独立恢复均完成，原 VC DLL 文件标识与本地数据校验一致。`trial.8` 更新包另通过临时发布签名及本机 HTTPS 下载校验。[复用事务](../../tests/artifacts/switch-e249d38f3f50/Profile/BUCTHomeworkReminder/UserData/updates/97f7096e69c5401e9bd1a003101f6de8/transaction.json) · [自动回退](../../tests/artifacts/switch-c8eb6ce35397/Profile/BUCTHomeworkReminder/UserData/updates/19e61e9cf5514e00b56a12a8a28f8acd/transaction.json) · [中断恢复](../../tests/artifacts/switch-d28885663a38/Profile/BUCTHomeworkReminder/UserData/updates/dbda581872534f8898fdf87d1e471a1f/transaction.json)

### Beta 发布前待办

- [ ] **成品无干预安装。** 用干净的普通 Windows 账号，保持 360 开启，全程无需管理员权限、手动放行或白名单。Setup 与 MSI 若均交付，则分开验收。各自记录安装、首次启动、后台握手、作业列表及注册信息。当前没有可用的干净账户，本机既有安装登记保留。
- [ ] 在实际安装版复验应用内升级、正常卸载、保留数据重装，以及驻留后台与缓存的清理。
- [ ] 核对实际交付产物的 Authenticode 和 SHA-256。若 360 拦截，保留进程、目标、时间和发布文件证据，经授权再决定是否通过官方渠道复核。
- [ ] 在计划支持的 Windows 10 版本重复对应验收。

2026-12-22 的构建机 360 拦截、手动放行、成品待验、应用更新和事务清理结果已分别记录。[Windows 桌面版 Beta 验收报告](Windows桌面版Beta验收报告.md)
