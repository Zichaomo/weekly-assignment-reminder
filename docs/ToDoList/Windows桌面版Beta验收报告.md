# Windows 桌面版 Beta 验收报告

2026-12-22 · Windows 11 25H2 x64（26200）· 当前 Windows 会话未提权。验收时检查了 `360tray` 和 `ZhuDongFangYu`，主动防御服务处于运行状态。

## 发布判定

**暂缓 Beta 发布。** 成品安装包无干预验收为独立门槛，当前待验证。本机已有 Setup 和 MSI 安装登记，保留现有登记和数据。便携包和本地更新测试使用隔离程序目录、配置和作业。未向任何群发送验收消息，未提交外部样本，未发布版本或推送仓库。

## 打包、安装与更新分别记录

| 环节 | 结果 | 证据和边界 |
| --- | --- | --- |
| 构建机完整打包 | `trial.10`、`trial.12` 已生成 | 两个标准产品版本均生成 Setup、每用户 MSI、便携 ZIP 和完整 `.nupkg`。`trial.12` 包含清理修复。Setup 与 MSI 的 Authenticode 均为 `NotSigned`。本机当日有用户手动放行记录。[trial.10 打包日志](../../tests/artifacts/windows-beta/canonical-a-pack.log) · [trial.12 打包日志](../../tests/artifacts/windows-beta/canonical-c-pack.log) |
| 构建机隔离产品打包 | 已观察到 360 自动阻止 | 两次隔离打包分别在生成 MSI、生成 Setup 的临时目录复制 VC DLL 时收到拒绝访问。下文列出与 360 记录对齐的一次。[MSI 打包日志](../../tests/artifacts/windows-beta/isolated-a-pack.log) · [Setup 打包日志](../../tests/artifacts/windows-beta/isolated-setup-pack.log) |
| 普通用户运行成品 Setup | 待验 | 需在干净普通 Windows 账户下测试实际交付的文件。记录安装退出结果、权限提示、360 提示、开始菜单、卸载登记、首次启动、后台握手、数据初始化和作业列表。 |
| 普通用户运行成品 MSI | 待验 | 若交付 MSI，重新从干净账户独立走相同流程，并核对每用户安装登记。既有 `trial.6` 普通用户试装是历史记录。 |
| Windows 上的应用内更新逻辑 | 回环 HTTPS 实机功能通过 | 用 `trial.10` 便携基线和实际构建的 `trial.11` 应用更新包，调用桌面使用的更新控制器和独立更新程序，完成检测、下载、校验、切换、WPF 重启和后台健康检查。测试客户端固定回环证书，生产证书链、实装版本的更新入口按钮及公开发布源待验。[实机结果](../../tests/artifacts/windows-beta/portable-online-213045/online-9d10da1738/result.json) |

### 360 记录与产物完整性

- 2026-12-22 21:15:04，360 自动阻止 `vpk.exe` 创建 `tests/artifacts/windows-beta/isolated-setup-temp/velopack/temp.1/PreprocessPackDirWin/python/vcruntime140_1.dll`，与 21:15:03 的 Velopack 拒绝访问日志对齐。调用发生在生成 Setup 的暂存阶段，该次隔离 Setup 未产出。另一次隔离 MSI 打包拒绝访问记录指向 `MsiPackage/current/python/vcruntime140.dll`，未取得对应的 360 事件明细。
- 用户此前反馈手动允许过一次，并报告有一次可能未及时允许。后续又反馈连续手动允许了一轮。后续放行涉及的进程、目标文件和事件时间尚无逐条对应证据。上述干预单独记录，本机本轮运行证据用于功能判定。
- 两份随包 VC DLL 的 Authenticode 均为 `Valid`，签名者为 Microsoft。`trial.10`、`trial.12` 的完整包条目与本机核验的 DLL 摘要一致。`vpk.exe` 和本轮已核对的安装器为 `NotSigned`。从本机 Velopack 1.2.161 NuGet 包分别比对了三种框架版本的 `vpk.dll`，与安装的工具 DLL 字节一致。该次隔离打包的暂存目标没有留下可直接核验的完整文件。

