# 同行 · LAN Crew

《杀戮尖塔 2》的直连联机增强模组。0.3.0 为实验版本，双机断线恢复和快速 SL 仍需实战验证。

## 安装

1. 使用游戏 v0.115.0（提交 5b7e59a8），安装 [STS2 LAN Co-op 0.9.0-alpha.4](https://github.com/murongyueyu/sts2-lan-coop/releases/tag/v0.9.0-alpha.4) 和 [STS2-RitsuLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3747602295)。
2. 将构建出的 LanCrew.dll 和仓库中的 LanCrew/LanCrew.json 放入游戏的 mods/LanCrew/ 目录，启用后重启。Linux 还需要独立的直连平台适配器，本仓库不包含该适配器。
3. 队伍聊天需要双方安装。建议先备份游戏存档，在测试对局中验证。

## 功能与限制

- 多人大厅提供重建上局、存档管理、楼层回溯及异常退出恢复提示。
- 房主断线保护使用最近完整的保存点，无法恢复任意战斗帧。重建后队友需要重新加入。
- 自动备份默认保留 5 份，在联机设置中可调为 1 至 10 份。收藏与手动备份不计入限额。
- 队伍面板显示网络统计和失步提醒，提供聊天、开局检查和房主快速 SL 预览。

## 本地构建与测试

使用 .NET 9 SDK。默认路径对应 Linux 原生 Steam 安装，需在本机提供游戏及模组程序集。请从仓库根目录执行：

~~~sh
dotnet build src/LanCrew.csproj -c Release
dotnet run --project test -- /path/to/copied-run/manifest.json
~~~

测试读取一份本地多人存档副本，需保留相邻的 revisions 目录。写入测试在临时目录中进行。不要提交存档或第三方程序集。
