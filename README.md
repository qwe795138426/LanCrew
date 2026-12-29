# LAN Crew 0.8.18 源码与测试

安装、备份、回滚、上游及图标版权见 [NOTICE.md](NOTICE.md)。功能、实测和限制见 [ACCEPTANCE.md](ACCEPTANCE.md)。`src/Core` 与 `src/Mod` 和 `src` 下的 Crew 代码共同编译为 `LanCrew.dll`。不要把源码目录放入 `mods`。

## 0.8.18 升级与验收

RC3-Solo：单人标准冒险：Ctrl+F8 仍为原生继续当前节点。需要从头重开时，在「联机设置 → 快捷键与聊天」设置同种 / 随机重开（例如 Shift+F9 / Shift+F10，默认均 off，与联机共用按键）。仅在单人可操作节点手动触发，确认后沿用已解锁角色与进阶，创建全新角色和起始牌组；同种保留章节顺序，随机用新种子。每日、特殊规则等不转换。不会自动点击放弃或写入结算。原生新局可能替换当前档；离场前将原节点文件逐字节核验并保留在 user://LanCrew-solo-restart/，相同内容复用，不自动清理或回写。若原生启动异常，请先核对当前档与该副本，不要反复新建。

0.8.18 候选修改说明：五分钟时限仅用于预览刷新，不再让已核验的运行环境到期；重扫期间保留有效证据，完成后以最新结果为准。恢复入口对照保护副本，真正的环境变化仍拒绝。已提交的 SL 中止增加收讫确认和有限补发。客机返回超时可主动断开并检查清场；原生退出仍挂起且无写入时，可另行确认关闭游戏，不自动退出。禁止混版联机。

0.8.17 修改说明：修复单人快速 SL 在主菜单淡入期间提前停止的问题。原生返回后最多等 8 秒，仅在同一菜单完成转场并复核焦点、档案与保存点后调用原生继续；超时或菜单失效不补发。未新增单人存档钩子。

0.8.16 修改说明：大厅、表单、确认框与等待提示统一切角轮廓；最近好友区域按人数排版，简短提示缩小，长文保留滚动；修正等待昵称高度，队伍网络图依最近 60 秒峰值自动调整刻度并保留缺样空白。本次不改传输协议、SL 权限、原生保存和服务器设置。

0.8.15 修改说明：修正后台窗口无法绘制时的休眠保护、重复丢包样本和断流期间统计切换。队伍等待与快速 SL 改为紧凑切角面板。等待结束不代表游戏已同步；真实链路中断仍需恢复网络。未修改存档格式、原生超时和联机安全检查。

本版仅供同版联机测试。单人新建、继续、保存、放弃、结算和退出交还原版；不提供单人存档选择；单人快速 SL 仅在可操作节点按快捷键（默认 Ctrl+F8，联机设置中填 off 关闭）调用原生返回及继续，重进节点而非还原任意回合；超时请等待原生切换结束后手动继续，不自动导入或清理旧单人归档。旧归档仍保留；若原版没有继续入口，请先保留原件和备份，不要新建覆盖。自动共用解锁只在启用且持有对应 LAN 服务时触发；手动合并仍需单独确认。多人借用槽及未决云同步仍受保护。

提交后 SL 失败时，菜单返回和旧场景清理分别检查。若退出已结束但场景仍在，可明确选择「返回主菜单」。原生退出或存档仍在处理时不会重复执行；超过 30 秒会提示。不得强行覆盖工作档。主线程完全停止、原生写入或清场永不结束时，不能保证自动恢复。

本版是可靠性测试候选版，需要全员升级。旧版可用时不必在正式对局中途切换。请先用独立测试局验证战斗 SL、选牌、退出重组与正常胜利。迟到的普通保存若发现磁盘上已有新版或改名，将拒绝覆盖；请先到存档管理核对。其他模组参与结算时先核对历史，证据不足保留存档，不要根据提示自行删除。

本版区分「SL 中止」与检测到的失步；两者均停止覆盖可信存档。若无法完成归档，请先核对存档管理中的 SL 恢复点。主菜单先返回时会短暂等待原房主断开回调；只有确认原房间已退出、工作槽已归还且恢复副本仍有效，才提供恢复入口。不要在旧房间或未核实的工作槽上重试。

