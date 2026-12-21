# ABPlayer Monorepo 全链路重构施工总纲与跨端契约（v1.2 最终定版）

> **用途**：本目录包含 **1 份总纲契约 + 4 份可独立投喂新窗口的施工卡**（`WAVE-0`～`WAVE-3`）。
> 新窗口执行任一波次时，只需读取**本文件 + 对应 `WAVE-X.md`**，即可凭精确文件锚点、统一契约、分阶段子代理边界、定量基线与验收表直接施工，**无需对旧仓库重复摸底**。

---

## 一、导航索引与波次依赖总览

| 文档 | 目标 | 内部执行节奏 | 门禁要求 |
|---|---|---|---|
| **总纲**（本文件） | 已拍板决策、目录拓扑、三阶段分发切换、跨端契约 A–F、定量性能基线、20+ 项 3D 验收表、18 条禁区 | — | 全波次唯一契约真源 |
| [WAVE-0-MONOREPO-BOOTSTRAP.md](./WAVE-0-MONOREPO-BOOTSTRAP.md) | 建 `H:\dengji85\abplayer-monorepo`、只读迁入五个旧源码目录工作区（迁入前/后 A/B/C 哈希校验）、解耦运行数据目录（分发版默认 `%LOCALAPPDATA%\ABPlayer`）、落齐**最小可用**导出/构建/递增版本号/验证脚本与独立打包黑名单 | 主代理算基线哈希 A 并锁结构 → 3 路分目录迁入 → 主代理 A/B/C 哈希校验与全量基线验证 | Tier 1 离线全绿（含 `race`/Unity/APK 试编）；旧目录零改动 |
| [WAVE-1-SAFETY-AND-PAIRING.md](./WAVE-1-SAFETY-AND-PAIRING.md) | **P0 数据安全 + 服务底座 + 配对凭据**：AVM 全入口显式删除与扫描保护、桌面服务归属与 `portkill` fail-closed、**双服务同步落齐 `library_id`/健康/注销基础契约**、ADB/LAN 配对协议与凭据隔离、APK 加密令牌与首连确认 | 主代理锁契约 → 4 路严格按目录并行 → 主代理集成联调 | Tier 1 全绿；Tier 2 真机配对（设备离线可挂待验清单） |
| [WAVE-2-PLAYBACK-3D-AND-STABILITY.md](./WAVE-2-PLAYBACK-3D-AND-STABILITY.md) | **分 2A → 2B 两阶段**：**2A** 统一多版本/分段/分 P/文件级进度/`stream2d`/固定缓存桌面独占/Spatial 线程与原子 HLS 及全量+单任务指标快照/桌面拆超时与修清缓存；**2B** 极简全局 3D 开关与平面驻留（严禁进入 VR180/360）+ 改前真机基线 | 先跑 **Stage 2A**（4 路按目录）并过测 → 再跑 **Stage 2B**（APK 3D 专项） | Tier 1 全绿；**3D 体验项必须过 Tier 2/3 真机验收** |
| [WAVE-3-PERF-UX-AND-RELEASE.md](./WAVE-3-PERF-UX-AND-RELEASE.md) | **渲染性能 + 体验打磨 + 正式分发加固**：APK 共享画布按需重绘/进度环/列表虚拟化/断网保活/覆盖设置/首页收敛；桌面虚拟化/停空闲波形/10 项交互断点；模型 0 字节与依赖检测；全新分发包名正式签名与隔离数据实测 | 主代理锁 UI/发布清单 → 3 路按目录并行 → 真机 A/B 性能对照 + 隔离真实数据全链路验收 | **Tier 1–3 与 Tier 4A 全部通过**后方可执行 Tier 4B 正式切换 |

---

## 二、已拍板的产品与架构总决策（硬约束，禁止擅改）

1. **全新分发版 Monorepo + 全新分发包名，自用版全程不动**：
   - 新仓定位为**正式分发版**，路径 `H:\dengji85\abplayer-monorepo`，对应四个模块（桌面、AVM、Spatial、Quest APK）。
   - 日常在跑的五个旧源码目录（`ab-player-desktop`、`avm-review` 及其线上 8770 进程与真实 `data/library.db`、`avm-server`、`spatial-3d-server`、`ab-player`）作为**自用基线全程保留、零改动、不中途切换**。
   - **全新分发 APK 包名**：新仓采用独立分发包名 **`com.abplayer.vr`**（可在 `contracts/schema_version.json` 单源配置）配正式发布签名，与头显里日常在用的自用包 `com.abplayer.xr`（Debug 签名）**天然并存、永不覆盖冲突**。
   - **分发版默认数据目录**：业务代码默认使用 `%LOCALAPPDATA%\ABPlayer`（首次使用允许用户为大型模型与 3D 缓存选择其他磁盘，避免挤爆 C 盘）；本机开发期通过启动配置/环境变量 `ABPLAYER_DATA_DIR=H:\dengji85\abplayer-data` 覆盖，**严禁将 H 盘硬编码进业务代码**。
