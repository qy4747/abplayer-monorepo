# Wave 2 施工卡：播放身份与服务稳态（Stage 2A）→ 极简全局 3D 开关与平面驻留（Stage 2B）（v1.2）

> **前置条件**：Wave 1 已完成并 commit；执行前先读 `00-INDEX-AND-CONTRACTS.md`（契约 C、D、E、六章基线、七章 26 项 3D 验收表）。
> **波次组织（单窗口内分两阶段，降低耦合与上下文压力）**：
> - **Stage 2A**：4 路按目录并行（`services/avm/`、`services/spatial/`、`desktop/`、`quest-apk/` 非 3D 播放/固定模块），完成统一身份、固定缓存桌面独占、Spatial 稳态与零锁快照、桌面清缓存/拆超时/消击键扫盘 → 跑通 Stage 2A 自动化回归。
> - **Stage 2B**：基于稳定的播放身份，先采一组改前 Quest 3 端侧基线（如设备在线），再专注完成 `quest-apk/` 极简全局 3D 开关与平面视频持久驻留（彻底统管平面起播、成功进 3D 才保存开启、按解码器实例恢复、严禁进入 VR180/360）→ 跑完 26 项 3D 验收表。

---

## Stage 2A：播放身份统一、固定桌面独占与服务稳态

### 2A-AVM（独占 `services/avm/`，严禁碰旧前端）

#### W2-A1 择优合入纯后端多版本与连续分段协议
- **参考来源**：`H:\dengji85\avm-server\app\multipart.py` 与 `app/quest.py:74-167`（仅纯后端，严禁同步任何前端）。
- **涉及文件**：`services/avm/app/multipart.py`（新增）、`services/avm/app/quest.py`、`services/avm/app/parser.py:321`
- **核心约束**：
  1. `POST /api/quest/playback/{movie_id}` 严格区分多版本（1080p vs 4K）与连续分段（CD1/CD2/VR 分卷），绝不把多版本拼成连播；显式 `file_id` 最高优先；缺段返回 HTTP `409` 及缺失段号。
  2. 响应始终返回 `start_index` 与完整 `files` 数组（单文件片返回 1 元素数组），消除 APK 二次 `GET /api/movies/{id}`。
  3. `POST /api/quest/state/{ticket}` 强制校验 `file_id` 归属会话 `files`，仅末段完播才标 `finished=True`。

#### W2-A2 修复 Web 进度覆盖错段问题
- **涉及文件**：`app/api.py:2157-2165`、`app/store.py:1198-1212`
- **核心约束**：**不能**简单用 `COALESCE(excluded.file_id, watch_progress.file_id)`（会用第 1 段的 5 分钟覆写第 2 段的 25 分钟）。改为把 `file_id` 与进度绑定更新：多文件影片若请求缺少 `file_id` 且库中已有具体 `file_id` 进度，拒绝覆盖已有文件级进度；单文件影片自动补全其唯一 `file_id`。

#### W2-A3 消除详情到播放 39 条重复 SQL
- **涉及文件**：`app/api.py:83, 172, 225, 1605, 2149, 2157`、`app/store.py:519, 1073-1101, 1302-1349`
- **核心约束**：用轻量 `movie_exists()` / `movie_files_only()` 替代各路由对 7-SQL `movie_detail()` 的滥用；`similar_movies()` 改用关联索引先缩候选集；`GET /api/movies` 增加 `?fields=compact` 轻量返回模式。目标：详情→单文件起播总 SQL 从 39 条压至 ≤ 12 条。

---

### 2A-Spatial（独占 `services/spatial/`）

#### W2-B1 GPU 工作线程与下载线程异常隔离
- **涉及文件**：`spatial_3d_server/job_manager.py:898-905, 1289-1311, 1353-1454`、`app.py:211-220`
- **核心约束**：`_worker_loop()` 与 `_download_worker_loop()` 顶层加异常兜底，`_run_gpu_phase()` 的 `try:` 提前到 `L1354`（覆盖 `recycle_inside_cache`、`mkdir`），单任务异常只标该任务失败并释放 `rendering_active`，绝不杀死唯一工作线程；`/health` 补齐 `worker_alive` 与 `engine_state`。

