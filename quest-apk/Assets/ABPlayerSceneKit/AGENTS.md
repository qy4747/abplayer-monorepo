# ABPlayer 外置场景包接口与制作规范

本规范只定义 ABPlayer Android XR（Quest / PICO）外置创作者场景包的**宿主接口、渲染与资源硬规范及交付边界**，不限定创作工具、美术风格或实现路线。播放器负责视频、照片、字幕、弹幕、指针、重定位和播放控件；场景包只提供空间、材质、Shader、动画、粒子、灯光、可选环境音与可选调优参数。

## 1. 独立创作与交付边界（硬约束）

- **禁止抄作业防趋同**：制作新场景只以本规范、`Assets/ABPlayerSceneKit` 接口文件及 `scene-reference.json`（只读参数参考）为依据。**禁止扫描、复制或沿用同工作区其他历史场景工程（如既有 `ABP-*` 目录）里的目录结构、建模/烘焙脚本、Shader 写法、构图套路、叙事桥段或 `Previews/` 流水线**。每个新场景必须围绕本次主题从零独立设计。
- **场景用中文命名**。新场景的 `title` 使用中文，导出文件名为 `中文场景名.abscene`。系列名与分篇名用“ · ”分隔，例如 `春草放映室 · 雨霁.abscene`。留存同 ID 的旧版可标注“（旧版）”并分目录保存。包内 ID 保持稳定，供更新、存档及调参使用。
- **禁止擅自制作非必要预览产物**。每个场景交付一个单文件包，最多附 2–3 张 Unity 静态关键视角核验图。需要运行时调参时可另附 `<id>.tuning.json`。**除非用户明确要求，禁止额外制作 360° HTML 交互预览、宣传/演示/故事短片（`.mp4`）或独立网页查看器**。
- **净室与合规**：严禁逆向或复制宿主内置场景资产；若引入第三方公共素材（如 CC0 贴图/模型），须确保许可合规；包内禁止混入预览场景、预览相机、测试视频或外部临时文件。

## 2. 工程环境与导出契约

1. **Unity 与 XR 配置**：使用 Unity **6000.0.85f2**、Built-In Render Pipeline、**Linear 色彩空间**（`PlayerSettings.colorSpace = ColorSpace.Linear`），安装 Android Build Support，切到 Android，图形 API 包含 **Vulkan**，在 **XR Plug-in Management (Android)** 启用 **OpenXR** 且 **Render Mode** 设为 **Multi-view（Single Pass Instanced）**（`Packages/manifest.json` 须含 `com.unity.xr.management`、`com.unity.xr.openxr`、`com.unity.modules.androidjni`）。缺少 `STEREO_MULTIVIEW_ON` 立体变体会被导出器拦截。已有 3D Built-In 工程只需复制 `Assets/ABPlayerSceneKit` 及同级 `.meta`，无需 ABPlayer 源码或 DLL。
2. **导出入口**：菜单 **ABPlayer → Scene Kit → Export Quest scene**（示例可从 **Create starter gallery** 生成），或脚本调用：
   `ABPlayer.SceneKit.QuestSceneExporter.Export(folder, prefab, spec, loop, tuning)`
   其中 `loop`（`AudioClip`）与 `tuning`（`TextAsset`）均可选；若未显式传 `tuning`，导出器会自动打包 Prefab 同目录下的 `tuning.json`。
3. **ID 与清单规则**：
   - `id`：1–63 位小写字母、数字或短横线（`[a-z0-9][a-z0-9-]{0,62}`），禁止 `passthrough` 或与官方内置/外置 ID 重名；**强烈建议以 `user-` 开头**（既防重名，又是头显端 `Creators/<id>.tuning.json` 运行期热扫的必要条件）。
   - `title` ≤ 32 字，`subtitle` ≤ 54 字，纯文本，禁止 `<` `>` 及控制字符；`platform` 宿主同时接受 `quest-android` 与 `android-xr`（导出器写 `quest-android`）；`schema`、`unity`、`fixedScreen`、`ambience`、`bytes`、`sha256` 由导出器生成。导出器不覆盖已有同名文件，须选干净输出目录。