2. **AVM 唯一源码基线（绝不同步旧前端）**：
   - 以当前线上运行且最完善的 `H:\dengji85\avm-review` 工作区为唯一基线（含 `app/roots.py`、增强 `parser.split_volume` 及线上 `web_dist`）。
   - **严禁**从 `avm-server` 同步前端；仅在 Wave 2A 择优吸纳 `avm-server` 纯后端的 `app/multipart.py` 与 `app/quest.py`（多版本分组、缺段 409、playback 回传 `files`/`start_index`、`file_id` 作用域状态）。
3. **固定缓存（Pin / Retain）收归 PC 桌面端独占写入**：
   - 端侧 3D 纯实时无需缓存，PC 也向实时拖动演进；固定缓存仅在显卡性能不足需要离线整片全缓时才有意义。
   - **权限一刀切**：仅 **PC 桌面端「缓存管理」** 可手动固定 / 取消固定；**Quest APK 纯只读展示**（可看「已固定」标记），彻底删除 APK 浏览/收藏自动改写 Spatial 驻留与 `PendingUnlock` 逻辑；「收藏」与「固定缓存」彻底解耦，**第一阶段不做任何自动固定**。
4. **平面 2.5D** 按契约 E 执行。普通平面由用户开关控制，原生立体按片源格式播放，全景和手动立体格式旁路全局偏好。
5. **分级验收门禁（兼顾离机开发与正式分发）**：
   - **Tier 1（离线开发与自动化）**：`go vet`、`go test -race`（工具链支持时）、AVM/Spatial `pytest`、深度 DLL 测试、Unity 编译与 PlayMode 验证、APK 基线试编校验。不依赖真机的后端/桌面工作过 Tier 1 即可推进。
   - **Tier 2（Quest 真机可执行验证）**：ADB/LAN 配对、包版本校验、3D 状态机、帧耗时采样。真机休眠/未连时记入待验清单，允许先推非真机依赖任务。
   - **Tier 3（佩戴视觉与舒适度确认）**：用户戴机确认 3D 观感、双目相位、画布清晰度、空间阅读舒适度。
   - **Tier 4A（分发版隔离真实数据验收通过）**：用一致性快照副本在隔离环境跑通真实片库全链路（严禁对真实媒体做破坏性操作）。
   - **Tier 4B（正式自然切换完成）**：Tier 4A 通过后，备份原库、停旧服务、启动新分发版接管日常运行并核验通过。

---

## 三、三阶段数据隔离与正式切换流程（彻底消除新旧混跑风险）

> **旧自用程序永久安全警告（即便未来切到分发版，旧程序本身依然带高危缺陷，不可误点）**：
> 1. 严禁操作旧 AVM 网页的「劣质片筛查 → 清理」（旧线上及旧 EXE 内嵌前端永久含有 P0 物理误删）。
> 2. 严禁用旧 `ab-player-desktop\dist\ABPlayer-Desktop.exe` 接管 8770 外部进程后关窗口（会按端口强杀外部 PID）。