#### W2-B2 原子 HLS 发布校验 + 安全增量播放单解析
- **涉及文件**：`job_manager.py:302-308, 1314-1352, 1498-1529`、`pipeline/engine.py:1170`、`pipeline/hls_writer.py:25`
- **核心约束**：
  1. `_sync_staging_hls()` 严禁 `except OSError: pass`；采用独立发布版本目录或先校验全部新增分片到位再原子切 `index.m3u8`（避免覆盖毁掉上一版可播缓存），任何分片缺失/0 字节/复制失败均不得标 `ready_full`。
  2. `hls_writer.py` 增量解析不能只看 `mtime`/`size`：遇到播放单被重写、原子替换、文件缩短、任务重试或分片被删时，必须失效缓存全量重读。

#### W2-B3 源识别、完整去重键、长片提交模式
- **涉及文件**：`online_feeds.py:245-250`、`job_manager.py:484-508, 528-678, 1216-1251`、`models.py:99`
- **核心约束**：
  1. 存在的本地绝对路径优先于 `BV...` 正则；短链保留 `?p=N`。
  2. 去重键包含 `library_id`、标准化 URI、`quality_preset`、`stereo_mode`、`auto_convergence`、`divergence`、`convergence`、`is_native_3d`（含普通本地文件去重），返回 `requested_preset` 与 `effective_stereo_method`。
  3. 长片提交支持 `mode: "prewarm" | "full" | "priority"`，状态明确区分 `prewarmed_idle` vs `rendering`。

#### W2-B4 零锁指标快照（列表与单任务统一）+ `focus_job` 最小写盘
- **涉及文件**：`app.py:221-258`、`job_manager.py:250-274, 332-366, 415-451, 1528`、`cache_manager.py:36-78`
- **核心约束**：
  1. 按契约 D 维护内存 `metrics` 快照（分片增删增量更新 + 低频后台校准），**`GET /api/spatial/items` 与 `GET /api/spatial/items/{id}/status` 均直接携带同一份 `metrics`**；彻底移除请求路径和 `_lock` 内的同步 `rglob`/`stat` 扫盘。
  2. `focus_job()` 重复设置同一焦点直接 no-op 返回；切换焦点仅持久化旧焦点与新焦点（最多 2 个文件）。

---

### 2A-Desktop（独占 `desktop/`）

#### W2-D1 修复 `clear-unretained` 响应解析 + 确认提示
- **涉及文件**：`internal/spatial/client.go:145-157`、`internal/spatial/spatial_test.go:30-32`、`uiapp/app.go:601-612`
- **核心约束**：严格按契约 D 解析 `Removed []string`、`RemovedCount`、`Failed`、`FreedBytes`；用真实 JSON 重写单测；清理前弹出含释放数量与容量的确认框。

#### W2-D2 独立健康超时 + 零冗余轮询 + 修复 `DiskCache` 重复遍历
- **涉及文件**：`uiapp/app.go:377-498`、`internal/spatial/manager.go:251-252`
- **核心约束**：Spatial 与 AVM 使用独立超时与协程；消费 Spatial 列表自带指标取消逐任务 `/metrics` 轮询；AVM 1.6s 只调轻量 `/api/health`，`/api/server/info` 改为按需拉取；`DiskCache()` 单次遍历完成视频与字幕分类统计；任务删除同步清理 `metricsByID`；无状态变化不调 `invalidate()`；把 `a.adbAvailable` 接入设备状态栏展示。

#### W2-D3 消除设置输入框每击键 UI 线程同步扫盘
- **涉及文件**：`uiapp/page_settings.go:100-116`、`uiapp/app.go:327-339`、`internal/spatial/manager.go:93, 275-336`
- **核心约束**：输入编辑期仅改草稿态，失焦/回车/防抖后异步保存；`RefreshModels()` 移至后台协程且仅路径实际变化时才扫描。

---

### 2A-APK（独占 `quest-apk/` 非 3D 模块）

