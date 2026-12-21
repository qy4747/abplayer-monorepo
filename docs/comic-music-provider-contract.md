# 漫听空间（Comic + Music）扩展协议契约（`tvcore-1` · 冻结版 v1.0）

> 本文档为 **A 线（ABPlayer 主包独立漫听 Unity 场景 + 本地漫画/音乐）** 与 **B 线（外部媒体源 Provider 插件/网关）** 并行开发的唯一冻结接口契约（Single Source of Truth）。
> 现有视频/短剧/鉴权/Bound Service 基础规范见 [external-source-provider.md](./external-source-provider.md)。

---

## 一、兼容与隔离原则（铁律）

1. **沿用方言 `dialect: "tvcore-1"`**：不升级破坏性协议版本号，所有新增路由与字段均为**纯增量、向后兼容**。
2. **旧版客户端零破坏（基于 `ExternalSourceRules.IsVideoMode`）**：
   - 漫画与音乐 Mode **必须**声明 `group: "read_listen"`。
   - `capabilities` 中声明 `"comic"` 或 `"music"`，且**不得**混入 `"home"` / `"catalog"` / `"short_drama"`（否则旧版客户端会将其误放入视频片库）。
   - 现有 `ExternalSourceRules.IsVideoMode(group, capabilities)` 会自动忽略 `group == "read_listen"`；新版 A 线在此基础上新增：
     - `IsComicMode(group, capabilities)` → `capabilities` 包含 `"comic"`（不区分大小写）
     - `IsMusicMode(group, capabilities)` → `capabilities` 包含 `"music"`（不区分大小写）
     - `IsLoungeMode(group, capabilities)` → `IsComicMode || IsMusicMode`
3. **Mode 聚合约束（防 Tab 爆炸）**：
   - 外部源按媒体形态聚合为有限顶层 Mode（例如 `idj_video`、`idj_shortdrama`、`idj_comic`、`idj_music`），不同具体站点/插件作为该 Mode 下的 `channels` 或 `filters` 切换，**不在顶栏为每个子插件铺开独立 Mode**。
   - 若某类型下当前无已启用的可用源，Provider 可省略该 Mode 或返回 `ready: false`。
4. **凭据与 URL 解析（沿用 `ExternalSourceRules`）**：
   - `/api/...` 相对路径基于 `origin` 解析；`/m/...`、`/s/...` 等媒体代理相对路径优先基于 `mediaOrigin` 解析（未提供则回退 `origin`）。
   - `Authorization: Bearer <token>` / 会话 Cookie 仅发送至 `HasAllowedAuthOrigin(origin, mediaOrigin, authMode, targetUrl)` 放行的精确同源地址，**严禁**携带至外域或跨源重定向目标。
5. **图片标准输出铁律（主包零解密）**：
   - 所有封面图与漫画页图片，无论上游是 WebP/AVIF、分片打乱（如 `stripes`）还是加密图（如 `aes` / `xor`），均由 Provider 本地代理完成防盗链转发、解码还原与格式转码。
   - 当客户端请求附带 `Accept: image/jpeg, image/png` 时，Provider **必须返回 Unity `Texture2D.LoadImage` 可直接解码的标准 JPEG 或 PNG**。主包 A 线不实现任何站点图片解密算法。

---

## 二、健康检查与统一错误信封

### 1. `GET /api/v1/health`

```json
{
  "ok": true,
  "version": "tvcore-1",
  "extensions": ["comic-1", "music-1"]
}
```

- `extensions` 为可选数组；旧客户端忽略，新客户端可据此检测扩展支持，但 Mode 路由仍以 `/api/v1/modes` 中的 `capabilities` 为准。

### 2. 统一错误信封（非 2xx 响应）

与 `tvcore-1` 既有规范一致：

```json
{
  "code": "need_login",
  "message": "该源需要登录后访问",
  "action": "login"
}
```

| `code` | 典型 HTTP 状态 | `action` | 客户端建议处理 |
|---|---:|---|---|
| `bad_request` | 400 | `none` | 提示参数错误 |
| `unauthorized` | 401 | `none` | 触发端点刷新 / 重登 |
| `need_login` | 401 | `login` | 引导进入插件登录/设置页 |
| `not_found` | 404 | `none` | 提示条目或章节不存在 |
| `unsupported` | 501 | `none` | 静默降级或隐藏该子能力 |
| `cf_required` | 503 | `none` | 提示该站点需要 Cloudflare 验证，当前暂不支持 |
| `need_proxy` | 502 | `proxy` | 提示需要代理或更换源镜像 |
| `rate_limit` | 429 | `retry` | 提示频率受限，稍后重试 |
| `timeout` | 504 | `retry` | 提示超时并允许重试 |
| `upstream` | 502 | `retry` | 展示上游原因并允许重试 |

