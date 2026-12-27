# ABPlayer Desktop

ABPlayer 桌面管理端使用 `github.com/egoist/mygo` 构建。首次运行时按[使用说明](../README.md)完成环境检查、头显安装、选择目录和配对。

## 顶部导航

1. **PC 文件夹**。默认页。明确区分视频文件夹与图片文件夹，管理头显按原目录浏览的共享目录（可取消共享，允许与 AVM 片匣目录重叠）。与 AVM 片匣共用电脑共享服务，启停会同时影响两页。
2. **AVM 片匣**。查看服务启停、运行状态、核验 `library_id`、影片数、头显授权/同步状态和异常提示，并可快捷打开 AVM 片匣 Web 管理扫描目录与刮削。高级选项提供源码分支、重编前端与打包工具。首次重编前端会先执行 `npm ci`。
3. **头显**。安装和 ADB 同步共用选定设备的序列号。头显连接并授权后，可点设置左侧的安装按钮选择本地 APK。分发包 `com.abplayer.vr` 通过 `abplayer-dist://config` 接收有线 ADB 配对，并与 PC 文件夹共用同一访问令牌及 `avm_enabled` 显隐开关。首次连接和变更地址须在头显内确认。部分失败时可单独重试失败项。「补同步 PC 3D」只发送电脑共享与转换服务的连接信息。
4. **3D 转换**。先启动电脑共享服务，核实数据库路径和 AVM 片匣 UUID 后再启动 PC 3D 转换。此页可直接提交本地视频（默认执行整部视频的完整 3D 转换与全片缓存，与永久固定独立）。更换字幕模型后重启转换服务。优先使用有效的 `SPATIAL_SUBTITLE_MODEL`，其次选 Turbo，再回退到 Distil。
5. **缓存管理**。集中负责查看视频、字幕和模型占用与任务进度，以及固定缓存、取消固定、释放/清理未固定缓存和回收单项缓存。

用 Tab 切换焦点，Enter 或空格激活按钮。按 Esc 或点击弹窗外空白处关闭设置。

## 服务与数据目录