#### W2-C1 统一多版本/分段、任务 `file_id`、普通本地 `stream2d`、B 站分 P 与 AI 字幕
- **涉及文件**：`AvmMultipartResolver.cs:87-150`、`Catalog.cs:249-327`、`CatalogDetailDrawer.cs:282, 433`、`CatalogToolbar.cs:699, 717`、`VideoPlayerManager.cs:290-322, 617-658, 840-870, 1077-1135, 1252`、`SubtitleController.cs:320-335`
- **核心约束**：
  1. 优先消费 AVM `playback` 返回的 `files` 与 `start_index`；`AvmMultipartResolver` 分组失败不再兜底返回全部 `raw`；`CatalogDetailDrawer` 同时暴露多版本与分段入口（不再藏掉独立 4K）。
  2. 任务列表播放按钮传入 `job.Media.FileId` 替代 `-1`，避免点 Part 2 已完成 3D 任务播成 Part 1 的 2D。
  3. PC 普通本地文件（`source == "local" && avmMovieId == 0`）点「先看 2D」或 3D 回退 2D 走 Spatial `/api/spatial/stream2d?source=local&uri=...`，绝不进 B 站解析。
  4. B 站切分 P 同步更新规范化源 URI 并清旧 `feed.spatialCache`；修复 `ResolvePartScopedMedia()` **P2+ 切回 P1** 漏判；`SubtitleController.ComputeSourceUri()` 改用统一当前分 P/EP 来源（保持原生 B 站字幕走 CID 不变）。
  5. 缓存刷新发现当前 `spatialCache` 被删即失效引用；3D 回退刷新协程独立管理，取消时保证清 `resolving`。

#### W2-C2 固定缓存 APK 端纯只读（彻底删除收藏联动改写）
- **涉及文件**：`AvmClient.cs:97-105`、`MediaCatalogRepository.cs:405-417, 758-772, 914-945`
- **核心约束**：按用户 A2 拍板，**完全删除** APK 端 `SyncLocalFavorite()` 触发 `Spatial.Retain(false)` 与 `PendingUnlock` 的代码；APK 仅只读展示缓存的 `retained` 状态角标，绝不写入或解除 PC 桌面端固定的缓存。

---

## Stage 2B：APK 极简全局 3D 开关与平面持久驻留（独占 `quest-apk/` 3D 模块）

> **改前建议**：若 Quest 3 在线，先采一组现有端侧 3D 切换与起播耗时基线。

### W2-C3 极简全局 3D 主按钮、原生恢复与副轨安全校验
- **涉及文件**：`VideoConversionController.cs:22-36, 111-115, 173-239, 285-319, 1033-1154`、`PlaybackFormatPopup.cs:468-490, 726-760, 820-825`、`PlaybackToolbar.cs:865-971`
- **核心约束**：
  1. 严格按总纲 **契约 E 表格** 实现：任何平面 3D 激活态点顶栏**永远关闭回 2D**（原生平面 SBS/OU 自动切单眼平面 2D，绝不把 `SecondaryReady` 放到 `IsOnDevice3DActive` 前）；原生平面 3D 已关成单眼 2D 时，再点顶栏**优先恢复原生立体 3D**；关闭后加短暂防误触保护，不立刻闪绿灯诱发误点；清理本地无效副轨预加载，**保留** PC 后台转换与缓存。
  2. **偏好写入统一原则**：仅在实际成功进入 3D 画面后才写 `abp.pref.3d_enabled = 1`；点击提交 PC 转换仍在看 2D 等待时不改写全局开关。
  3. 平面 2D 且 PC 在线+片源支持时主按钮保持 PC 优先；PC 离线或片源不支持时直开端侧 3D 并提示原因；仅前段覆盖时弹确认框防静默归零。
  4. 放开平面 2D 下「空间格式」按钮显示，允许 PC 转换中在格式弹窗开端侧 3D；PC 就绪后仅通过轻提示条/格式弹窗切换，且切换前**必须校验会话、分段、当前播放时间与副轨位置差**（避免滞后 5 分钟跳回旧位置）。
  5. 预热期明确文案「正在开启端侧 3D · 点击取消」；移除 `PlaybackFormatPopup.cs:822` 过期 `"Depth Anything V2"`，改为 `"端侧实时 3D · 离线可用"`。
  6. 删除提交任务回调中的二次 `Spatial.Focus(item)`；`WaitForStereo` 消费 `/status` 内嵌的 `metrics.realtime_factor`，取消独立 `/metrics` 轮询。

