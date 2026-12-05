# CelesteRecHelper

Everest 录制助手：控制 OBS 回放缓存，只保存你确认的成功片段，保存后立即切片，最后手动合并成一个去掉死亡的视频。设计与进度见 [PLAN.md](PLAN.md)。

## 构建与部署

需要 .NET 8 SDK 和安装了 Everest 的 Celeste。

```powershell
.\build.ps1                                   # 构建、测试、部署到 <游戏>/Mods/CelesteRecHelper
.\build.ps1 -CelesteDirectory 'D:\Games\Celeste'   # 未自动找到游戏时
.\build.ps1 -SkipDeploy                       # 只构建和测试
```

游戏运行时脚本会拒绝覆盖已安装的模组。直接用 IDE 构建时设置 `CELESTE_DIR`。媒体工具 `ffmpeg.exe`、`ffprobe.exe` 放在 `tools/`，见 [tools/README.md](tools/README.md)。

本机验证基线：Celeste 1.4.0.0、Everest 1.6662.0、.NET 8。

阶段 5 已接通长片段采集、多素材切片、当前命撤销、素材引用清理和保存故障恢复。Release 构建 0 警告、0 错误，304 项测试全部通过；真实 OBS 采集、Worker 双素材切片与成片验证通过。本机已部署新版；本轮集成记录见本地 `docs/validation/2026-11-30-stage5-acceptance.md`（核查记录不入库）。游戏内按键与菜单仍需实际游玩核查。

## 打包发布

```powershell
.\pack.ps1          # Release 构建、测试，生成 dist\CelesteRecHelper-<版本>.zip
```

zip 可以直接放进游戏的 `Mods` 文件夹使用，里面包含模组、自带 .NET 运行时的 Worker（玩家无需安装 .NET）、ffmpeg/ffprobe 及许可说明（见 [THIRD_PARTY.md](THIRD_PARTY.md)）。以 zip 安装时，Worker 和 ffmpeg 会在首次使用时解压到 `Mods/Cache/CelesteRecHelper/`；更新 zip 后会重新解压。打包前需要把 `ffmpeg.exe`、`ffprobe.exe` 放进 `tools/`。

## 使用

1. OBS：在"工具 → WebSocket 服务器设置"启用服务器；回放缓存建议 5 分钟以上，关键帧间隔 1–2 秒。普通录制和回放缓存保持停止。
2. 游戏 Mod 选项：启用助手，填写 OBS 主机、端口（默认 4455）、密码；结束键默认 F8，撤销键默认 F9，均可改；通关后保留时间默认 5 秒，可设置为 3–15 秒。输出目录留空则使用 OBS 录像目录。
3. 进图后自动开始。确认一段操作成功时按结束键；撤销键可撤回当前命最近的结束点，再次确认时组合为连续片段；死亡会丢弃未确认部分，不能撤销上一条命；通关自动收尾。
4. 片段保存后自动切到 `<输出目录>/CelesteRecHelper/<地图>_<1A/1C>_<开始时间>/`；长片段可有 `_a`、`_b` 两部分，合并时按接缝精剪。校验、写盘后删除不再引用的原始缓存和录制文件。
5. 在 Mod 选项的"路线成片（手动合并）"中选择路线，点击"开始精剪和合并"。成片在 `<输出目录>/CelesteRecHelper/Completed/`，名称包含地图、1A/1C 和开始时间，未通关的路线带 `_partial`；重复合并会追加版本号。

“显示录制助手 HUD”默认关闭；开发测试时可在 Mod 选项开启，显示录制状态与故障文字。关闭时仍记录日志和诊断，不影响录制和游戏原有 HUD。没有新增按键。菜单里另有"检查 OBS 连接""保存测试回放""测试长片段交接"用于排查。

自动保存暂停后，在 Mod 选项使用“检查输出并恢复自动保存”。明确拒绝且缓存仍覆盖时可重试；超时会先等待原请求结果；断线、缓存重启或配置切换后不接管已有输出。缓存不足时保留现有素材并说明无法补录。停止失败独立显示，可在同一入口检查输出状态。

游戏崩溃时，独立 Worker 会停止本轮由助手启动的回放缓存和普通录制，保留录制文件；若 OBS 断线、换配置档或输出归属已变化，则保留输出并记录检查提示。旧版本崩溃留下的缓存需先在 OBS 手动停止一次，再重新进图。

## 数据位置

`<游戏>/Saves/CelesteRecHelper/`：

```text
routes/<地图>_<1A/1C>_<开始时间>/manifest.json    路线清单（片段、素材、时间数据）；旧 GUID 目录仍兼容
jobs/<任务编号>/                   切片与合并任务的 request / status / result
diagnostics/                       连接、交接测试与故障诊断
obs-directory-recovery.json        自定义输出目录时的 OBS 原目录备份
```

清单原子写入；启动时自动恢复中断的路线、未完成的保存和切片。

## Worker 命令

```powershell
$w = '.\dist\Release\CelesteRecHelper\worker\CelesteRecHelper.Worker.exe'
& $w routes '<Saves>\CelesteRecHelper'                 # 列出路线
& $w probe '<视频.mkv>'                                 # 探测媒体
& $w cut-segments '<jobs>\<编号>\request.json'          # 重跑切片任务
& $w merge-route '<jobs>\<编号>\request.json'           # 重跑合并任务
& $w obs-check                                          # 检查 OBS（密码取自 CELESTE_REC_OBS_PASSWORD）
```

`--help` 列出全部命令和参数。