| 阶段 | 使用的数据目录 | 允许的操作与安全硬约束 | 退出 / 切换条件 |
|---|---|---|---|
| **阶段 1：开发期**（Wave 0–3） | 开发配置指向 `H:\dengji85\abplayer-data\`（空库 + 合成媒体库）；分发默认 `%LOCALAPPDATA%\ABPlayer` | 全部读写、破坏性误删回归测试、Schema 升级（写入 `library_id`）；**禁止连接或读写旧自用 8770/8790 与 `avm-review\data\`** | 不触碰旧自用目录与真实媒体 |
| **阶段 2：分发版隔离验证期**（Tier 4A，Wave 3 产出 EXE+APK 后） | 独立隔离目录 `H:\dengji85\abplayer-staging-data\`（以 **SQLite 一致性在线备份/WAL 快照** 复制 `library.db` + `covers/` + `previews/` + `avatars/` + `fanarts/` + 清洗后配置） | **⚠️ 数据库隔离 ≠ 真实媒体隔离**（库内记录仍指向真实 `E:/F:/D:/Y:` 文件！）：<br>1. 隔离启动前必须清洗端口、扫描目录、服务地址与凭据，严禁连向旧服；<br>2. **真实媒体严格只读**（仅验证库兼容、封面加载、2D/3D 播放，**严禁执行任何物理删除/移动/覆盖/清理**）；<br>3. 所有删除、回收站、清理、扫描误标验证**一律只在独立合成媒体目录执行** | Tier 4A 通过：真实 2,400+ 片库兼容、播放与封面加载零回归 |
| **阶段 3：正式自然切换与回退**（Tier 4B） | 正式数据目录（先对旧 `avm-review\data\` 整目录做只读时间戳备份，再切至分发版接管） | 1. 核对 8770/8790 确认旧进程已优雅停服（**严禁新旧 AVM 同时读写同一 `library.db`**）；<br>2. 启动新分发版 `ABPlayer-Desktop.exe` 并核对内嵌服务哈希与预期一致；<br>3. 核对桌面显示的库路径、`library_id` 与影片总数；<br>4. 保留旧自用目录与备份包作为可回退基线（旧程序风险警告永久保留于旧版说明中） | 异常时停新服、还原备份、拉起旧自用目录无损回退 |

---

## 四、Monorepo 目录拓扑（`H:\dengji85\abplayer-monorepo`）

```text
H:\dengji85\abplayer-monorepo\
├── AGENTS.md                        # 新仓统一规范（模块入口、验证命令、单源规则、回收站规则）
├── .gitignore                       # 严格按模块限定路径（避免 bare data/models/cache 误杀源码）
├── docs\blueprint\                  # 本施工蓝图目录（v1.1）
├── contracts\
│   ├── schema_version.json          # 跨端契约版本号（protocol_version）
│   └── terminology.md               # 两端统一术语表
├── desktop\                         # 迁自 ab-player-desktop（无手工 services/ 副本）
│   └── internal\embedded\assets\    # 仅存放构建脚本现打的 zip（.gitignore 忽略）
├── services\
│   ├── avm\                         # 迁自 avm-review 当前工作区（唯一源码真源）
│   └── spatial\                     # 迁自 spatial-3d-server 当前工作区（唯一源码真源）
├── quest-apk\                       # 迁自 ab-player 当前工作区（独立 Library/，禁止共享旧仓软链）
└── scripts\
    ├── export_services.py           # 单源安全导出：先验源 -> 临时目录 -> 哈希校验 -> 原子替换
    ├── build_desktop.ps1            # 每步外部命令严格查 $LASTEXITCODE
    ├── build_apk.ps1                # 自动递增 versionCode + 包体/签名/接收入口检查
    └── verify_all.py                # 统一 Tier 1 离线回归入口