---

## 三、`ModeInfo` 与 `MediaCard` 增量字段

### 1. `GET /api/v1/modes` 中的漫画/音乐 Mode 示例

```json
{
  "modes": [
    {
      "id": "idj_video",
      "name": "影视",
      "label": "i短剧 · 影视",
      "group": "video",
      "accentColor": "#3B82F6",
      "isVertical": false,
      "ready": true,
      "signedIn": false,
      "needsLogin": false,
      "capabilities": ["home", "catalog", "search"]
    },
    {
      "id": "idj_shortdrama",
      "name": "短剧",
      "label": "i短剧 · 短剧",
      "group": "short_drama",
      "accentColor": "#F97316",
      "isVertical": true,
      "ready": true,
      "signedIn": false,
      "needsLogin": false,
      "capabilities": ["home", "catalog", "short_drama", "search"]
    },
    {
      "id": "idj_comic",
      "name": "漫画",
      "label": "i短剧 · 漫画",
      "group": "read_listen",
      "accentColor": "#EC4899",
      "isVertical": true,
      "ready": true,
      "signedIn": false,
      "needsLogin": false,
      "capabilities": ["comic", "search"]
    },
    {
      "id": "idj_music",
      "name": "音乐",
      "label": "i短剧 · 音乐",
      "group": "read_listen",
      "accentColor": "#10B981",
      "isVertical": false,
      "ready": true,
      "signedIn": false,
      "needsLogin": false,
      "capabilities": ["music", "search"]
    }
  ]
}
```

### 2. `MediaCard` 新增可选字段（均 `omitempty`）

在既有 `MediaCard`（`source`, `id`, `title`, `subtitle`, `author`, `authorId`, `cover`, `aspect`, `badge`, `score`, `durationSec`, `progressSec`, `episode`, `totalEpisodes`, `isLive`, `isVertical`, `extra`）基础上增补：

| 字段 | 类型 | 说明 |
|---|---|---|
| `mediaKind` | `string` | `"video"` \| `"shortdrama"` \| `"comic"` \| `"track"` \| `"playlist"` \| `"album"` \| `"artist"`。缺省按 Mode 推断。 |
| `album` | `string` | 音乐单曲所属专辑名。 |
| `entitlement` | `string` | `"full"` \| `"preview"`（可选，提示完整曲目或试听片段）。 |

**卡片点击路由规则（A/B 线必须严格一致）**：
- **`comic` Mode**：点击任意卡片 → 调 `GET /api/v1/modes/{mode}/detail?id=...&extra=...` 展示详情与章节列表（或从本地/云端断点继续阅读）。
- **`music` Mode**：
  - `mediaKind` 为 `"playlist"` 或 `"album"`（或 `mediaKind` 为空且 `totalEpisodes > 1`）→ 调 `GET /api/v1/modes/{mode}/detail` 读取曲目列表（`routes[0].episodes[]`）。
  - `mediaKind == "track"`（或 `mediaKind` 为空且 `totalEpisodes <= 1`）→ 直接调 `POST /api/v1/play` 播放该曲目，客户端可将当前列表的其余 `"track"` 卡片自动排入播放队列。

---

## 四、漫画扩展协议（`comic-1`）

### 1. 发现、筛选、搜索、详情（复用既有端点）