4. **打包格式、限额与安装**：
   - 独立 Android LZ4 AssetBundle，资产地址：`environment`（主 Prefab）、可选 `ambience`（AudioClip）、可选 `tuning`（TextAsset）。
   - 单文件依次存放 8 字节 ASCII 标识 `ABPSC001`、4 字节小端清单长度、32 字节清单 SHA-256、UTF-8 JSON 清单和原始 UnityFS 资源包。清单的 `bytes` 和 `sha256` 只计算资源包。资源上限 **512 MiB**、**8192** 个组件，清单上限 **8 KiB**。头显 `Creators/` 目录最多接入 **32** 个创作者场景。
   - 用新版桌面端导入 `中文场景名.abscene`，桌面端按包内 ID 更新。头显未声明支持单文件时，桌面端会自动拆成旧格式。旧版双文件仍可导入，两个文件须以相同 ID 命名并放在一起。
   - 支持单文件的新版头显也可以直接接收中文文件名，放入 `/sdcard/Android/data/com.abplayer.vr/files/ABPlayerScenes/Creators/`。每个 ID 只留一份。首次可新建目录，支持热更新，无需修改 APK 或 `catalog.json`。覆盖前先备份原文件，保留需要的调参文件。

## 3. 空间布局与组件白名单

- **坐标系与裁剪面**：单位为米，`+Y` 向上，`+Z` 正前方，原点 `(0, 0, 0)` 为观众脚下地面（FloorLevel）。主相机 `near = 0.1m`、`far = 1000m`（360° 毛玻璃捕获相机 `far = 900m`），远景/天穹半径控制在 `<= 850m`。根对象必须启用、局部旋转归零、局部缩放 `(1, 1, 1)`。
- **浮屏环境**（根下无 `FixedScreen` 直接子节点）：按真实地面定位，默认眼高约 `1.45–1.65m`，近身半径 `1.8–3.5m`、高度 `0–3.0m` 留净空，允许用户自由拖拽、倾斜和缩放银幕。
- **固定屏场地**（根下有 `FixedScreen` 直接子节点）：按眼点 `(0, 1.25, 0)` 布置。`FixedScreen` 须为启用状态的 Unity Quad，移除 Collider、关闭 `MeshRenderer.enabled`，保留 `MeshFilter` 与 `MeshRenderer`；局部位置 `(0, y, z)` 满足 `|x| < 0.001`、`|y| < 100`、`z ∈ [1, 100]`，局部旋转归零，局部缩放 `(宽, 宽 × 9/16, 1)` 且 `宽 ∈ [0.54, 108]`；场景内须另含至少一个带网格的房间 `MeshRenderer`。播放器按媒体宽高比适配，禁止用动画驱动根节点或 `FixedScreen`。银幕黑色背板、外框或遮幅装饰建议统一归入 `ScreenHousing` 子节点（也支持 `ScreenBacking` / `ScreenFrame` 或紧贴 `FixedScreen` 的独立静态底板），并保持后方背景墙面/天空闭合完整：用户点击“自由屏”解锁拖拽时，宿主会自动隐藏 `ScreenHousing` 节点并向房间 `MaterialPropertyBlock` 注入 `_HideScreenHousing`（解锁为 `1`，落座为 `0`）与 `_ScreenHousingMin` / `_ScreenHousingMax`（场馆局部空间包围盒；自定义 Shader 可在 `#include "Assets/ABPlayerSceneKit/ABPScene.cginc"` 前定义 `ABP_USE_SCREEN_HOUSING` 并调用 `ABPShouldHideScreenHousing(v.vertex.xyz)` 折叠一体化银幕壳体顶点），切回固定屏落座时自动恢复。
- **允许的组件白名单**：仅允许 `Transform`、`MeshFilter`、`MeshRenderer`、`SkinnedMeshRenderer`、`LODGroup`、`Animator`、`ParticleSystem`、`ParticleSystemRenderer`、`LineRenderer`、`TrailRenderer`、`BillboardRenderer`、`Light`。移除所有默认 Collider；禁止任何脚本、DLL、Camera、AudioListener、AudioSource、动画事件、`StateMachineBehaviour`、物理组件或其他 AssetBundle 标签。
- **参考文件**：`scene-reference.json` 仅用于只读核对现有场地的银幕位姿、弹幕模式、混响与联动配置，`adapter` 字段仅作说明，勿把宿主内部组件复制到包内。