### W2-C4 全局 3D 彻底统管起播（严格排除 VR180 / VR360）+ 解码器实例级恢复 + 修复 `explicit2D`
- **涉及文件**：`VideoConversionController.cs:877-907`、`VideoPlayerManager.cs:749, 1309`、`MyVulkanSurfacePlugin.cs:1502-1534`、`OnDeviceDepthController.cs:288, 346`、`NativeDepthPipeline.java:1786-1822`（只读核对）
- **核心约束**：
  1. **先修 `L878`**：`bool explicit2D = force2D;` 独立记录本次显式选择（清晰度切换/重连期间持续有效）；任务列表主动点「播放 3D」同样标记为本次显式 3D 选择。
  2. **彻底听全局开关**：严格按契约 E 起播决策树——`abp.pref.3d_enabled == 0` 时，除非本次显式点「播放 3D」，否则下一部平面片一律按 2D 播放（含已有完整 PC 缓存片，原生平面 SBS/OU 自动单眼 2D）。
  3. **硬约束（绝不带入 VR180 / VR360）**：凡 `Projection != Flat` 或 `view_type` 为 `VR180`/`360`（含平面预览态），**完全旁路**全局开关与自动恢复，不启动端侧推理、不改原生全景模式、不清 `abp.pref.3d_enabled`。
  4. **四层生命周期与解码器重建恢复**：维护递增 `decoder_generation`，**每个有效解码器实例最多触发一次自动恢复**（切清晰度/网络重连重建解码器后自动恢复端侧 3D 不退回 2D），而「本片主动关闭 / 取消 / 初始化失败禁止循环重试」保持在当前影片层级；新片首帧稳定后经**可调防抖参数**（初始参考 400ms，按实测手感调优；同片重建解码器可缩短恢复延迟）拉起，异步回调校验会话与解码器代次。
  5. **硬禁令**：任何自动驻留绝不向 PC 提交新转换任务。

---

## Wave 2 验收门禁

- **Tier 1（必须全绿）**：`py -3 scripts/verify_all.py` + 补齐的新增回归单测（AVM 409 缺段 / 多文件无 `file_id` 不覆写进度 / 功能等价前提下 39→≤12 SQL；Spatial 线程隔离 / 原子 HLS 校验 / 增量解析重截断 / 去重档位 / 含 `BV` 绝对路径 / 列表+状态双带 `metrics` / `focus` ≤2 写盘；Desktop `ClearUnretained` 真响应 / 独立超时；APK 自动化单测覆盖 `explicit2D`、全局关抑制 PC 缓存与原生 SBS/OU 单眼 2D、`decoder_generation` 校验）。
- **Tier 2 / Tier 3（3D 项必须真机实测）**：逐条填写总纲第七章 **3D-01 ～ 3D-26**（重点实测 **3D-17 VR180/VR360 完全旁路**、**3D-23 全局关压制下片 PC 缓存/原生 SBS/OU**、**3D-24 提 PC 转换等待期不写 `3d_enabled=1`**、**3D-25 切清晰度重建解码器自动恢复端侧 3D**、**3D-06/07 关端侧不跳 PC 不闪绿灯**、**3D-22 零未授权 PC 队列任务**），并验证 PC 固定缓存不被 APK 浏览影响、Part 2 3D 任务准确播 Part 2、本地普通文件 `stream2d` 正常播。
- **通过后提交**：`feat(wave2): unify playback identity, lock desktop cache pin, and ship flat-only 3D persistence`

## 2026-12-12 Wave 2 验收

按本轮确认的门禁，原版行为经复核保留，改动项以 Quest 3 真机逻辑通过为准。使用 `com.abplayer.vr`、合成视频、回环 AVM 与 Spatial，实跑设备解码、端侧推理、原生合成层和播放按钮。表中通过指逻辑验收，未开展佩戴观感评分。