- `GET /api/v1/modes/{mode}/channels`：返回频道（如「推荐」「分类」或按具体漫画插件拆分的频道标签）。
- `GET /api/v1/modes/{mode}/feed?channel=&cursor=&filter=`：支持返回 `filters`（如插件切换 `source=<pluginId>`、分类、排序等）与标准 `items`/`shelves`、`hasMore`/`nextCursor`。
- `GET /api/v1/search?q=&mode={mode}&cursor=`：返回标准 `sections`。
- `GET /api/v1/modes/{mode}/detail?id=&extra=`：
  - 返回既有 `Detail` 结构；`routes[]` 表示版本/分源（默认 1 条），每条 `route.episodes[]` 为**严格从旧到新排列**的章节列表：
    - `episode.index`：0-based 章节序号；
    - `episode.id`：不透明 `chapterId`（原样回传给 `/pages`）；
    - `episode.title`：章节标题；
    - `episode.extra`：可选透传对象（请求 `/pages` 时优先带此字段）。
  - `Detail` 可选增补字段：
    - `resumePageIndex` (`int`, 0-based)：上次阅读页码（配合既有 `resumeEpisodeIndex`）。
    - `readingMode` (`string`)：`"webtoon"` \| `"page"` \| `"auto"`。
    - `readingDirection` (`string`)：`"ttb"` \| `"rtl"` \| `"ltr"`。

### 2. 新增：`GET /api/v1/modes/{mode}/pages`

拉取某一章节的全部图片列表。

**Query 参数**：

| 参数 | 必填 | 说明 |
|---|---|---|
| `id` | ✓ | 漫画作品 ID（`detail.card.id`） |
| `chapterId` | ✓ | 章节 ID（`episode.id`） |
| `chapterIndex` | 可选 | 0-based 章节序号 |
| `routeId` | 可选 | 线路 ID |
| `extra` | 可选 | URL 编码的 JSON 字符串（优先取 `episode.extra`，否则取 `card.extra`） |

**响应 JSON**：

```json
{
  "modeId": "idj_comic",
  "itemId": "baozimh::12345",
  "chapterId": "0_1",
  "chapterIndex": 0,
  "title": "第 1 话",
  "totalChapters": 48,
  "prevChapterId": "",
  "nextChapterId": "0_2",
  "readingMode": "webtoon",
  "readingDirection": "ttb",
  "headers": {},
  "pages": [
    {
      "index": 0,
      "url": "/m/img?t=eyJ...",
      "width": 800,
      "height": 2200,
      "mimeType": "image/jpeg"
    },
    {
      "index": 1,
      "url": "/m/img?t=eyJ...",
      "width": 800,
      "height": 2400,
      "mimeType": "image/jpeg"
    }
  ]
}
```

**字段约束**：
- `pages` 按阅读顺序从 `0` 递增；空列表不得静默成功，应返回 `404 not_found` 或 `502 upstream`。
- `url` 遵循 `ResolveMediaUrl(origin, mediaOrigin, raw)` 规则；需要 Referer/Cookie/图片解密（`stripes`/`aes`/`xor`）或 WebP 转码的图片，Provider **必须**生成本地代理相对路径（如 `/m/img?t=...`）。
- `width` / `height` 未知时填 `0`；客户端加载实际纹理后动态更新画幅比例。
- **超长条漫保护**：单张图片高度若超过 `4096px`，Provider 代理层可自动在安全行边界切分为多张连续图片或在解码后限制最大边 `<= 4096px`；客户端亦需防超限纹理。
- `readingMode == "auto"` 时，客户端按首批已加载图片的中位高宽比 `height / width >= 2.2` 判定为 `"webtoon"`，否则为 `"page"`。

### 3. 新增（可选）：`POST /api/v1/modes/{mode}/comic/progress`

```json
{
  "id": "baozimh::12345",
  "chapterId": "0_1",
  "chapterIndex": 0,
  "pageIndex": 5,
  "scrollRatio": 0.42,
  "finished": false
}
```

- 响应：`200 {"ok": true}`。若 Provider 返回 `404` / `501`，客户端静默忽略，仅本地保存断点。

---

## 五、音乐扩展协议（`music-1`）

### 1. 榜单、歌单、搜歌、详情（复用既有端点）

- `GET /api/v1/modes/{mode}/channels`：返回如「推荐歌单」「官方榜单」「每日推荐」「私人 FM」等标签。
- `GET /api/v1/modes/{mode}/feed?channel=&cursor=&filter=`：支持 `filters` 切换具体音乐插件源（`source=<pluginId>`）；`items` 中的卡片按 `mediaKind` 区分 `"playlist"` / `"album"` / `"track"`。
- `GET /api/v1/search?q=&mode={mode}&cursor=`：返回 `"track"`（及可选 `"playlist"`）卡片列表。
- `GET /api/v1/modes/{mode}/detail?id=&extra=`：
  - 当卡片为 `"playlist"` 或 `"album"` 时，`routes[0].episodes[]` 为歌单/专辑内的全部曲目：
    - `episode.id`：曲目 ID；
    - `episode.title`：曲名；
    - `episode.durationSec`：曲长（秒）；
    - `episode.extra`：建议包含 `artist`、`album`、`cover`、`entitlement` 及插件回传所需的附加参数（调用 `/play` 时原样放进 `PlayRequest.extra`）。