| 实际核对的文件 | SHA-256 | Authenticode |
| --- | --- | --- |
| Velopack 1.2.161 本机 `vpk.exe` | `A41486AC40F91C9923FF53DE27363FF3E6739B8C8A58802E650AFA55BC2E9F08` | `NotSigned` |
| `vcruntime140_1.dll` | `A7146C08F89FE5B04541AB507CDB59FF7B44534D4BA3C668A426C6450A03434E` | `Valid` |
| `vcruntime140.dll` | `D1F4225DF2CD877DBF130D5668A021DCE3F94118455FF5EC952061C30AFC9CE7` | `Valid` |
| `trial.10` Setup | `DB6E396FDCD61C62AF22FEFA81A3830DB49BFAA496868921EC5E22ECC6545D76` | `NotSigned` |
| `trial.10` 每用户 MSI | `D1715C6E84F5A45DD72DE06748E72975BE0F883754D9ACEEA1A0E507E4AD5F31` | `NotSigned` |
| `trial.11` 应用更新包 | `C28BB8FF7E3F98830909E48B93D6527D767D36547070B5FB771061505CEB7823` | `.nupkg` 通过测试发布签名和索引摘要校验 |
| `trial.12` Setup | `0962C170726D16C2EB0F4E378DB8468A13CBFD910C9A9165ECF4CC0D9508BAE7` | `NotSigned` |
| `trial.12` 每用户 MSI | `3DF51893A121CA664857535B6ED1A4024DACAABE1EF551A931003B62B86A3CEE` | `NotSigned` |

