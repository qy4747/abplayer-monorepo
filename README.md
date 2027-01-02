# ABPlayer

用 Meta Quest 直接看电脑里的视频和图片。电脑端负责选文件夹、装头显应用和配对；如果你有 NVIDIA 显卡，还能把普通平面电影和照片转成 3D 来看。

[下载 Windows 桌面端](https://github.com/qy4747/abplayer-monorepo/releases/latest/download/ABPlayer-Desktop.exe) · [Quest 安装包](https://github.com/qy4747/abplayer-monorepo/releases/latest/download/ABPlayer-Release.apk) · [PICO Space Pro 安装包](https://github.com/qy4747/abplayer-monorepo/releases/latest/download/ABPlayer-PICO.apk) · [版本说明](https://github.com/qy4747/abplayer-monorepo/releases/latest)

## 它现在能做什么

- **直接看电脑文件夹（自动兼容全格式与 HDR）**：把电脑上的视频或图片文件夹分享出来，头显里按原目录直接逛、直接看，不需要手动拷贝到头显里。电脑端会自动探测格式，遇到 DTS / TrueHD / EAC3 等头显无声音轨优先仅重封装音频不动原画，HDR10 / HLG / 杜比视界自动做 BT.709 色彩映射，不兼容编码自动转码 HLS 兜底并配合动态缓冲。可选开启 AVM 片库，给电影自动整理封面和信息。
- **普通视频 / 图片一键看 3D**：
  - **图片**：支持在头显本地直接算 3D，也支持交给电脑显卡算更精细的 3D；大图浏览支持滑动翻页、悬浮导航和一键 2D/3D 对比。
  - **视频**：支持在头显里**边转边看**（追求流畅，最高 1080P），也可以在电脑端提前把整部电影**离线转好**（高端显卡最高可转每眼 1440P / 60 帧，画质更好）。VR180 / VR360 球幕视频直接原样播放。
- **内置 B 站观影**：支持扫码与 Cookie 导入登录、大会员 4K 取流、收藏夹分页、直达 UP 主个人空间刷投稿、拼音搜索联想，以及不遮挡画面的屏外弹幕。
- **多种空间与 MR 观影氛围**：支持真实房间透视加屏幕染光、基于房间扫描的 **MR「海景天窗」**（真实墙面开出海底观景窗并保留家具遮挡）、**「鲸游穹顶」**海底观景舱、**「星海现场」**演唱会内场，以及多套通用虚拟环境与固定银幕影厅/片场场景。

## 5 步快速上手

1. **运行电脑端**：下载并打开 `ABPlayer-Desktop.exe`，首次启动会自动联网准备所需环境（自带所需工具，不用自己装一堆软件）。普通 2D 看片不需要独立显卡。
2. **头显开开发者模式**：按 [Meta 官方指引](https://developers.meta.com/vr/documentation/native/android/mobile-device-setup/?device=QUEST)开启 Quest 开发者模式；Windows 电脑首次连线需要安装 [Meta USB 驱动](https://developers.meta.com/horizon/downloads/package/oculus-adb-drivers/)。
3. **插线安装应用**：用数据线连好电脑，在头显里允许 USB 调试，跟着电脑端引导一键安装头显应用。
4. **添加文件夹**：选你想在头显里看的视频或图片文件夹（只会共享你选中的目录和子目录）；如果不需要海报墙片库，跳过 AVM 即可，之后随时可在设置里开关。
5. **一键配对后拔线**：让电脑和头显连上同一个家庭 Wi-Fi，按引导同步并在头显里确认地址，之后拔掉数据线就能无线看片。

> **关于电脑 3D 转换**：只有在你开启「PC 3D 转换」或下载 3D 模型时，才需要支持 CUDA 的 NVIDIA 显卡并下载对应组件（模型权重不随安装包自带）。下载慢时可在设置里切换下载镜像。

## 目前还不完善的地方

现在已经可以稳定用来看日常 2D / 3D 视频和图片，但还有一些明确短板，会在后续版本逐步补齐：

- **极端编码与超高码率仍依赖电脑性能或网络**：电脑端已支持自动音频重封装、HDR 色彩映射与不兼容格式转码兜底；但纯直连不转码仍以 MP4 / MKV（H.264 / H.265 + AAC）最省资源。遇到需实时转码的高码率片源或 8K VR 无线播放时，仍依赖电脑编码性能与稳定的家庭 Wi-Fi。
- **4K 2D 清晰度还有提升空间**：目前 4K 普通 2D 画面在头显显示时仍走统一合成层（VR180 / VR360 球幕不受影响），后续将继续探索更高锐度的独立 2D 呈现方式。
- **高画质离线转 3D 很占硬盘**：提前用高端显卡转整部 1440P 3D 电影时，一部 2 小时影片可能占几十 GB 空间。虽然已经加了磁盘余量保护和自动清理，还是建议在设置里把缓存目录放到大硬盘里。
- **还有少量体验小毛病**：部分虚拟环境 / 全景切换、极端缩放界面时的局部边角，以及环境染光的耗电优化，后面会陆续收尾。

## 后续计划

### 近期：继续打磨画质与功耗

- **更锐利的真 4K 2D 画面**：为普通 2D 视频继续打磨更清晰、低抖动的独立合成路径，看大片和字幕更锐利。
- **更省电、更顺手**：优化环境染光功耗，继续打磨新场景与已知界面细节。

### 中长期：探索更好的空间观影

- **纯手势操作**：放下手柄，直接捏一捏、挥一挥就能选片、翻页和拉进度条。
- **内置浏览器直接看网页视频**：戴着头显刷任意视频网站，把网页里的视频直接接进大屏播放，照样享受染光、虚拟影厅和转 3D。
- **把你的真实房间变成影院**：结合 Quest 的房间扫描，让电影的光影真正洒在真实墙面和家具上；拉动沉浸滑杆，就能从真实客厅平滑过渡到局部变装（天花板变星空、窗外变雨夜），再到完整虚拟影院。
- **更带感的立体效果和聪明片库**：
  - 电脑离线提前算好更强的立体层次，甚至让电影里伸出的手或特效“破框”飞出银幕。
  - 给原生 VR180 / VR360 视频加上自动防抖、自动纠偏，以及不想转头时的“躺看平面视角”。
  - 电脑后台帮你整理片库，以后直接用一句话搜出“雨夜街头的那个镜头”，或者随手收藏喜欢的精彩片段。

## 升级、数据与安全

- **数据与更新**：桌面端默认把配置和缓存放在 `%LOCALAPPDATA%\ABPlayer`（可在设置中把模型和 3D 缓存改到其他盘）。更新桌面端前请先退出旧版本。
- **头显安装包**：正式版包名为 `com.abplayer.vr`。如果之前装过开发测试签名版，需要先把旧测试包卸载再装正式版（注意先备份数据）。
- **局域网使用**：配对采用 v2 协议，请只在信任的家庭局域网内使用，不要把电脑端端口直接暴露到公网。

## 致谢、上游项目与开源许可

- **界面与播放效果参考**：Quest 端空间 UI 交互与播放视觉效果参考了 Photon。
- **AVM 片库服务**：基于上游 [dengji85/avm](https://github.com/dengji85/avm)（MIT）整合与适配。
- **Windows 桌面端**：界面基于 [egoist/mygo](https://github.com/egoist/mygo) 构建。
- **PC 3D 转换与字幕**：
  - 立体视频转换使用 [nunif](https://github.com/nagadomi/nunif)（MIT）、[Video-Depth-Anything_iw3](https://github.com/nagadomi/Video-Depth-Anything_iw3)（Apache 2.0，其中 [Base / Large 权重](https://github.com/DepthAnything/Video-Depth-Anything#pre-trained-models)限非商业使用）和 [Depth-Anything_iw3](https://github.com/nagadomi/Depth-Anything_iw3)（Apache 2.0），详见 [spatial-vendor/NOTICE.txt](desktop/licenses/spatial-vendor/NOTICE.txt)。
  - 图片深度模型可选 [Depth Anything V2 Small](https://github.com/DepthAnything/Depth-Anything-V2)（Apache 2.0）与 [DA3Mono-Large](https://huggingface.co/depth-anything/DA3MONO-LARGE)。
  - 可选语音转字幕使用 [faster-whisper](https://github.com/SYSTRAN/faster-whisper)，在线视频取流兜底使用 [yt-dlp](https://github.com/yt-dlp/yt-dlp)。
- **Quest 端侧 3D 与界面素材**：端侧实时深度估计使用 [ZipDepth](https://github.com/fabiotosi92/ZipDepth)（MIT，权重来自 [pablovela5620/zipdepth](https://huggingface.co/pablovela5620/zipdepth)）与 [Google AI Edge LiteRT](https://github.com/google-ai-edge/LiteRT)（Apache 2.0）；播放解码基于 Android Media3；其余字体与图标声明见 [Quest 第三方声明](quest-apk/Assets/StreamingAssets/THIRD_PARTY_NOTICES.txt)。
- **随包运行环境与工具**：包含 [FFmpeg / FFprobe](https://github.com/FFmpeg/FFmpeg)（LGPL，见 [ffmpeg/NOTICE.txt](desktop/licenses/ffmpeg/NOTICE.txt)）、独立版 Python 3.11（[python-build-standalone](https://github.com/astral-sh/python-build-standalone)，见 [python/NOTICE.txt](desktop/licenses/python/NOTICE.txt)）、[uv](https://github.com/astral-sh/uv)，以及 Android Platform-Tools 37.0.3 的 [ADB](https://android.googlesource.com/platform/packages/modules/adb/+/refs/heads/main/client/main.cpp)、[AdbWinApi](https://android.googlesource.com/platform/development/+/master/host/windows/usb/api/AdbWinApi.cpp) 和 [AdbWinUsbApi](https://android.googlesource.com/platform/development/+/master/host/windows/usb/winusb/AdbWinUsbApi.cpp)（遵循 [Android SDK 条款第 3.5 节](https://developer.android.com/studio/terms)，声明见数据目录 `runtime/adb-*/NOTICE.txt`）。

## 开发者构建

### PICO Space Pro 测试版

在 PICO 开发环境中加载 `tools\env.cmd`，进入本仓库根目录。开发环境需要 Unity 6000.0.85f2、PICO XR 6.3.2、OpenXR 1.16.1 和同版本的 `examples/UnityOpenXR` 模板。

构建测试桌面前，在当前终端将 `ABPLAYER_PICO_CERT_SHA256` 设为受信任的 PICO 开发签名证书的 SHA-256 指纹（64 位十六进制）。从已确认的开发证书获取指纹，不从待安装的新 APK 导入。仅 `-PicoTest` 需要此参数。

```bat
py -3 scripts\build_pico.py
pwsh -NoProfile -File scripts\build_desktop.ps1 -PicoTest
copy /Y desktop\dist\ABPlayer-Desktop-PICO-Test.exe "%PICO_ROOT%\outputs\"
```

两端共用源文件，PICO 的平台差异由 `ABPLAYER_PICO` 与构建脚本控制。只改仓库内的源码和 .meta。构建会同步到 `%PICO_ROOT%\work\abplayer\pico-apk`，保留独立 Library。可加 `--prepare` 仅同步，或加 `--check` 进行 Unity 场景校验。两个工程串行构建。

PICO 的「雾气草原」和「雾气麦浪草原」使用 `quest-apk/Tools/PicoMeadows` 下的高密度近景植被、地面着色器和缩略图。构建时按 `Assets` 相对路径替换，沿用原预制体和 GUID。更新植被时应同时核对网格、材质和着色器的 UV 布局。在生成的 PICO 工程运行 `ABPlayer.EnvironmentFilmLight.Check` 可检查植被三角形数、影片联动和退出播放后的环境亮度。

需要实机排查时用 `py -3 scripts\build_pico.py --field-debug` 生成同签名的诊断包。首页右上角点 LOG 记录数据，点 REC 同时申请录屏，再点停止。抓取手追卡顿优先用 LOG。文件和拉取命令见 [FieldDebugRecorder](quest-apk/Assets/Modules/FieldDebugRecorder/README.md)。普通构建和模拟器回放包默认排除这组诊断组件。

将测试 EXE 和 `ABPlayer-PICO.apk` 放在同一目录，连接 Space Pro 后选择本地安装。PICO 沿用包名 `com.abplayer.vr`，同版本号也可以手动覆盖。安装后桌面会比较单包文件的 SHA-256。分包、系统改写或无法读取时，界面只确认包名和版本，不能据此判断内容一致。签名冲突时请换用同签名包，桌面不会自动卸载，手动卸载会删除头显内的应用数据。

测试桌面可连接 Space Pro 或 Quest，只允许本地安装。启动时强制使用 `%LOCALAPPDATA%\ABPlayer-PICO-Test` 和 18770、18790 端口，不继承已有的 `ABPLAYER_DATA_DIR`。模拟器联调需要显式设置 `ABPLAYER_PICO_EMULATOR_SERIAL`。

首次联调时先佩戴头显完成系统空间确认，再进入首页。空间数据用于定位墙面与天窗，普通播放无需授权。徒手操作需要允许手势追踪。定位方式跟随 PICO 系统，播放器不再保存单独的偏好。系统关闭眼动、未获得眼动权限或眼动不可用时，用手指向目标并捏合确认。

PICO Space Pro（B3110）在系统版本或构建号对应 6.3.0、6.3.1、6.3.3 时默认关闭「界面上下翻转」，其余版本（含无法识别的版本）默认开启。这个开关同时修正界面、内置浏览器网页、3D 漫画和透视模式下的平面视频，虚拟场景内的视频和全景视频保持原方向。如果画面仍然上下颠倒，可在设置里切换，或在片库按住右手柄摇杆 2 秒后松开。手动选择会随应用升级保留，系统固件变化后按新版本的默认值生效。

首次打开后，在桌面端「头显 → 场景管理 → 管理场景」批量导入 `.abscene`。手动复制时，中文名创作者单文件包可放在 `Android/data/com.abplayer.vr/files/ABPlayerScenes/Creators/` 或上一级 `ABPlayerScenes/`。官方外置包保留原中文名或 ID，放在上一级。每个 ID 只放一份，创作者场景合计最多 32 个。内置场景隐藏后留下的 0 字节 `.hidden` 文件是隐藏标记，删除它会恢复卡片。

播放平面影片时，选「空间环境」→「雾灰放映室」。入座后正对约 3.28 米宽的固定幕布，播放时室内灯渐暗，暂停后部分回亮，退出播放恢复照明。「电影氛围联动」控制影片在软包、地毯和家具上的反光。音频选「屏幕锚定」并开启「跟随场景混响」，可按左右落地箱和中置箱的位置模拟声源，配合吸音小厅的短混响。

Space Pro（B3110，代号 Swan）的系统透视目前只做亮度控制。PICO SDK 6.3 的 Video Seethrough 文档将 Project Swan 列为不支持透视特效的设备。2026-12-16 的真机对照中，PICO 和 FB 透视扩展均已启用，开启特效返回成功，提交 LUT 时 `xrPassthroughLayerSetStylePICO` 返回 `XR_ERROR_FEATURE_UNSUPPORTED`。SDK 6.3.2 为 OpenXR 应用生成 `pvr.app.type=vr`，`enable_scene_anchor=1` 用于查询房间。系统或 SDK 更新后，复测须确认色表提交成功、实景颜色可逆变化且影片颜色稳定。仅凭扩展存在或特效开关成功无法判断 LUT 生效。

手部定位和手柄显示射线。眼动定位时，双手共用一个落点，命中按钮或开关后会向控件内部吸附。任一只手捏合即可选中，保持捏合并移动这只手即可拖动。松开前，转移视线或用另一只手捏合都不会改选目标。进度条和网页保留连续定位。

PICO OS 6.3 的系统交互模式由空间运行时写入 `spatial_interaction_model`。播放器只读该值，仅在已验证的眼手模式（3）且获得有效眼动姿态时使用视线。手柄（4）、纯手（5）和未知值均不会启用视线定位。升级系统时应对照系统当前模式和 `[PICO input]` 日志复核这些编号。

排查启动时，先用 `adb -s <序列号> shell dumpsys activity activities` 查看 `mFocusedApp`。系统边界确认、权限页和播放器是独立窗口。进入 AB Player 后，在应用日志中依次查 `ABPlayerRig` 的跟踪位置、`ABPlayerCanvas` 的首页合成、`ABPlayerDisplay` 的实际刷新率，以及 `PicoVideo` 的解码尺寸和提交频率。测试离线 3D 与实时 3D 时分开记录来源分辨率、实际每眼尺寸和持续帧率。

#### PICO 自动回归

构建和 `--check` 都会运行 180 帧合成头动、双眼投影与错误注入检查。下列命令不会自动安装或授权。按 [PICO 官方指南](https://developer.picoxr.com/document/pico-unity-quickstart/pdc-basic-info/) 打开开发者模式和 USB 调试，接入数据线并在头显内确认这台电脑。在 PICO 开发终端执行 `adb devices -l`，用目标设备的序列号替换 `SERIAL`。

```bat
py -3 scripts/pico_xr_check.py --serial emulator-5582
py -3 scripts/pico_media_check.py --serial emulator-5582 --stress
py -3 scripts/pico_xr_check.py --serial SERIAL --require-motion --seconds 25
py -3 scripts/pico_xr_check.py --serial SERIAL --visual-tour
py -3 scripts/pico_xr_check.py --serial SERIAL --light-status
py -3 scripts/pico_replay.py --serial emulator-5582 --presets pico-visuals pico-scenes relight-no-room relight-mesh
```

- 首页检查按两秒窗口记录双眼提交参数、位置和角度漂移、提交频率与帧间隔。保持面板固定。任一窗口偏移超过 1 毫米或旋转超过 0.1 度会报错。可用 `--min-hz` 限制提交频率和帧间隔，包含启动后的首个采样窗口。普通启动不启用采样。
- `--require-motion` 要求窗口内头位变化至少 2 厘米或转动至少 5 度。退出码 0 表示所选检查通过，1 表示出错，2 表示样本不足、设备休眠或系统接管。测到的是交给合成器的数据，双眼最终画面和舒适度仍需佩戴验证。
- 仅真机可显式加 `--stayon` 临时唤醒。设备端退出时还原插电保活原值，主机读回校验。原本休眠时测试结束会在系统桌面或空间确认页恢复休眠。系统空间确认仍需在头显内完成。
- `--visual-tour` 适用于已唤醒的 Space Pro 或模拟器。先安装 `scripts/build_pico.py --replay` 生成的同版本 Debug 包，准备好 FFmpeg 和 Tier 1 测试环境。保持播放器关闭、系统桌面在前台。脚本经 USB 临时映射 18791、18792 两个回环端口，播放合成片，自动演示透视、染光、黑曜湖、内外羽化、随 3D 联动和返回透视，结束后关闭本次启动的播放器并移除自己的映射。只核对播放器状态，不截屏、不读取房间数据、不请求空间权限。
- PICO 透视平面播放沿用 Quest 的整帧均色、普通和沉浸两种亮度曲线及屏幕边缘羽化。开启「沉浸染光」无需相机或空间数据权限。点选「海景天窗」时才会申请空间权限。
- 仅 B3110 真机诊断包（`--field-debug`）提供「设置」→「单测色温」。在透视空间观察白墙，单独提交一次色温 +50，5 秒后关闭特效。按实际观感点「有变色」或「无变色」。设置页和 `[PicoColourProbe]` 日志分别列出接口返回、肉眼观察及运行时可用扩展中的深度和光照估计项。
- PICO 构建可用 `PICO_OPENXR_INCLUDE` 指定包含 `openxr/openxr.h` 的官方头文件目录。默认优先使用工作区中提供 XR_PICO_spatial_sensing 的 PICOOpenXR 头文件，只有旧版原生 SDK 时改用 Unity SDK 查询房间。
- 透视播放由系统合成视频。系统助手接管输入且播放器仍可见时，保留已就绪的视频层。进入虚拟环境后，画面和环境一起画进左右眼，实时 3D 沿用原来的深度和视频配对。返回透视时等待视频层完成新一次交换。
- `--light-status` 读取 Debug 进程的房间网格和旧版屏幕扩散状态。用 `pico-visuals` 检查两种亮度曲线、原生调色未启用，以及切换房间数据前后透视亮度是否一致。
- `pico_replay.py` 仅运行于模拟器，也使用上述 Debug 包。`pico-input-switch` 用合成输入检查相邻按钮防抖、捏合锁定、无眼动时的手部定位、手柄与手势切换、网页和拖动取消。`pico-visuals` 对同一暂停画面采样，检查内外羽化、单侧缺色、视频内部色偏、关闭恢复和模拟房间切换。`pico-scenes` 检查自由场景、固定座席与透视往返。
- `pico_media_check.py` 仅允许 PICO 模拟器。需要 FFmpeg 支持 libx265 且 18770 端口空闲。合成片与取样画面只在内存中处理。依次核对 2D、左右 3D、全景和来回切换的画面色条、解码日志和进程，`--stress` 追加 4K60 与 8K24 输入。模拟器的输出尺寸及播放帧率不代表真机。

### Quest 构建

源码分为 [Windows 桌面](desktop/)、[AVM](services/avm/)、[Spatial](services/spatial/) 和 [Quest Unity 工程](quest-apk/)。按 [AGENTS.md](AGENTS.md) 准备独立数据目录后，可运行 `pwsh -NoProfile -File scripts/build_desktop.ps1` 和 `pwsh -NoProfile -File scripts/build_apk.ps1` 构建开发包；正式签名构建见 [发布说明](docs/blueprint/WAVE-3-PERF-UX-AND-RELEASE.md) 与 `scripts/build_release.ps1 -LocalSigning`。