### 2. 播放：`POST /api/v1/play`（扩展 `PlaySession`）

请求沿用标准 `PlayRequest`：
- 播放单曲卡片：`source = modeId`, `id = card.id`, `episodeIndex = 0`, `extra = card.extra`。
- 播放歌单内某曲：`source = modeId`, `id = playlistId`, `routeId = route.id`, `episodeIndex = ep.index`, `episodeId = ep.id`, `extra = ep.extra`。

`PlaySession` 在既有字段基础上增补以下可选字段（均 `omitempty`）：

```json
{
  "sessionId": "m-9f3a1c",
  "source": "idj_music",
  "id": "netease::186016",
  "title": "晴天",
  "subtitle": "叶惠美",
  "author": "周杰伦",
  "album": "叶惠美",
  "cover": "/m/img?t=eyJ...",
  "mediaKind": "audio",
  "audioOnly": true,
  "entitlement": "full",
  "streamUrl": "/m/media?t=eyJ...",
  "audioUrl": "/m/media?t=eyJ...",
  "streamType": "progressive",
  "headers": {},
  "durationSec": 269,
  "expiresAtMs": 1766215200000,
  "qualities": [
    { "id": "standard", "label": "标准", "active": false },
    { "id": "lossless", "label": "无损", "active": true }
  ],
  "lyrics": {
    "format": "lrc",
    "lrc": "[00:00.00]作词 : 周杰伦\n[00:28.90]故事的小黄花...",
    "tlyric": "",
    "romalrc": "",
    "url": "/api/v1/modes/idj_music/lyrics?id=netease%3A%3A186016"
  }
}
```

**强约束**：
1. 当 `audioOnly: true`（或 `mediaKind: "audio"`）时，Provider **必须同时将主音频流地址写入 `streamUrl` 与 `audioUrl`**，且 `streamType` 为 `"progressive"`（MP3/M4A/AAC/FLAC/OGG/WAV）或 `"hls"`。
2. 客户端看到 `audioOnly == true` 时，**直接走纯音频/空间音频播放管线**（不申请视频解码 Surface，不打断漫画画板渲染）。
3. `lyrics` 在 `/play` 中为可选内联返回；若为节省首播延迟未内联，可将 `lyrics.url` 指向下方 `/lyrics` 端点由客户端异步拉取。

### 3. 新增（可选）：`GET /api/v1/modes/{mode}/lyrics`

**Query 参数**：`id`（必填，曲目 ID）、`title`（可选）、`artist`（可选）、`extra`（可选 URL 编码 JSON）。

**响应 JSON**：

```json
{
  "format": "lrc",
  "lrc": "[00:28.90]故事的小黄花\n[00:32.45]从出生那年就飘着",
  "tlyric": "",
  "romalrc": "",
  "lines": [
    { "timeMs": 28900, "text": "故事的小黄花", "trans": "" },
    { "timeMs": 32450, "text": "从出生那年就飘着", "trans": "" }
  ]
}
```

- `format`: `"lrc"` \| `"plain"` \| `"none"`。无歌词时返回 `200 {"format": "none", "lrc": ""}`（不返回 404 报错）。
- `lines` 为可选预解析数组（客户端若收到非空 `lines` 可直接使用，否则按标准 `[mm:ss.xx]` / `[mm:ss.xxx]` 解析 `lrc` + `tlyric`）。

---

## 六、A 线（主包独立漫听场景 + 本地能力）交接边界

本节供 A 线实现对齐，不侵入 B 线：