```

---

## 五、跨端统一契约（硬协议约束，所有子代理必须逐字段对齐）

### 契约 A：片库、健康与能力协议（AVM ↔ Spatial ↔ Desktop）

- **桌面托管启动环境变量**：
  - AVM：`AVM_DATA_DIR`、`AVM_DB_PATH`、`AVM_LIBRARY_ID`（如库内尚无 `library_id` 则首次启动持久化到库 `meta` 表；只读验证模式下可仅内存派发不写库）。
  - Spatial：`SPATIAL_AVM_DB`、`SPATIAL_AVM_LIBRARY_ID`、`SPATIAL_DATA_DIR`、`SPATIAL_SUBTITLE_MODEL`。
- **AVM 轻量健康（`GET /api/health`）**（不扫盘、不重查统计）：
  ```json
  {
    "ok": true,
    "library_id": "550e8400-e29b-41d4-a716-446655440000",
    "db_path": "H:\\dengji85\\abplayer-data\\avm\\library.db",
    "bind_scope": "lan",
    "version": "1.13.1-mono"
  }
  ```
  - `GET /api/server/info` 改为仅在上线、地址变化、进入同步页或下发前按需调用。
- **Spatial 健康与能力（`GET /api/spatial/health`）**（Wave 1 先落齐 `ok`/`avm_*`/`capabilities` 基础字段，Wave 2 补齐 `engine_state`/`worker_alive`）：
  ```json
  {
    "ok": true,
    "engine_state": "ready",
    "worker_alive": true,
    "avm_db_path": "H:\\dengji85\\abplayer-data\\avm\\library.db",
    "avm_library_id": "550e8400-e29b-41d4-a716-446655440000",
    "avm_library_match": true,
    "capabilities": {
      "subtitle_models": ["large-v3-turbo"],
      "active_subtitle_model": "large-v3-turbo",
      "bilingual_translate": false,
      "translator_reason": "translator_unconfigured"
    }
  }
  ```

### 契约 B：设备配对与回执协议（Desktop ↔ APK，`protocol_version = 2`）

桌面沿用 `avm_token`，AVM 和 Spatial 共用这一份凭据。Quest 仅向已配对的片库地址和同协议、同主机的已配置 Spatial 端口发送 `X-Access-Token`。HLS 子请求和重定向还必须与播放清单同源。所有路由均需鉴权，只有来自回环地址、Host 为本服务端口的 localhost 或 127.0.0.1、且 Origin 缺失或同源的请求享受本机豁免。配对验证始终检查请求头。两服务默认监听 0.0.0.0，桌面选择仅本机后重启两服务生效。

远程任务和字幕仅接收片库身份、票据和 B 站链接。桌面本机可登记绝对路径。2D 文件流按片库记录或已登记任务源核对实际文件，图片代理和网络下载逐跳校验域名与公网地址。

- **身份字段严格拆分（严禁混用）**：
  - `pairing_generation`（Desktop 内部 `uint64` 自增）：仅桌面内部用于丢弃旧协程迟到回调，不发往 APK。
  - `session_id`（两端共享随机字符串，如 16 字节 hex）：写入配对载荷并由 APK 原样回传 `/ack`，两端核对一致。
  - `desktop_id`（桌面持久化 UUID）：APK 用于记录可信电脑唯一身份。
  - `desktop_name`（友好主机名/显示名）：仅用于头显确认弹窗展示，不作身份键。
  - `protocol_version`（整数 `2`）：桌面与 APK 双方携带，用于向后兼容探测。
- **ADB 启动参数与新包名隔离**：
  - 目标包名统一读取单源配置 **`com.abplayer.vr`**（与自用 `com.abplayer.xr` 并存不冲突）；
  - 对传给 `adb -s <serial> shell` 的完整 URI 与包名做 POSIX 单引号转义（`'` → `'\''`），严禁裸传 `&code=`；
  - LAN 扫码 DeepLink 使用独立分发 scheme（如 `abplayer-dist://config` 或应用内直接扫码拉取），避免双包共存时 Android 弹出应用选择框或误唤起旧自用 `com.abplayer.xr`。
- **APK `/ack` 标准响应（`POST {scheme}://{authority}/ack`，Header `X-Pair-Token: <code>`）**：
  - **部分失败示例（`ok` 必须为 `false`！）**：
    ```json
    {
      "protocol_version": 2,
      "ok": false,
      "status": "partial",
      "session_id": "a1b2c3d4e5f60718",
      "desktop_id": "9f8e7d6c-5b4a-4321-9876-abcdef012345",
      "desktop_name": "DESKTOP-5090",
      "results": {
        "avm":      { "requested": true, "saved": true,  "verified": true,  "message": "" },
        "spatial":  { "requested": true, "saved": true,  "verified": true,  "message": "" },
        "bilibili": { "requested": true, "saved": false, "verified": false, "message": "Cookie 已过期" }
      },
      "message": "连接已保存；B站登录态校验失败"
    }
    ```
- **判定与兼容铁律**：
  - `ok == true` **当且仅当** `status == "applied"` 且所有 `requested == true` 的子项均 `saved == true` 且 `verified == true`。
  - 非法 JSON、`session_id` 不匹配、超时未收到 `/ack`（`status = "unconfirmed"`）、拒绝（`"rejected"`）或取消（`"cancelled"`）均**严禁显示绿色成功**。
  - **旧版 APK（v1 无 `protocol_version`/`results`）兼容**：桌面识别 `protocol_version < 2` 时，仅当显式 `ok == true` 且带非空有效 JSON 才记为「已下发（旧版头显未逐项校验，建议升级 APK）」，绝不把空响应/非法 JSON/超时伪造为成功。

### 契约 C：影片、版本、分段、文件与转换参数身份（AVM ↔ Spatial ↔ APK）

- **唯一身份维度**：`(library_id, source_type, movie_id | bvid, version_key, file_id | part_page | episode_id, quality_preset, stereo_mode, auto_convergence, divergence, convergence, is_native_3d)`。
- **AVM `POST /api/quest/playback/{movie_id}`**：
  - 始终返回 `start_index` 与 `files: [{ file_id, filename, size, resolution, media_path, part_number }]`（单文件片返回 1 元素数组）。
  - 同番号多版本绝不串成连续分段；显式 `file_id` 最高优先；缺段返回 HTTP `409`（附缺失段号）。