## 4. 渲染、贴图与性能硬规范

### 渲染队列与 Alpha 红线（Underlay 混合合成）

| 材质类型 | 允许 `Queue` | 硬要求 |
| --- | --- | --- |
| 不透明几何体 / 建筑 / 水面 | `2000 – 2020` | `ZWrite On`，**输出 `alpha = 1.0`** |
| 天穹 / 远景背景球 | `2025` | `ZWrite Off`，**输出 `alpha = 1.0`** |
| 剪裁植被（AlphaTest） | `2450` | 优先实体几何体，减少 MSAA 锯齿与带宽 |
| 透明特效（粒子 / 光柱 / 薄雾） | `2600 – 2750` | 禁止使用 `Transparent (3000)` 及以上 |
| 宿主保留区间（禁止占用） | `>= 2850` | 切换穹幕 `2860`、银幕打洞 `2880`、3D 银幕 `2900`、UI/字幕/弹幕 `>= 3000` |

- **Alpha 通道纯净**：在 Quest 混合合成器中，眼缓冲 `alpha < 1` 会把底层 Underlay 视频直接透漏出来；所有不透明与天穹 Shader 必须输出 `alpha = 1.0`。超界队列虽会被宿主克隆降队到 `2600–2750`，但会产生额外材质克隆，源码阶段应直接写对。
- **立体与着色**：自定义 Shader 必须完整支持 Single-Pass Instanced（参考 `ScreenWash.shader` 中的 `UNITY_VERTEX_INPUT_INSTANCE_ID` / `UNITY_VERTEX_OUTPUT_STEREO` / `UNITY_SETUP_INSTANCE_ID` / `UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO` / `UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX`）。禁止依赖全屏后处理栈（Bloom / PostProcessing Stack）。
- **Linear 空间光晕衰减**：Linear 下 `0.02` 残余亮度映射到 sRGB 仍呈明显灰块，加色光晕/体积光片须使用紧支撑平滑归零衰减，避免在面片边界切出矩形硬框。
- **Layer 与毛玻璃友好**：所有可视物体保持默认 Layer（宿主实例化后统一递归移入环境专用层，供主相机与 360° 毛玻璃折射捕获相机渲染）。水平视平线 `-20° ~ +30°` 避免大片纯黑死区或高频强闪烁噪点。

### 贴图与性能规范

- **压缩与色彩**：Android 平台贴图采用 **ASTC 压缩**（常规漫反射/烘焙贴图推荐 ASTC 6×6 或 8×8，关键法线/高精度外景推荐 ASTC 4×4 或 6×6）；开启 Mipmap 抑制 VR 远景闪烁。颜色贴图开启 sRGB，法线/AO/粗糙度/遮罩等数据贴图关闭 sRGB（Linear 采样）。
- **导入尺寸复核**：Unity Android 导入器默认 `Max Size = 2048`，需要 4K/8K 外景或烘焙图时必须显式调大 Android 平台覆写 `Max Size`，导出后核验包内实际尺寸。
- **移动 VR 预算**：目标为 Quest 3 在 4K/5K 视频播放 + 空间 UI 并行下稳定运行。优先离线烘焙光照与静态合批，尽量压低 Draw Call、视野三角面、实时动态灯、总运行时贴图显存与大面积半透明 Overdraw。

## 5. 宿主共享接口

### 5.1 公共 Shader 输入与银幕面光源