复测使用 `quest-apk/Tools/replay_quest.py` 的 `--preset`。先连续运行 `wave2-live`、`wave2-repeat` 核验跨进程恢复，再运行 `wave2-parts`、`wave2-pc`、`wave2-long`。回放使用开发包，会重设测试设备上的平面 3D 偏好。长片测试使用独立无线 ADB，避免共享 ADB 服务重启时丢失反向端口。耗时以 `depth-timing` 三次冷启动的中位数计。

| 编号 | 结果 | 真机核对 |
|---|---|---|
| 3D-01 | 通过 | Spatial 离线时点顶栏，端侧出图并保存开启 |
| 3D-02 | 通过 | 在线点顶栏只提交一次高质量转换，等待期为 2D |
| 3D-03 | 通过 | 外部视频禁用 PC 转换，点顶栏提示原因并开启端侧 |
| 3D-04 | 通过 | 监控转换期间可在空间格式中启用端侧 |
| 3D-05 | 通过 | 端侧开启后点顶栏回 2D，偏好为 0 |
| 3D-06 | 通过 | PC 副轨就绪时关闭端侧，主轨不变、完整缓存保留 |
| 3D-07 | 通过 | 关闭后清除本地副轨，0.8 秒内抑制就绪高亮 |
| 3D-08 | 通过 | 连续播放满 5 分钟后，副轨停在 301.020 秒，点击时主轨 303.874 秒，重新对齐后 307.153 秒 |
| 3D-09 | 通过 | 播到 8 秒后只有前 5 秒可用，取消保留进度，确认后才从头播 |
| 3D-10 | 通过 | PC 3D 关闭后回到原始 stream2d，长片继续到 311.353 秒 |
| 3D-11 | 通过 | 预热状态显示可取消，第二次点击取消，不再拉起 |
| 3D-12 | 通过 | 取消后注入迟到的 ready、换代后注入旧 error，均被丢弃 |
| 3D-13 | 通过 | 连续切片，普通片恢复端侧，完整缓存片进入 PC 3D |
| 3D-14 | 通过 | B 站 P1→P2→P1 和 AVM 文件 17→18→17，缓存跟随当前分段 |
| 3D-15 | 通过 | 暂停、恢复、注入 HTTP 403 后重取播放地址，端侧恢复一次 |
| 3D-16 | 通过 | 回片库再进、冷启动下一进程均恢复端侧 |
| 3D-17 | 通过 | VR180、VR360 各测球幕与平面预览，保留原投影、立体布局与偏好，深度请求增量为 0 |
| 3D-18 | 通过 | 离开全景后下一部平面片恢复端侧 |
| 3D-19 | 通过 | 任务列表先看 2D，重建解码器后仍为 2D，全局偏好仍为 1 |
| 3D-20 | 通过 | 连续切 5 部影片，仅在最后一部发起 1 次深度请求 |
| 3D-21 | 通过 | 预热时模拟引擎中止，提示失败并回退 2D，重建后同片不重试 |
| 3D-22 | 通过 | 五组回放共两次提交，均来自顶栏主动点击，自动提交、独立 metrics 轮询、固定状态写入均为 0 |
| 3D-23 | 通过 | 关闭后完整缓存走原片，SBS、OU 单眼显示，任务列表播放 3D 命中 Part 2 文件 17 |
| 3D-24 | 通过 | 提交后等待期间切片，下一部保持 2D |
| 3D-25 | 通过 | 画质重载后解码器代次加一，新实例自动恢复一次 |
| 3D-26 | 通过 | SBS、OU 单眼态再次点击均在原解码器恢复立体，偏好为 1 |

Quest 3 改前 → 改后，单位为毫秒。起播 787.16 → 681.83，端侧开启 207.14 → 210.68，关闭 1.12 → 1.34，稳定期 120 帧平均帧间隔 11.36 → 11.29。

RTX 5090 D v2 对同一段 10 秒 1080p60 合成视频交替运行 Wave 1 与 Wave 2 的转换逻辑，复用预热后的模型，各取 6 轮中位数。转换速度 83.14 → 82.37 FPS，首分片 2.181 → 2.186 秒，预缓冲 3.416 → 3.424 秒。两版均完成 600 帧，输出 60 FPS。