- **PC 文件夹**与 AVM 扫描目录独立，沿用配对协议 v2。
  - 仅桌面本机可通过 `GET/PUT /api/desktop/folders` 和 `GET/PUT /api/desktop/library-folders` 分别管理共享目录与扫描目录。写入时核对 `library_id` 和原目录列表 `previous`。
  - 头显通过 `GET /api/quest/folders` 按 `folder_id`、`offset`、`limit` 浏览。省略 `folder_id` 时返回共享根目录。只返回目录标识和文件条目，不接受客户端路径。
  - `POST /api/quest/folder-playback/{file_id}` 复用媒体票据与进度接口。共享视频使用 `movie_id == file_id`，范围为 `2^30 < file_id < 2^31`。AVM 和 Spatial 均校验共享归属与文件身份。进度保存在 `pc_entries`，取消共享会撤销该目录下的标识与票据。文件浏览、播放不写入 AVM 影片、观看历史或推荐。
- **图片共享**沿用协议 v2，和视频分别授权。桌面本机通过 `GET/PUT /api/desktop/photo-folders` 管理，沿用 `library_id` 与 `previous` 并发校验。头显通过 `GET /api/quest/photo-folders` 同样分页，图片条目为 `kind=photo`、`photo_id`、`name`、`size`。通过 `GET /api/quest/photos/{photo_id}?library={library_id}` 取 2D 图片，缩略图附加 `thumb=true`。通过 `GET /api/spatial/photos/{photo_id}?library={library_id}` 取左眼在左的全宽 SBS JPEG。两端读取时复核目录授权、文件大小与修改时间。图片不创建视频任务、不写播放记录。
- **图片模型**由桌面 `config/settings.json` 的 `photo_model` 独立指定，默认 `v2`，可选 `v3`。Spatial 在每次转换时读取，成功响应的 `X-Photo-Model` 标识实际模型。头显不指定模型。缺少模型返回 424，GPU 忙返回 429，均保留 2D。桌面下载调用 `bootstrap_nunif.py --photo v2|v3`。低显存视频档共用 V2 权重时，视频安装程序在 hub 写入 `video-depth.txt` 标记已校验的视频权重名。
- **文件级进度写回安全约束**：
  - `POST /api/quest/state/{ticket}` 必须校验 `file_id` 属于会话 `files`。
  - Web `PUT /api/movies/{movie_id}/progress` 必须将文件身份与进度绑定提交；若请求未带 `file_id` 且影片属于多文件/数据库已有具体 `file_id` 进度，**拒绝覆盖已有不同文件的进度**（仅单文件影片允许自动补全唯一 `file_id`）。
- **Spatial 源识别与普通本地 2D**：
  - 存在的本地绝对路径优先于 `BV...` 正则；B 站短链保留 `?p=N`；去重键覆盖全部影响渲染的参数（含 `library_id` 与 `quality_preset`）。
  - PC 普通本地文件在 APK 点「先看 2D」或 3D 回退 2D 统一走 **`GET /api/spatial/stream2d?source=local&uri=...`**（或 `.m3u8`），绝不进入 B 站解析器。

### 契约 D：缓存固定（桌面独占）与统一任务指标快照

- **固定缓存权限**：仅 PC 桌面端「缓存管理」调用 `POST /api/spatial/items/{id}/retain`；APK 不再发送任何 `retain` 写入请求（只读展示 `retained` 角标）。
- **列表与单任务共享同一份内存指标快照**：
  - `GET /api/spatial/items` **与** `GET /api/spatial/items/{id}/status` **必须同时附带**同一份轻量内存 `metrics` 对象：
    ```json
    "metrics": {
      "realtime_factor": 1.43,
      "source_fps": 60.0,
      "output_fps": 60.0,
      "encode_fps": 85.8,
      "disk_bytes": 124518400,
      "stage": "rendering",
      "updated_at": 1765500000.0
    }
    ```
  - 枚举 `stage`：`queued | prewarming | prewarmed_idle | rendering | ready_full | error`。
  - `metrics` 暂不可用时字段返回 `null`/保守策略（不得把 `0` 误当作高倍速）；**禁止在任何 HTTP 请求处理或全局 `_lock` 内执行同步 `rglob`/`stat` 扫盘**。
- **`POST /api/spatial/cache/clear-unretained`**：Spatial 返回 `{ "ok": true, "removed": ["id1"], "removed_count": 1, "failed": [], "freed_bytes": 12345 }`，桌面 Go 严格按数组 + 计数字段解析。

### 契约 E　普通平面 2.5D 与原生立体播放

全局偏好 `abp.pref.3d_enabled` 保存在 PlayerPrefs，默认值为 0。普通平面片在偏好开启、有可用能力且未选「先看 2D」时显示 3D。片源格式由实际分段或播放描述确认后再取偏好。