多人库正在写入时，另一实例可能被拒绝，请在写入结束后核对进度再重试。异常退出后若无法证明借用前的同步状态，需要在「继续多人对局」检查并选择备份恢复；不要直接删保护记录。旧待同步记录只用于核验，不自动向缺档的云端补写。存在未归还工作槽或待同步记录时不要直接降级：旧程序不识别新版的只核验状态。若两端不一致，请先核对并保留两端文件。

战斗 SL 会等待原生开场和选牌完成；出现开场选择时请正常选择，核验完成前勿出牌。若已提交后失败，房主可在有有效恢复点时选择「普通续玩恢复…」，确认后另建副本，队友自行加入、确认角色。不会在后台自动重试。

桌面 LAN 房主大厅可切换「后台轮询保障」。本次进程默认开启，启动前设环境变量 LANCREW_BACKGROUND_POLL=off 可关闭。只在失焦时临时限制后台最高 30 FPS，保留更低限帧，并尝试关闭引擎低功耗等待；回前台、停用或离房时撤销。可能增加后台功耗，不能唤醒系统挂起的窗口。传输仍在游戏主线程，新增本机耗时汇总，不测单向网络时延。

战斗快速 SL 会先等开场处理完成，再由全队核验状态。请等完成提示消失再出牌。超时或核验失败仍保留恢复点，请从续玩大厅重新组队。

已持有的保存点改用分块复核，快速 SL 减少重复块写入和状态摘要临时复制。仍完整校验文件、角色和状态；不改存档格式、传输协议或云保护。

仅在已连接的 LAN 房间内采样帧间隔。高负载时只减少重复的 HUD 标题构造，不延迟状态变化、消息、SL 或确认。预览存档时复用本次解析的角色名并减少文本复制，仍逐次读取、校验。`verify-entry.sh --all` 和 `release.py --test` 均包含 `frame-load`、`save-performance` 合成回归。

普通游戏消息直接复制至最终代次帧，编号只在私有载荷内转换，不修改调用者缓冲区。快捷键用值元组检测设置变动，按键边沿检查输入焦点。

新增已入房客机有界轮询、主客机延迟合并刷新及模组文件块后台编码。Godot 连接仍由原生线程持有。tests/send_batch.gd 测试回环延迟刷新。

等待状态独立于可靠名单通道，使用带会话、SL 代次和序号的 45 字节临时通知；空闲不发送，过期自动失效。降级和解除不依赖待恢复者回复通知。

增加局内全队等待提示和双端 ENet 容忍窗口。测试 tests/blackout.gd 只用本机回环，配置 CREW_TIMEOUT_MS=60000 和 CREW_BLACKOUT_MS=26000 运行无头 Godot 4。

房主收包与维护预算分离，过载时优先一次非阻塞轮询，降低模组传输及重复名单广播开销。Host poll 日志反映本机轮询间隔，不是公网丢包率。

仅安装 `LanCrew-0.8.18.zip`，联机各方统一版本。升级前备份；旧档环境匹配支持 0.6.0、0.6.1、0.6.2、0.6.3、0.7.0、0.7.1、0.8.0、0.8.1、0.8.2、0.8.3、0.8.4、0.8.5、0.8.6、0.8.7、0.8.8、0.8.9、0.8.10、0.8.11、0.8.12、0.8.13、0.8.14、0.8.15、0.8.16、0.8.17，不代表可混版联机。队友直接 SL 默认关、授权持久；掉线自动重建默认关、仅本房有效。详见安装包 `NOTICE.md` 和源码包 `ACCEPTANCE.md` 首节。旧验收数字仅供历史参考。

有现场旧数据时，可从工程根执行 `python3 -B release.py ./dist --test --site`，随后 `python3 -B release.py ./dist --check --test --site`。只将两个 ZIP 交付给队友，不分发测试目录、日志、个人配置或游戏程序集。无头控件、模拟网络和临时文件耗时都不能视为游戏实际加速。

## 构建