发行时建议使用可验证的发布者身份，经 Velopack 的构建签名流程对随版程序、更新器、Setup 和 MSI 签名和加时间戳，保持已有有效第三方签名，再对最终字节计算摘要和发布索引。成品签名和构建机 `vpk.exe` 发起的文件写入是两项不同的复验。出现拦截时保留安全事件、日志、进程和目标路径、操作、时间及摘要，核对来源后可评估 360 软件误报反馈。对现有证据的判定是已观察到行为拦截，360 尚未对其作出复核结论。送样、申诉及发布都待授权。[Velopack 签名文档](https://docs.velopack.io/packaging/signing) · [Microsoft SignTool](https://learn.microsoft.com/en-us/windows/win32/seccrypto/signtool) · [360 软件误报反馈](https://fuwu.360.cn/shensu)

## 实机功能与异常验收

| 用例 | 结果 | 实际覆盖 |
| --- | --- | --- |
| 便携包首次使用与生命周期 | 通过 | `trial.10` 和 `trial.12` 实测中文路径和普通权限启动、首次使用窗口、后台握手、可见的更新面板、作业列表、手动作业、关窗后后台驻留、重开、重复启动、端口冲突隔离、自带 Python、Edge 离线页面与后台重启。脚本通过接口停止隔离后台。系统托盘、开机自启和桌面一键完全退出仍待明确交付行为。[验收脚本](../../tests/windows_installer_smoke.ps1) · [trial.12 实机记录](../../tests/artifacts/windows-beta/portable-trial12.log) |
| HTTPS 下载中断 | 通过 | 客户端拒绝截断响应，未留下 `.partial`、有效候选包或 `active.json`。[中断证据](../../tests/artifacts/windows-beta/portable-online-213045/online-9d10da1738/interrupted.txt) |
| 更新包损坏 | 通过 | 测试服务器返回等长篡改文件，SHA-256 校验拒绝更新，未进入安装切换。[损坏证据](../../tests/artifacts/windows-beta/portable-online-213045/online-9d10da1738/corrupt.txt) |
| 新版后台健康检查失败 | 通过 | 独立签名测试包的后台主动退出。真实更新器自动恢复旧目录并重启，日志为 `rolled-back`，原程序文件身份和测试数据保留。 |
| 新版桌面启动失败 | 通过 | 独立签名测试包的 WPF 主程序无法启动。测试验证自动回退、旧版重启与数据保留。 |
| 后台退出被拒 | 通过 | 原后台的实际退出接口返回 409，当前版本和原后台 PID 保持，作业和数据仍能读取。 |
| 切换时程序文件被占用 | 通过 | 用无删除共享的 Windows 文件句柄占用旧版的桌面 DLL。目录切换被中止，记录 `aborted`，旧程序和 VC DLL 文件身份保持，后台恢复并能读取原作业。 |
| 切换中断与再次恢复 | 通过一处断点 | 在测试目录构造旧版目录与运行库已改名、新版还在检查的磁盘状态，调用真正的 `recover` 入口，核对恢复后的后台、作业、日志和数据。进程被强制结束或机器断电，以及直接打开桌面自动恢复待验。 |
| VC 运行库复用 | 首次迁移和后续复用均通过 | `trial.10` 到 `trial.11` 保持 `vcruntime140.dll` 的 NTFS 文件身份。另在基线已使用独立运行库的 Windows 实机目录中升级到 `trial.11`，日志跳过迁移，同一文件身份保持。更新包未包含私有 Python 和两份 VC DLL。[复用回归](../../tests/artifacts/windows-beta/shared-runtime-native.log) |
| 用户数据完整性 | 升级和回退通过部分覆盖 | 实际网络升级核对隔离账号的本机加密存储、会话占位、配置、手动作业、PNG 和推送记录的逐文件摘要，同时重读账号状态和作业列表。回退用例核对作业、图片和推送记录。真实学校登录和跨 Windows 账户还原未执行。 |
| 卸载和重装 | 待验 | 需检查程序、快捷方式、自启动条目或计划任务、驻留后台、更新缓存，以及用户数据保留和重装可读性。 |
| Windows 10 | 待验 | 本机记录仅覆盖 Windows 11。 |

### 更新器临时文件修复

先用 [清理断言](../../tests/windows_updates/assert_cleanup.ps1) 检查旧事务，复现成功切换后仍遗留 `candidate.nupkg`、`probe-profile` 和 `stage-*`。修复后，更新器在事务完成、回退或可确认的拒绝阶段清理自己的临时目录和重复候选包。事务日志、备份和确认可用的旧程序目录仍可用于诊断或恢复。若清理失败，写入 `cleanup-error.json`，并继续按已经确认的事务结果启动。恢复入口遇到无法确认的状态时保留恢复标记。修复后的 Windows 回归覆盖正常切换、两种健康检查失败、中断恢复、后台忙和文件占用，六项均通过。旧版本留下的历史临时文件不在本次事务清理范围。[实现](../../desktop/HomeworkReminder.UpdateWorker/Transaction.cs) · [Windows 回归记录](../../tests/artifacts/windows-beta/cleanup-native.log)

完整 Python 回归在隔离的本地 Git 副本中通过 444 项，并使用当前工作树的源码。早期直接在工作目录执行时遇到套接字权限、既有文件写入和进程继承的 Git 配置问题，最终结果取自隔离副本的复测。[完整回归](../../tests/artifacts/windows-beta/python-314-isolated-regression.log)

## 下一阶段

1. 用干净的普通 Windows 账号和 360 全程开启的环境测试实际交付包。Setup 与 MSI 若同时交付，则分别从干净起点运行，并各自记录自动拦截或提示、安装、首次启动、后台握手和作业列表。测试期间不点击允许。收到拦截时保留本机证据，复核签名与摘要后再决定是否获授权送审。
2. 在同一阶段补试实际安装入口的应用内升级、默认保留数据的卸载和重装、驻留后台与缓存清理，另确认托盘、自启和完全退出的交付范围。
3. 在计划支持的 Windows 10 版本完成独立验收。各交付候选的安装门槛与问题处理完成后汇报 Beta 发布决定。