在 `CGPROGRAM` 中先 `#include "UnityCG.cginc"`，再 `#include "Assets/ABPlayerSceneKit/ABPScene.cginc"`，**严禁在 `Properties` 中重复声明下述全局变量**：

| 变量 / 函数 | 含义与生效条件 |
| --- | --- |
| `_ABPSceneMedia` | `(video, photo, brightness, arrival)`：视频就绪、照片态、环境亮度滑块映射值、入场进度 `0..1` |
| `_ABPScenePlayback` | `(playing, seconds, duration, immersion)`：播放态、秒数、总时长（未知为 0）、沉浸染光强度 `0..1` |
| `_ABPSceneScreen` / `_ABPSceneRight` / `_ABPSceneUp` | 银幕世界坐标中心 + 半宽；世界空间右半轴、上半轴 |
| `_ABPSceneChat`、`ABPSceneBeat(duration)` | `(条数, 情绪 0–5, 已显示秒数, 透明度)`；情绪依次为普通/欢呼/大笑/紧张/感动/惊讶，条数为 0 时忽略情绪 |
| `_ABPFilmRadiance`、`_ABPFilmOrigin`、`_ABPFilmRight`、`_ABPFilmUp`、`_ABPFilmFront` | **公共矩形银幕面光源**（宿主对所有虚拟环境每帧写入，已完成单目左眼裁切与 Linear 校正的 8×4 带 Mipmap 辐射图；`_ABPFilmOrigin.w > 0` 为激活） |
| `_ABPFilmImmersion`、`_ABPHouseDimming`、`ABPHouseLight(residual)` | 沉浸混合度与场灯压暗度 `0..1`；`ABPHouseLight(residual)` 按 `_ABPHouseDimming` 平滑压暗固有灯光 |
| `ABPFilmActive()`、`ABPFilmDiffuse(world, n)`、`ABPFilmSheen(world, n, rough)`、`ABPVenueLight(...)`、`ABPFilmSpill(world)` | 开箱即用的银幕漫反射、粗糙高光、综合场馆光与体积/雾气溢光计算函数 |
| `_ABPSceneTint` | 开启清单 `filmLink` 后可读 `(ambientRGB, luma)`，未联动时为 0 |
| `_ABPSceneMirror`、`_ABPSceneMirrorInfo` | 开启 `filmLink` 且 `mirror` 后可用（单目校正反射纹理）；`Info = (width, averageLod, 0, available)`，仅在 `.w > 0.5` 时采样，关闭联动退回静态材质。动态浮屏反射须随距离展宽采样并平滑淡出 `travel -> 0+`，避免竖缝或水平硬切线 |
| `_ABPlayerGlassCapture` | 宿主截取 360° 毛玻璃背景时为 `1`，平时为 `0`，可按需跳过贴脸或高开销效果 |

### 5.2 Animator 播放联动

使用普通 Animator Controller，按需添加下表同名参数；状态机须兼容暂停、拖动跳转与重新播放：

| 类型 | 参数 | 含义 |
| --- | --- | --- |
| Bool | `ABPPlaying`、`ABPVideo`、`ABPPhoto` | 正在播放视频、已有视频帧、正在展示照片 |
| Float | `ABPSeconds` | 视频时间（秒） |
| Int | `ABPComments`、`ABPReaction` | 可见弹幕数、最近一条情绪编号（0–5） |
| Int | `ABPFocus`、`ABPPet` | 可选，分别为头部朝向对准和手指靠近的目标编号，0 为无。将空节点 `ABPFocus1` 到 `ABPFocus32` 放在距头顶约 5 厘米处。摸头采用 16 厘米范围并保留 0.65 秒 |
| Int | `ABPChoice` | 可选，0–6，每 3.7 秒换值。旧版保持默认值，需有默认演出 |
| Bool | `ABPDark`、`ABPFlash` | 可选，影片染光持续暗场及突亮短脉冲。旧版默认 false |

### 5.3 环境音与声学混响