### 1. 独立 Unity 场景与生命周期
- **常驻底座不销毁**：保持 `ABPlayer.unity` 的 XR Origin / 手柄与手势输入 / `ExternalProviderBridge` / `SpatialAudioBridge` / Media3 音频通道常驻；严禁使用 `LoadSceneMode.Single` 销毁重建。
- **叠加场景进出**：
  - 进入漫听空间：停止并释放当前视频 Surface → 挂起主影院面板根节点（`SetActive(false)`）→ 通过 `VirtualEnvironmentTransition` 展示趣味加载进度状态（场景异步加载 + 初始数据拉取进度）→ `SceneManager.LoadSceneAsync("ComicMusicLounge", LoadSceneMode.Additive)`。
  - 退出漫听空间：`UnloadSceneAsync("ComicMusicLounge")` + 销毁全部漫画 `Texture2D` 纹理池 + `Resources.UnloadUnusedAssets()`，恢复主面板。
- **音漫并存**：漫听场景内可无缝切换「边听歌边看漫 / 纯听歌 / 纯看漫」三种形态；切话、翻页、切换漫画源均不中断正在播放的背景音乐。

### 2. 漫画内存与可选 3D 约束
- **滑动窗口纹理池（强制）**：严禁一次性解码整话所有图片；仅保持当前阅读页前后窗口（建议 `[-2, +3]` 页）的 `Texture2D` 常驻，滑出窗口立即 `Destroy(tex)`；支持磁盘/字节级轻量缓存与并发下载限流（≤ 3 并发）。
- **可选单页 3D 立体**：复用现有 `OnDeviceDepthController` 竖屏 `192×320` 模型，单页仅后台推理 1 次并缓存极小深度纹理（~120 KB）；提供独立开关与低强度预设（默认关闭，推荐彩漫/图集与音乐专辑封面开启；超长条漫按视口比例切片推理，避免整条压缩失真）。

### 3. 主包内置本地漫听能力（纯中立，无插件也可用）
A 线内部定义统一中立领域接口（`ILoungeComicSource` / `ILoungeMusicSource`），同时挂载两套实现：
- **本地/PC/网盘源**：
  - **本地漫画**：支持 `.cbz` / `.zip`（C# `System.IO.Compression.ZipArchive` 按需单页解压，绝不整包解压落地）以及图片子目录（`.jpg`/`.jpeg`/`.png`/`.webp`），按自然数字序排列（`1, 2, ..., 10`）；同级目录多个 `.cbz`/子目录自动聚合为多章节。
  - **本地音乐**：支持 `.mp3` / `.flac` / `.m4a` / `.aac` / `.ogg` / `.wav`，自动读取同目录同名 `.lrc` 歌词及 `cover.jpg` / `folder.jpg` 封面，复用 Media3 + `SpatialAudioBridge`。
- **外部 `tvcore-1` 源**：由 `ExternalSourceClient` 消费本文档第四、五节接口。

---

## 七、A / B 线联调契约验收清单

任一方开发完成后，满足以下 8 项即可零改接口合流：

1. **旧版兼容**：`GET /api/v1/modes` 中漫画/音乐均带 `group: "read_listen"`，旧版 `IsVideoMode` 返回 `false`；新版 `IsComicMode` / `IsMusicMode` 准确识别。
2. **健康扩展**：`GET /api/v1/health` 返回 `version: "tvcore-1"` 且含 `extensions: ["comic-1", "music-1"]`。
3. **漫画主链路**：`channels` → `feed` → `detail`（章节旧→新）→ `GET /api/v1/modes/{mode}/pages` 返回标准顺序图片列表，所有代理图片在 `Accept: image/jpeg, image/png` 下均返回可解码 JPEG/PNG。
4. **加密/打乱图透明化**：`stripes` / `aes` / `xor` 漫画图经 Provider `/m/img` 返回后，客户端无需任何解密代码即可正常渲染清晰正序画面。
5. **音乐单曲与歌单分流**：`mediaKind: "playlist"` 卡片进 `detail` 取曲目表；`mediaKind: "track"` 卡片直接 `POST /api/v1/play`。
6. **纯音频播放与歌词**：`POST /api/v1/play` 返回 `audioOnly: true` 且 `streamUrl` 与 `audioUrl` 均非空；`lyrics` 内联或 `GET /api/v1/modes/{mode}/lyrics` 返回有效 LRC 或 `format: "none"`。
7. **凭据隔离**：客户端仅对同源 `origin` 与回环 `mediaOrigin` 附带 `Authorization: Bearer`，绝不发往外域 CDN。
8. **错误规范**：未登录、CF 拦截、源失效、无内容均按第二节错误信封返回明确 `code`/`message`/`action`，不返回 200 空壳掩盖故障。