| 来源或操作 | 显示和按钮 | 偏好 |
|---|---|---|
| 普通平面点击开启，包括明确点击「播放 3D」或弹窗的 3D 开关 | 优先用覆盖当前位置的 PC 轨，等待转换时使用端侧 2.5D | 写 1 |
| 普通平面点击关闭或取消预热 | 回原片，撤销本地预加载和过期回调，保留后台任务。缺少原片时在 PC 转换轨显示单眼并提示 | 写 0 |
| PC 图片 | 打开或翻图先显示原图，按偏好请求 PC 双眼图或用端侧 ZipDepth 生成单帧深度。切换时复用当前图已生成的结果。翻图清空旧深度，退出释放图片及推理资源 | 手动开启写 1，关闭或取消写 0，失败不写。处理方式单独保存在 `abp.photo.on_device`，不改变视频来源 |
| 原生 SBS / OU | 按左右或上下格式双眼播放。2.5D 按钮置灰并说明原因 | 不读不写 |
| VR180 / 360，包括平面预览 | 保持片源的投影和布局，禁用端侧深度，按钮置灰并说明原因 | 不读不写 |
| 普通平面手动切到 SBS / OU | 按选定格式显示并禁用 2.5D。切回 2D 后重新应用普通平面规则 | 立体期间不读，切换不写 |
| 「先看 2D」 | 同片换分 P、换分段、重连或重建解码器时保持，换片清除。手动格式同样限当前片 | 不写 |
| 自动起播、缓存就绪或失败 | 依据有效画面更新按钮。失败时用最后有效进度恢复，偏差不超过一个分段，满足条件则在本次播放中回到端侧 | 不写 |

普通平面始终保留「空间格式」入口。弹窗可以单独切换端侧实时 3D。PC 离线或片源不支持转换时隐藏 PC 选项，点击顶栏按钮仍可启用端侧并提示原因。用户关闭或取消预热后，迟到的回调不能重新开启 3D。

自动恢复等待当前内容、会话、轨道和解码器代次的有效首帧，避开加载、挂起、恢复进度和换轨。首次稳定窗口为 400 ms，同片重建为 150 ms。先检查完整的 PC 缓存，只有当前轨为普通平面 2D 且没有可用 PC 轨时才请求端侧。每代只请求一次自动端侧初始化，失败后保留偏好并抑制循环重试。自动恢复不提交 PC 任务。

PC 切换须复核片库、文件或分 P、当前会话、覆盖区间和最新进度。副轨偏差超过 750 ms 时重新寻址，失败则回退。只在用户确认从头观看时归零。已有端侧画面时，PC 就绪不改变顶栏关闭动作，可在格式弹窗主动切换。画面状态以已呈现轨道为准，预热或等待中的目标单独提示。

### 契约 F：两端统一术语表

| 统一名称 | 替换旧混用词 |
|---|---|
| 电脑片库 | AVM 服务、本地 |
| PC 3D 转换 | 3D 服务、PC RTX |
| 端侧实时 3D | 本机 AI 3D、Depth Anything V2 |
| 固定缓存 | 固定、驻留（仅 PC 桌面可写） |
| 自动回收 | 未固定、轮转 |
| 完整转换 / 仅预热 / 优先转换 | 整缓 / 部分缓存 / Focus |
| 连接设置 / 账号同步 | 服务地址 / 保存连接 / 凭据下发 |

---

## 六、已实测定量性能基线（优化前后必须同场景复测对照）

| 项目 | 重构前实测/模拟基线 | 目标验收方式 |
|---|---|---|
| RTX 5090 D v2 热态转码（1080p60 10s） | 85–86 FPS（预热 ~32s、首分片 ~2s、预缓冲 ~3.3s、显存 2.97 GiB） | 确保不回退 |
| 桌面单轮扫盘（16 任务/4 活跃/250 文件） | 5,000 次 `stat`（其中 1,000 次持全局锁） | 降至 O(1) 内存快照读 |
| APK 全量任务刷新扫盘（同场景） | 4,000 次 `stat` + 单任务等待 250 次 | 降至 0 次请求期扫盘 |
| 重复 Focus 写盘（16 任务场景） | 32 次 JSON 写 + 32 次文件替换 | 重复焦点 0 次，换焦点 ≤ 2 次 |
| AVM 详情到单文件起播 SQL | 合成测试 39 条 SQL（仅 11 条不同） | 在保证功能完全等价前提下压至 ≤ 12 条且无重复详情查 |
| 相似推荐冷缓存封面加载 | 18 张 422ms / 1.74MB vs 6 张 141ms / 0.58MB | 仅加载可见区 + 预取下一行 |
| 桌面 180 条任务单帧重绘分配 | 418.8 KiB/帧（活跃 30Hz 约 12.3 MiB/s；空闲 18Hz 波形） | 虚拟化后 O(可见行数)，纯空闲 0Hz |
| APK 进度环稳态材质写入 | 模拟 90 帧 315 次重复写入 | 稳态 0 次写入 |
| APK 共享画布（3072×2304 + 4×MSAA 请求） | 静止时每帧重绘（输出纹理 27 MiB + MSAA 理论 108 MiB） | 静止时 0 重绘（排除真实内容变化、视频进度与必要动效）；Quest 3 实机测帧耗时对比 |
| APK 任务列表（120 条 @ 90Hz） | 120 行实例化 + 独立 Material + 每秒 10,800 次状态检查 | 虚拟化池，屏外 0 行 / 0 检查 |