解压并进入 `LanCrew-0.8.18-source/`。准备 .NET 9 SDK 和自己合法安装的 PC 游戏 v0.115.0（5b7e59a8）。由 `Directory.Build.props` 从游戏的 `data_sts2_linuxbsd_x86_64` 或 `data_sts2_windows_x86_64` 引用 `sts2.dll`、`GodotSharp.dll`、`0Harmony.dll`、`Steamworks.NET.dll`。测试还用到本机程序集目录中的传递依赖和游戏根目录下的 `release_info.json`，请保留安装目录结构。没有 NuGet 包依赖，`NuGet.Config` 清空了包源。无需旧 LAN 核心或 Linux 适配器。构建和打包不会自动部署。

Linux x64 发行环境使用 SDK 9.0.321、运行时 9.0.23、Python 3.14.10。打包脚本使用 Python 3.10+ 标准库。设置 `DOTNET_ROOT` 为含 `dotnet` 的 SDK 目录。如果 SDK 不在 PATH 中，请直接设置绝对路径。以下示例使用默认 Steam 库。

```bash
export DOTNET_ROOT="$(dirname "$(readlink -f "$(command -v dotnet)")")"
export Steam="$HOME/.local/share/Steam/steamapps"
export Game="$Steam/common/Slay the Spire 2"
python3 release.py ./dist
python3 release.py ./dist --check
```

`release.py` 仅收集清单内的源文件、资源、脚本和说明，先生成源码包，在全新临时目录中从该包构建 Release，再输出单目录安装包。输出目录内同名的两个 ZIP 会被替换。`--check` 读取现有两包，比对当前源码，解压并重建，再逐项比较安装包与新构建内容，打印 ZIP 和 DLL 的 SHA-256。若要核验收到的安装包，请在未修改的源码包解压目录运行 `python3 release.py /两个原始ZIP所在目录 --check`。应使用相同的 SDK 和游戏程序集，避免换行转换。ZIP 固定顺序、权限和时间，不同压缩库可能产生不同压缩字节。联机各方请分发同一包。

核验范围包括 `ACCEPTANCE.md` 的随包正文。工作树中的 `<!-- LOCAL-RELEASE-RESULTS -->` 标记及后面的本地验收附页记录最终源码 ZIP 自身的 SHA-256 与打包后测量值，打包时排除，避免验收后重新封包。所有源代码、测试、构建脚本和资源均按完整字节比对。

只编译可用 `"$DOTNET_ROOT/dotnet" build src -c Release -p:Game="$Game"`。自定义程序集目录可改传 `-p:Data="绝对路径"`。Windows PowerShell 可用 `dotnet build src -c Release "-p:Game=$Game"`，其中 `$Game` 为游戏根目录。直接构建结果在 `src/bin/Release/net9.0/`，安装包只取 DLL、同名 JSON 和两个 PowerShell 助手，另附许可和说明。Windows 命令未在 Windows 实机验证。

## 隔离验证

在 Linux 上另装 Bash、常用 GNU 工具及支持 `--headless` 的 Godot 4.8，确保 `godot` 在 PATH 中。以下命令从干净解压目录运行整套验证，使用本机游戏程序集和安装包内 DLL，测试不运行游戏。

```bash
python3 release.py ./dist --check --test
```