- **环境音**：通过导出器 `ambience` 槽位传入单个 `AudioClip`（不要在 Prefab 中放 `AudioSource`）。宿主作为 2D 循环立体声底噪播放（不进场景混响），参考母带响度约 **-22 LUFS**（默认听感增益约 -10 dB），`1.8s` 淡入，视频起播或存在播放意图时 `0.36s` 自动压低暂停。**导入规格红线（导出器强制校验）**：Android 平台必须设为 **`Load Type = CompressedInMemory`**、`Preload Audio Data = false`、`Load In Background = true`（Vorbis），严禁使用 `DecompressOnLoad` + 同步加载（否则切场与退播会在主线程同步软解整段音频卡死 260–450 ms 并多占 11–13 MB PCM 内存）。
- **混响**：`reverbSeconds` 范围 `0` 至 `3` 秒（`0` 关闭，有效最小衰减 `0.1s`，房声 `-24 dB`），仅在非全景且场景可见时生效。

可在包内 `tuning.json` 添加可选的 `sceneAudio`。下例让视频播放时保留 12% 的环境声和 60% 的道具音。旧播放器忽略扩展，继续按原规则处理环境声。

```json
{"sceneAudio":{"ambienceDuringVideo":0.12,"cues":[{"path":"Chair/Joint","clip":"creak","gain":0.8,"duringVideo":0.6}]}}
```

每个 path 是 Prefab 内唯一的空叶节点，默认关闭。用 Animator 打开约 0.2 秒再关闭，每次从关到开时从节点位置播放一次，尾音跟随节点。片段从 Prefab 同级 `Sounds/<clip>.wav` 自动导出到 `sfx/<clip>`，名称与场景 ID 同样限定为小写字母、数字、短横线。最多 12 个节点，单声道 ≤48 kHz，单段 ≤12 秒，去重后共 ≤48 秒。gain、duringVideo、ambienceDuringVideo 均在 0～1，省略按 0 处理。宿主控制总音量、环境声开关和暂停。请勿在 Prefab 上挂 AudioSource。只认包内音频配置。

### 5.4 弹幕布局与 `tuning.json` 调优接口（固定屏）

| 导出选项 | 适用场景 |
| --- | --- |
| `Standard` | 浮屏或固定屏（浮屏只能选此项），沿用用户设置 |
| `ProjectedWings` | 远距离巨幕，双翼按观看位置投影 |
| `Comic` | 固定屏两侧漫画对白 |
| `Audience` | 固定屏下方观众气泡 |

- **`AudienceRow` 节点**（仅 `Audience` 需要）：根下空节点，局部坐标 `(0, 头顶高度, 排距)`，旋转归零、缩放 `(1,1,1)`，`z ∈ (1, screenZ)`、`|x| < 0.001`；10 位发言者 `x = (i - 4.5) × 0.72m`（`i = 0..9`），气泡在节点前 `0.14m`，须满足头顶上方至少留 `0.82m` 且不遮挡从眼点 `(0, 1.25, 0)` 看向银幕底边的视线。
- **`tuning.json` 三层覆盖与热重载**：按「内置默认 → 包内 `tuning` 资产 → 旁路 `Creators/<id>.tuning.json`」逐层合并（上限 32 KiB，容忍尾随逗号，数值由宿主自动安全夹紧），旁路文件在头显运行时热生效无需重打 `.abscene`。固定屏场地支持顶层字段 `roomOffset`（`{x,y,z}`）、`screenPosition`（`{x,y,z}`）、`screenScale`（倍率）、`screenCurveRadius`、`freeScreenMaxDistance` 及分组 `comic`、`audience`、`wing` 参数；所有虚拟环境（浮屏与固定屏）均支持通过清单字段 `foveation`（`SceneFoveation`：`Default` / `Off` / `Low` / `Medium` / `High` / `LowDynamic` / `MediumDynamic` / `HighDynamic`）或 `tuning.json` 顶层字段 `"foveation"`（如 `"off"` / `"low"` / `"medium"` / `"lowDynamic"` / `"default"`）指定并热调当前场景的 FFR 注视点渲染策略（未指定时沿用宿主默认）。