- 桌面退出仅停止自身托管的子进程。外部服务只读显示，手动停止须核对程序名、PID 和端口并再次确认。退出账号会清除本机凭据和正在托管的 Spatial 登录态。服务离线时，启动托管服务后可再次点击清除。
- 添加影片目录请到「AVM 片匣 → 设置 AVM 文件夹位置」。分发 EXE 在启动或重试时从内嵌包补回数据根目录 `services` 下缺失或损坏的 AVM 和 PC 3D 服务文件。旧版误选的服务路径会自动恢复为默认值，原目录中的文件保持不变。
- 只有开发构建显示服务源码目录选择器，默认探测仓库的 `services/avm`、`services/spatial` 和 `quest-apk`。分发版保留旧配置中有效的自定义服务源码目录，跳过对这些目录的解压和修复。APK 和内嵌 AVM 使用[正式更新清单](https://github.com/qy4747/abplayer-monorepo/releases/latest/download/latest.json)。
- 分发版默认使用随包 ADB，显式配置的 `adb_path` 优先。首次连接 Quest 或 PICO Space Pro 时需开启开发者模式并允许 USB 调试。多台头显同时连接时，在「头显」页选择安装与同步设备。
- 多网卡电脑默认优先选择与 USB 头显 Wi-Fi 同网段的地址。拔线后，已验证的电脑地址仍在本机时会继续使用。可在「设置 → 同步网卡」指定网卡或恢复自动选择。指定网卡会跟随 IP 变化，电脑地址改变后请插线重新同步「电脑共享与连接」，用到 PC 3D 时一并勾选。
- 将主程序 APK 放在桌面端 EXE 旁，允许 USB 调试后，在首次引导的「连接头显」页点「继续」。正式桌面端会按包内信息区分 Quest 和 PICO，跳过插件，自动安装签名匹配、版本号最高的适用主程序。已安装同版或更高版本时跳过。文件可以改名，也识别 `.apk.1`、`.apk.2` 和 `.1`。没有匹配包时，Quest 可在线下载，PICO 需手动选包。媒体源插件请在完成引导后到「头显」点「装插件包」。
- 内置 AVM 环境导入依赖失败时会从 EXE 离线重装。仍失败则备份并重建 `venvs\avm`，重建失败时尝试还原。确认共享服务正常后，可将 `venvs\avm-repair-*.bak` 移入回收站。片库保存在单独的 `avm` 目录。
- 数据根目录取 `ABPLAYER_DATA_DIR` 或 `%LOCALAPPDATA%\ABPlayer`。配置与凭据存于 `config`，便携运行环境存于 `runtime` 和 `venvs`，业务数据分别存于 `avm` 和 `spatial`。桌面启动时只准备 AVM 片匣环境，启动 PC 3D 转换或下载 3D 模型时才准备 Spatial 环境。各自校验 `requirements.txt` 的 SHA-256、Python 3.11 和实际依赖导入。
- 只想给 `runtime` 和 `venvs` 换盘时，打开「设置 → 运行环境 → 选择位置」，选择本机固定磁盘上自己可写的私人文件夹。桌面端会在其下创建 `ABPlayer-Environment`。从托盘完全退出再打开，依赖按需重建，PC 3D 可能需要重新下载依赖。配置、配对、片库、模型和 3D 缓存位置保持不变。目标盘不可用时可退出检查磁盘，或明确选择恢复默认位置。
- 切换后旧文件仍占空间。先在设置中核对当前路径，验证片库和常用的 3D、字幕功能。完全退出后仅将旧位置下的 `runtime` 和 `venvs` 改名，再启动复测。若有问题，退出后改回原名并在设置里切回旧位置。确认无需回退后可将这两个旧目录移入回收站。请保留 `config`、`avm`、`spatial` 等其他目录。
- 首屏或设置中可分别选择模型与 3D 缓存所在的磁盘或文件夹，文件写入所选目录下的 `ABPlayer\models` 和 `ABPlayer\cache`。旧文件保留原位。环境变量 `SPATIAL_MODELS_DIR` 和 `SPATIAL_CACHE_DIR` 优先，指向实际目录。运行服务和下载模型时位置锁定。
- Tier 4A 隔离副本以 `avm\.tier4a` 中的 UUID 识别。桌面端保留快照设置，禁用账号同步和手动服务地址，仅监听本机 28770、28790。头显验收需通过 ADB 反向转发两个同名端口。
- 开发前按[根级规范](../AGENTS.md)设置独立数据目录，并显式指定 `AVM_PORT=18770` 和 `SPATIAL_PORT=18790`，防止探测或关闭自用服务。

## 构建与测试

```powershell
# 一键导出干净服务 + 内嵌两套服务与便携 uv.exe + 全量审计 + 生成单文件发布包
pwsh -NoProfile -File ../scripts/build_desktop.ps1

# 仅跑开发模式轻量单测与编译（不内嵌二进制资产）
$env:CGO_ENABLED="0"
go test ./...
```

真机测试使用单独的 `quest_device` 构建标签。只在测试头显上运行，测试会安装分发包、操作确认框并写入合成测试连接。设置 `ABPLAYER_QUEST_SERIAL`、`ABPLAYER_QUEST_LAN`（电脑局域网 IPv4）、`ABPLAYER_QUEST_APK`（绝对路径）、`ABPLAYER_TEST_PYTHON`（安装了 OpenCV 的解释器）。使用上面的开发端口，把 `ABPLAYER_DATA_DIR` 设为独立的 `wave1-device-*` 测试目录。按顺序运行 `go test -tags quest_device -count=1 ./uiapp -run '^TestQuestInstall$'` 和 `go test -tags quest_device -count=1 ./uiapp -run '^TestQuestPairing$'`。安装测试要求版本递增。配对测试需要头显保持唤醒，桌面自动启动测试目录下的两套服务。