- 现场副本验证需显式追加 `--site`。它从默认 Linux 用户数据目录读取并临时复制设置、旧清单、所选目录和关联历史，要求有带 `crew-session.txt` 的旧目录。多个候选时设置 `CREW_SCOPE`。不提供该参数时使用合成测试资料。不要在不受信任的源码上运行脚本。
- 子集可用 `bash verify-entry.sh clean conflict version protocol menu slots lease saves recovery join-host net net-scheduling sl sl-policy view faults bench`、`bash verify-endings.sh`、`bash verify-ui.sh`、`bash verify-hud.sh`。单独运行使用源码构建结果。若已解压安装包，可设置 `CREW_RELEASE_DIR` 为含 DLL 的绝对路径。入口脚本会先比对构建产物，再用发行文件替换临时测试目录里的模组。
- `bash verify-entry.sh --all` 还在本机存在旧核心时测试同装拒绝，在 RitsuLib Runtime 和 Shared 同时可用时测试共存。默认从 Steam 工坊查找，也可设置 `RITSU_RUNTIME` 和 `RITSU_SHARED` 为两个文件的绝对路径。测试只在临时目录加载这些可选依赖，不将它们打包。请仅使用可信来源的程序集。
- `slots` 通过临时主档与备份测试新建、选择及加入前置流程。`--site` 使用旧存档库中各局最新修订的副本构造工作槽。`lease` 还通过真实 `OnEnded`、`RunLobby.AbandonRun`、`ENetHost.StopHost`、`SetUpSavedMultiplayer` 和 `IncrementNumReloads` 驱动生产补丁。测试在临时主档和备份上复现删除、全员重试、在途保存、放弃、旧回调和新房间复用路径，逐字节核对文件、缺失状态与租约。场景、死亡时机、远端回包、底层文件写入和原生套接字等边界由夹具代替。
- `saves` 通过临时目录调用实际 `PublishReload`，检查连续 64 次发布、故障注入、旧格式修订；`solo` 验证单人原生直通，`saves-stage` 覆盖归档暂存。4 MiB 文件基准分开报告确认、准备、提交前复核以及重载成功后的发布。`--site` 的历史档回归会复制各局清单和相应修订，测试结束后清除临时目录。
- `--test` 执行入口、模拟故障、基准、结算回归和无头界面验证。对入口、基准和托管 UI 脚本设置 `DOTNET_TieredCompilation=0`，结算测试使用默认 JIT 以检查异常调用栈。网络测试仅用回环与模拟队列，Godot 测试是独立控件场景。未运行 Windows 助手、真实游戏场景或公网隧道。

## 移植检查单（0.8.18）

1. 保留 `LanCrew` 标识、`user://sts2_lan_coop/`、原身份、配置档范围和完整修订树。不要把其他玩家的配置拷入自己的目录。旧配置没有聊天键时默认 F6；与已有键冲突则只关闭新增键。同种/随机重开默认未绑定。回滚必须同时恢复升级前的备份，不能只换 DLL。
2. 新游戏构建先复核 `Plugin.CheckBuild`、`GameBuild`、Harmony 目标与原生序列化、ENet 握手、`RunManager`、云工作槽及结算钩子。旧档规则仅在 `ModSyncInventory.MatchesSave`；不能降低 `AdmissionWire`、运行清单与模组指纹要求。传输封装仍按入房 6、SL 3、模组同步 2，协议号相同不代表允许混版。
3. 先跑 `--test`。`verify-ui.sh` 从源码独立编译菜单、角色、预检、存档和视图模型；`verify-hud.sh` 是 Godot 等效脚本，不加载游戏。`verify-entry.sh --all` 含存档专项。需重放副本时，令 `HOME` 指向隔离用户根，`Game` 和 `Steam` 指向独立临时库。旧目录名是对应 saves **绝对路径** SHA-256 的前 16 位大写十六进制；路径改变时仅在副本中调整目录名和 `CREW_SCOPE`，不要改原件。`--site` 不会自动跳过缺失的输入。
4. 发布前另测双机：同包建房、混版拒绝、重建后手动加入、全员快速 SL 与失步保护、确认后重开、断网恢复和云档归还。Windows 同步助手、移动端权限和实际输入/绘制需各自实机确认。不要从托管控件耗时推断真实游戏帧耗。

## RC5 离线候选 / RC5 Offline candidate

本分支是 2026-12-29 的 0.8.18 RC5-Offline 源码快照，不代表稳定版或真实双机联机验收。完整安装、回滚及已知限制见 NOTICE.md；历史离线验收记录见 ACCEPTANCE.md。旧存档须先备份，跨玩家不得复制身份配置；联机所有成员需使用同版。

原始候选源包 SHA-256: `d4dc4cbfbedfd9891ac1bc9394a96491dc7cfef94301fef15ada0e7c5bae240d`；原始候选安装包 SHA-256: `83af019d323580159ea31a6b3b3a043aa005a6a6fd1de1672a99564b15480af4`。本分支仅在源快照之外补充本说明和贡献政策，未改动程序代码。

## Contribution policy

The maintainers do not accept code changes, pull requests, patches, issues, reviews, or other contributions authored, generated, or assisted by Anthropic models or agents. Such submissions will be rejected. This is a maintainer contribution policy, not an additional restriction on recipients’ rights under the GNU GPL v3.0. See LICENSE and NOTICE.md for the distribution terms and attribution.