### 5.5 导演模块（`director`，可选）

让小人演员在房间里自主生活、互相打闹并回应观众的数据驱动模块。导演数据写在 `tuning.json` 顶层 `"director"` 对象里（旁路 `Creators/<id>.tuning.json` 优先于包内，同样计入 32 KiB 上限、可热重载），场景包本身仍然只含白名单组件，禁脚本原则不变：宿主检测到 `"director"` 且 `version` 为 1 时，在房间实例上运行时挂 `SceneDirector`（SceneKit 自带），读不出数据时只警告、房间照常可用。

- **数据结构**（房间局部空间，米/度）：`gap`/`quietGap`（平时与观影时的演出间隔）、`area`（`y` 站立面高、`minX/maxX/minZ/maxZ` 活动范围、`blocked` 禁入圆盘）、`spots`（朝向观众的互动点）、`actors`（`id`、`path`、初始 `posture`/`x/z/yaw`、`radius`、`turnSpeed`、`head`/`neck` 骨骼路径、`face` 渲染器路径）、`props`（`path`、初始位姿、`symmetry` 对称数、`holder`/`slot` 初始持有者）、`postures`（姿势 = 动画 + 手持道具集合）、`clips`（动画名、时长、循环、`look` 看人强度、`from/to` 进出场姿势、`cues` 道具事件、`cuts` 姿势切换、`faces` 表情格时间表、`path` 位移关键点）、`gaits`/`links`（步态与衔接）、`acts`（`weight`/`cooldown`/`timeout`/`priority`、`when` 条件、`cast` 角色与步骤序列；步骤含 `go` 走位（`back` 倒走、`freeze` 被盯姿势）、`play` 播段、`sync`/`wait` 齐步走、`mark` 同步点）。
- **包内配套要求**：`actors[].path` 下须有 Animator 且 Controller 含 `clips[].animation` 同名状态；`head`/`neck` 为骨骼路径（供注视观众时转头叠加）；`face` 为使用 `_FaceCell` 表情格材质的 Renderer；可手持道具的角色在骨骼下放空节点 `Slot.<slot>`；道具根在 `props[].path`。道具放下后留在原地，不自动归位。
- **运行时感知**：宿主每帧传入眼点位置、视线方向、双手位置与观影状态；演员被注视数秒会定格（手里东西一致时保持当前姿势），被一直盯着会放弃恶作剧；手伸到演员头附近 16 厘米内算摸头。
- **房间回正与烘焙光照**：演员/道具 Shader 的探针光与纸灯位置烘在房间空间。房间被宿主回正或转向时，`SceneDirector` 逐渲染器写入 `_QuietRoomPose`（`xyz` 房间原点世界坐标，`w` 房间 yaw 弧度；全零表示烘焙原位），相关 Shader 用它把世界坐标换回房间空间取光。房间本体使用光照贴图，不受影响。
- **验证**：纯逻辑由 `Tools/PlaybackRules.Tests` 的 `StageDirectorTests` 覆盖；整包可用批处理入口 `ABPlayer.Editor.SceneKitChecks.VerifyPackages`（设 `ABPLAYER_TEST_SCENES` 指向 `.abscene` 所在目录）加载并在平移旋转后的房间里排演十分钟，检查演员不出活动区、道具不飞、演出能推进。

## 6. 交付前验收

用新目录导出，核对文件名与清单中文 `title` 一致且零报错。在头显实机核验双眼立体无错位、亮度滑块与沉浸染光/场灯压暗正常、前倾与重定位、字幕、弹幕开关、照片模式、切换全景后隐退与返回、卸载文件后正常启动。异常优先核对 Unity 版本（`6000.0.85f2`），再查日志中的 `[Scene Kit]`、`[ABPlayerEnv]` 与 `[VenueTuning]`。