---

## 七、3D 专项完整验收矩阵（Wave 2B 必须逐条登记通过/失败/待验）

逐项结果见 [Wave 2 真机验收记录](./WAVE-2-PLAYBACK-3D-AND-STABILITY.md#2026-12-12-wave-2-验收)。

| 编号 | 前置状态 | 操作 | 预期结果 | 门禁级别 |
|---|---|---|---|---|
| **3D-01** | 平面 2D，PC 离线 | 点顶栏 3D | 开启端侧实时 3D，`3d_enabled=1` | Tier 2/3 |
| **3D-02** | 平面 2D，PC 在线且支持转换 | 点顶栏 3D | 写 1，提交转换，等待时用端侧 2.5D | Tier 2 |
| **3D-03** | 平面 2D，PC 在线但片源不支持 PC 转换 | 点顶栏 3D | 回退开启端侧 3D 并提示原因 | Tier 2 |
| **3D-04** | 平面 2D，PC 正在转换中 | 打开「格式」弹窗点端侧 3D | 允许开启端侧 3D 边等边看 | Tier 2 |
| **3D-05** | 端侧 3D 已开启 | 点顶栏 3D | 关闭回到 2D，`3d_enabled=0` | Tier 2/3 |
| **3D-06** | 端侧 3D 已开启，PC 刚刚转换就绪 | 点顶栏 3D | **仍关闭回到 2D**（绝不跳去 PC 3D）；后台缓存保留 | Tier 2/3 |
| **3D-07** | 端侧 3D 刚关闭，当前已有完整 PC 缓存 | 观察顶栏 3D | 短暂防误触保护，不立即闪绿灯诱发二次误触；PC 成品走提示条/格式弹窗 | Tier 2 |
| **3D-08** | 端侧 3D 已开启且播放 5 分钟后 PC 就绪 | 点提示条/格式弹窗切 PC 3D | 核对当前会话与最新播放时间再切入，不跳回 5 分钟前旧位置 | Tier 2/3 |
| **3D-09** | PC 仅前段可用，未覆盖当前时间 | 请求 PC 3D | 询问是否从头播，取消保留进度，确认才归零 | Tier 2 |
| **3D-10** | PC 3D 播放中 | 点顶栏 3D | 平滑返回原始 2D，`3d_enabled=0` | Tier 2/3 |
| **3D-11** | 端侧 3D 预热中 | 点顶栏 3D | 立即取消预热保持 2D，`3d_enabled=0`，后续不再自动拉起 | Tier 1+2 |
| **3D-12** | 刚关闭 3D，存在迟到的异步副轨/预热回调 | 等待回调到达 | 丢弃过期回调，不会自动重新打开 3D | Tier 1+2 |
| **3D-13** | `3d_enabled=1`（端侧或 PC 3D 打开态） | 连续切普通平面影片 | 新片稳定后自动以 3D 承接（有完整 PC 缓存进 PC 3D，否则进端侧 3D） | Tier 2/3 |
| **3D-14** | `3d_enabled=1` | 切换 B 站分 P / 本地分段 | 保持 3D 打开，源与缓存对应当前分 P/分段 | Tier 2 |
| **3D-15** | `3d_enabled=1` | 暂停/恢复、网络重连、解码器重建 | 状态稳定延续，不乱闪切 | Tier 2 |
| **3D-16** | `3d_enabled=1` | 退出播放回片库再进新片 / 重启 APK | 自动恢复 3D 开启状态 | Tier 2 |
| **3D-17** | `3d_enabled=1` | **进入 VR180 / VR360 视频（含平面预览态）** | **完全旁路！绝不启用端侧 3D，保持 VR180/360 原生投影与立体格式，且不清空 `3d_enabled`** | Tier 2/3 |
| **3D-18** | 从 VR180/360 或原生 3D 离开 | 切回普通平面 2D 视频 | 正常恢复平面 3D 自动开启 | Tier 2 |
| **3D-19** | `3d_enabled=1` | 点「先看 2D」，切分 P 或分段，再换片 | 同片保持 2D，新片按自身格式和偏好起播 | Tier 1+2 |
| **3D-20** | `3d_enabled=1` | 快速连续划过 5 个平面视频 | 防抖生效，无串帧、无过期深度请求、不过度重复创建引擎 | Tier 2/3 |
| **3D-21** | `3d_enabled=1` | 模拟端侧深度初始化失败 | 明确提示并回退 2D，本次播放不循环重试 | Tier 1+2 |
| **3D-22** | 全程执行上述 3D-01～3D-21 | 检查 PC Spatial 任务队列 | **零未授权自动提交的 PC 3D 转换任务** | Tier 1+2 |
| **3D-23** | `3d_enabled=0` | 切到有 PC 缓存的普通片，再切原生 SBS / OU | 普通片播 2D，原生片双眼立体，2.5D 按钮置灰且不改变偏好 | Tier 1+2 |
| **3D-24** | 点击开启后等待 PC 转换 | 切到下一部普通片 | 开启偏好保持，端侧可用时自动恢复 | Tier 1+2 |
| **3D-25** | `3d_enabled=1`，端侧 3D 正常播放中 | 切换视频清晰度或网络重连触发解码器重建 | 新解码器实例（`decoder_generation+1`）自动重新恢复端侧 3D，不退回 2D 也不死循环 | Tier 2 |

---

## 八、已明确拒收的 18 条禁区（执行时不得踩回老坑）

1. 不将 AVM P0 误删局限为某次 X→E 迁移（真实库 237 候选分布 E:130/F:94/D:11/Y:2，555 匹配对，所有 `quick_hash=0` 均高危）。
2. 不只修 `cleanQuality()` 留着 `keepFile()` 隐式删文件（所有物理删除入口一律强制显式目标 ID 清单）。
3. 不将 `avm-server` 误判为默认掉盘当场清库（默认有 30 天宽限期），但所有不完整扫描仍须禁止标缺失。
4. **绝不**在 `ConversionClick()` 里把 `SecondaryReady` 放到 `IsOnDevice3DActive` 前面（必须保住端侧纯关闭）。
5. **绝不**将平面全局 3D 开关带入 VR180 / VR360 全景视频（含其平面预览态）。
6. 不因关闭端侧 3D 自动取消电脑后台 PC 转换任务或删缓存。
7. 不允许全局 3D 驻留触发普通换片自动提交 PC 转换任务。
8. 不误以为 `ForceAbortOnDevice3D()` 保留了底层深度引擎（`NativeDepthPipeline.java:1822` 会 `nativeDestroy`），阶段 1 必须做可调防抖，阶段 2 再专项评估引擎复用。
9. 不在 APK 保留任何 `retain` 写入或收藏自动固定逻辑（固定缓存写权限 PC 桌面独占）。
10. 不把 120 行×90Hz 的 10,800 次 `LateUpdate` 检查误写成 10,800 次 Shader 写入（`CatalogWidgets.cs:291` 有短路），但仍需虚拟化。
11. 不把桌面 30Hz 刷新说成纯空闲发生（纯空闲是 18Hz 装饰波形）。
12. 不在真机实测前把 `SharedOVROverlayCanvas` 4× MSAA 武断定为唯一第一瓶颈，以 Quest 3 改前/改后实测为准。
13. 不把原生 B 站 CID 字幕和 Spatial PC AI 转录混为一谈（仅后者存在分 P 旧 URI 缺陷）。
14. 不把所有 B 站切分 P 3D 转换都判错（重点修 P2+ 切回 P1 的 `CurrentPartPage > 1` 漏判及旧缓存清理）。
15. 不在无中端卡实测前假设所有 Tier 2 卡降 30fps 后必能跑 `mlbw_l2s`。
16. 不删掉长片预热 8 秒策略（补齐桌面「仅预热 / 完整转换 / 优先转换」选项与状态显示）。
17. 不把 HLS 断点续转和桌面一级导航大改塞进 Wave 1–3（列为稳定后的独立专项）。
18. **绝不**从 `avm-server` 同步旧前端，**绝不**在正式切换前把新仓直接指向正在运行的旧自用 `library.db` 执行写操作。
