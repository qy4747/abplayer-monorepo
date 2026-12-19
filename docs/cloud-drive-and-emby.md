# 网盘与 Emby 媒体库接入方案（L3 规格 · 内审修订版）

本文档定义在 ABPlayer 分发版（`abplayer-monorepo`）头显端新增 **「网盘」** 与 **「Emby」** 两个左侧栏入口的整体方案、跨端契约、改动范围、安全与异常边界及分波次验收标准。

> **定位**：与 [external-source-provider.md](./external-source-provider.md)（第三方插件/信息流网关）互补。两项能力均为头显**独立直连、无需开机连接 PC** 的通用个人存储与媒体服务器能力；桌面端仅承担“便捷填写配置 + 配对同步下发”，不新增桌面浏览页。

---

## 一、目标与外部可见变化

| 维度 | 改动前 | 改动后 |
| --- | --- | --- |
| **头显左侧栏** | 6 项：B站、PC 文件夹、AVM 片匣、第三方源（有端点时显示）、任务、设置 | 新增 **「网盘」** 与 **「Emby」** 2 项（位于 `AVM 片匣` 之后、`第三方源` 之前）。**默认开启**；未配置连接时点击进入空态引导页，可直接添加/扫码或通过桌面端同步。 |
| **头显设置页** | 7 个按钮排在 `y = -8f` 单行（已占满 `1727 px` 宽度），含 `显示 AVM 片匣：开/关` | 单独新增一行 **「侧栏显示」**（将 `显示 AVM 片匣`、`显示网盘`、`显示 Emby` 三个开关归入同行），整体下移 `serviceSummary`、`status`、`divider` 与空间音频区块（利用底部 `104 px` 余量，必要时微收音频行距）。开关立即生效；若当前正停留在被关闭的侧栏，自动回落至 `PC 文件夹`（已配对时）或 `B站`。具体连接增删/登录表单放在各自侧栏的「管理」弹窗。 |
| **网盘侧栏** | 仅能看已配对的 PC 文件夹（需开电脑） | 脱离 PC 直接浏览 **WebDAV**、**OpenList / AList**、**115（官方开放平台 OAuth2 PKCE 扫码）**；支持多账号/多挂载点切换、目录面包屑、上一级/根目录、分页与搜索（协议支持时）、本地最近播放记录。点击视频直接起播；**全程严格只读**（不提供上传、删除、改名）。 |
| **Emby 侧栏** | 不支持 | 脱离 PC 直连 **Emby**（顺带兼容 **Jellyfin** 基础接口）；支持多服务器切换、顶部媒体库分类（继续观看 / 最近添加 / 各电影与剧集库）、搜索、海报墙网格（区分 `2:3` 竖版海报与横版继续观看）、**独立 Emby 详情抽屉**（简介、季/集切换、多版本选择、外挂字幕、强制兼容转码开关）、`DirectPlay` / 302 直链（如 `emby2alist`）优先与 Emby 服务端转码兜底，以及完整播放会话与进度回传。 |
| **播放与 3D** | 依赖 `PlaybackSourceDescriptor` + Media3 1.8.1 | 复用同一播放管线：支持双轨/外挂字幕、VR180/360 原生投影、环境染光、虚拟影厅、空间音频与**端侧实时 3D（ZipDepth）**。**一期关闭 PC 3D 转换与 PC AI 远程语音转写**（不向 `services/spatial` 提交网盘或 Emby 链接）。 |
| **桌面端** | 仅管理 AVM / Spatial / B站 / 单个第三方源 | 顶部导航不变。在桌面端 **设置** 增加「网盘连接」「Emby 服务器」配置区（支持增删、连通性测试、默认显隐开关），在同步选择弹窗勾选后随现有 v2 配对协议一键下发至头显；桌面端凭据走 DPAPI 加密，明文不落入 `settings.json`。 |

---

## 二、协议与架构取舍

### 1. 网盘一期驱动选择：WebDAV + OpenList/AList + 115（官方开放平台）

- **WebDAV**：覆盖群晖、威联通、飞牛 fnOS、极空间、CloudDrive2、Rclone、Nextcloud 与 OpenList/AList 暴露的 WebDAV，通用性最高。支持 `basic` 与 `none`（受信任内网匿名），允许 URL 含子路径（如 `https://nas.example.com/dav/media`）。
- **OpenList / AList 原生 API**：单个客户端即可间接覆盖 115、夸克、阿里云盘、百度网盘、123、PikPak、OneDrive 等主流网盘，且能拿到签名直链（`sign` / `raw_url`）、自定义 `header` 与服务端分页，体验优于纯 WebDAV 代理。
- **115 官方开放平台（OAuth2 + PKCE 设备码扫码）**：
  - *为何不选非官方网页/TV Cookie 逆向*：非官方 `downurl` 依赖易变的私有加密算法且风控严格（易触发滑块、踢登或封 IP），且与主仓开源中立约束（[external-source-provider.md](./external-source-provider.md)）冲突。
  - *接入方式*：采用标准 PKCE 设备码流（无 `client_secret`，适合开源客户端）。调用 `authDeviceCode` 获取二维码内容，复用头显端 [BilibiliLoginCode.cs](../quest-apk/Assets/ABPlayer/Scripts/BilibiliLoginCode.cs) 本地渲染二维码，手机 115 App 扫码确认后用 `code_verifier` 换取 `access_token` / `refresh_token`。
  - *二维码长度上限*：`BilibiliLoginCode.Render` 固定为 QR Version 9-L（**最大 230 字节 UTF-8**，超出返回 `null`）。若 `Render` 返回 `null`，给出明确错误提示（不崩溃），并在 Wave B 预留按需升级更高 QR 版本或扩容渲染器的扩展口。
  - *`client_id` 策略与构建注入*：支持构建期注入默认 `client_id`（不入库密钥），并在高级选项允许用户自填自有 `client_id`。注入机制：[scripts/build_apk.ps1](../scripts/build_apk.ps1) 显式透传可选环境变量 `ABPLAYER_115_CLIENT_ID`；Unity 构建钩子将其写入临时资源文件（如 `Assets/Resources/CloudDrive115ClientId.txt` 及 `.meta`），并在 `finally` 中移入回收站清理，**绝不修改 `ProjectSettings.asset` 的 `scriptingDefineSymbols`**（满足 `-Release` 门禁校验）。因 [scripts/verify_all.py](../scripts/verify_all.py) 会主动剥离所有 `ABPLAYER_*` 变量，基线构建自然覆盖“空 `client_id`”优雅降级路径。若未配置 `client_id`，点击 115 扫码时清晰提示，并引导通过 **OpenList/AList** 或 **CloudDrive2 WebDAV** 挂载 115，**不阻塞发版**。
  - *Token 刷新所有权（防互相踢登）*：115 的 `refresh_token` 可能在刷新时轮换失效。**约定头显端为唯一刷新方**：桌面端仅负责配置/下发 `client_id`（若后续支持桌面扫码，一次性下发后桌面端立即清除本地 `refresh_token` 且绝不后台自动刷新）。
- **SMB / CIFS（一期不做）**：用户已通过 NAS 虚拟磁盘走 AVM 推流；且头显端无内置 SMB 客户端，引入 `smbj` + 自定义 Media3 `DataSource` 会增加包体与许可证审核成本，留待二期按需评估。
- **不走 `tvcore-1` 插件与 PC 代理**：`tvcore-1` 面向信息流而非目录树/Emby 转码协商；PC 代理强依赖开电脑并让外网流量多绕一跳 PC。若未来确实需要 115 非官方或其他私有国产网盘直连，可作为独立 Bound Service 插件 APK 放在仓外维护。

### 2. Emby / Jellyfin 兼容策略

- **鉴权头统一**：请求使用 `Authorization: MediaBrowser Client="ABPlayer", Device="<model>", DeviceId="<stable_uuid>", Version="<app_version>", Token="<token>"`，并按需兼容 `X-Emby-Token`（支持 `password` 用户名密码登录换 Token 与 `api_key` 直连两种方式）。
- **接口子集**：仅依赖 Emby 与 Jellyfin 高度一致的 REST 路径（`System/Info/Public`、`Users/AuthenticateByName`、`Users/{userId}/Views`、`Users/{userId}/Items`、`Users/{userId}/Items/Resume`、`Users/{userId}/Items/Latest`、`Shows/{id}/Seasons`、`Shows/{id}/Episodes`、`Items/{id}/PlaybackInfo`、`Sessions/Playing` / `Progress` / `Stopped`）。服务器地址支持反代子路径（如 `https://media.example.com/emby`）。
- **播放与转码协商**：
  1. 优先尝试 `DirectPlay` / `DirectStream`（确保 `emby2alist` 等 302 跳转直链走原画直连，不打爆 NAS CPU）。
  2. 现有 [DecodeCapabilities.java](../quest-apk/Assets/Plugins/Android/DecodeCapabilities.java) 仅探测硬件视频解码器，**无法探测音频**。需在其上新增 `supportsAudio(String mime)`（不要求硬件加速，检查 `getAudioCapabilities()`；`proguard-user.txt` 已保留其 `public` 方法），结合 Media3 1.8.1 无 FFmpeg 音频软解现状构造 `DeviceProfile`，将不支持的音频（如 DTS / TrueHD / 未支持 AC3-EAC3）交给 Emby 触发音频重封装或 HLS 转码；并在 Emby 详情抽屉提供「强制兼容转码」开关，避免 `emby2alist` 在 302 场景下被误强制转码。
  3. 仅保证 Emby 为一等验收目标；Jellyfin 在同一套接口下做基础连通与播放兼容，不承诺 Jellyfin 专有插件/扩展接口。

---

## 三、跨端契约与安全设计（保持 `protocol_version = 2` 兼容）

不修改 [contracts/schema_version.json](../contracts/schema_version.json) 的 `protocol_version`（仍为 `2`）。所有新增字段均为可选 `omitempty`（Go 端切片为空时不输出，避免触发旧/新端多余 `requested`）。

### 1. 存储与加密隔离（防瞬态故障误清空）

| 端 | 非敏感元数据 | 敏感凭据 |
| --- | --- | --- |
| **头显端** | `PlayerPrefs`：`ABPlayer.CloudDrives.v1`、`ABPlayer.EmbyServers.v1`（条目 `id`、名称、类型、Base URL、用户名、可选 `user_id`、`client_id`、排序与最近选择）、`cloud_drive_enabled` / `emby_enabled`（未设置即默认 `true`） | 复用 `com.abplayer.xr.BiliAccountBridge`（[BiliAccountBridge.java](../quest-apk/Assets/Plugins/Android/BiliAccountBridge.java)，注意 JNI 包名仍为 `.xr`）的 `saveSecret` / `loadSecretWithStatus`（Android Keystore AES-256-GCM + 写入后解密回环校验），新增两对槽位：<br>• `cloud_drives_enc`（别名 `com.abplayer.vr.cloud.drives.v1`）<br>• `emby_servers_enc`（别名 `com.abplayer.vr.emby.servers.v1`）<br>**必须仿照 `loadCookieJarStatusJson` 暴露 `loadCloudDriveCredentialsStatusJson` / `loadEmbyCredentialsStatusJson`（返回 `{"status","json"}`）**，严禁把 Android 14 `keystore2` 的 `transient_error` 折叠为 `""`；处于 `transient_error` 时**锁定整槽写回**（仅允许重试解密或用户显式重置），避免保存 1 条时覆盖清空其余最多 15 条凭据。每条凭据按 `id` 索引并**绑定 `base_url` + `kind` + `auth_mode`**，地址/类型/模式变更时拒绝复用旧凭据。 |
| **桌面端** | `config/settings.json`（[config.go](../desktop/internal/config/config.go)）：`cloud_drive_enabled`、`emby_enabled`（`*bool` 解码，缺省为 `true`）、`push_cloud_drives`、`push_emby_servers`、`cloud_drives`、`emby_servers`（均不含密码/Token） | 复用 [crypto/dpapi_windows.go](../desktop/internal/crypto/dpapi_windows.go) 原子写盘模式，新增 `config/cloud_drives.dpapi` 与 `config/emby_servers.dpapi`。**必须加 `sync.Mutex` 互斥保护**（对比 `config.go` `saveMu`）；遇到非 `os.ErrNotExist` 的读取错误时**禁止覆写整份文件**。Emby 密码登录在桌面端测试/保存时**先换取 `AccessToken` + `UserId` 并仅持久化 Token**，不落盘明文密码。 |

### 2. 允许的 `(kind, auth_mode)` 组合

| 侧栏 | `kind` | 允许的 `auth_mode` | 说明 |
| --- | --- | --- | --- |
| 网盘 | `webdav` | `basic` \| `none` | `none` 仅限受信任内网 |
| 网盘 | `openlist` | `password` \| `token` \| `none` | 兼容 OpenList / AList |
| 网盘 | `115_open` | `pkce` | 仅在头显端扫码与刷新 Token |
| 媒体库 | `emby` \| `jellyfin` | `api_key` \| `password` \| `token` | `password` 仅用于临时登录换 `token`；同步/落盘后优先以 `token` + `user_id` 存续 |

### 3. 配对载荷扩展（`ConfigPayload` & `AckResult`）

在 [pairing.go](../desktop/internal/syncpush/pairing.go) 与 [DesktopPairing.cs](../quest-apk/Assets/ABPlayer/Scripts/DesktopPairing.cs) 新增可选字段：

```json
{
  "cloud_drive_enabled": true,
  "emby_enabled": true,
  "cloud_drives": [
    {
      "id": "uuid-v4",
      "kind": "webdav | openlist | 115_open",
      "name": "家庭 NAS",
      "base_url": "https://nas.example.com/dav",
      "username": "alice",
      "client_id": "",
      "auth_mode": "basic | none | password | token | pkce",
      "secret": "仅在有值时携带",
      "root_path": "/"
    }
  ],
  "emby_servers": [
    {
      "id": "uuid-v4",
      "kind": "emby | jellyfin",
      "name": "客厅 Emby",
      "base_url": "https://media.example.com/emby",
      "auth_mode": "api_key | token",
      "username": "alice",
      "user_id": "",
      "secret": "API Key 或 AccessToken"
    }
  ]
}
```

- **请求判定（支持仅同步开关）**：
  - `requestedCloudDrive = len(CloudDrives) > 0 || CloudDriveEnabled != nil`
  - `requestedEmby = len(EmbyServers) > 0 || EmbyEnabled != nil`
  - 放宽 `StartPairing` 与 `DesktopPairing.Parse` 的“至少一项非空”判定，允许**仅同步**网盘/Emby 条目或仅同步显隐开关（无需同时勾选 AVM/Spatial/B站）。
  - 布尔字段沿用 `DesktopPairing.cs` 现有规则（拒绝 `null`，空时由 Go `omitempty` 省略）；整包拒绝重复键（`DuplicatePropertyNameHandling.Error`）。
- **合并语义（默认 Upsert，不误删）**：
  - 按稳定 `id` 合并：同 `id` 更新元数据；`secret` 为空字符串且 `base_url`/`kind`/`auth_mode` 未变时，保留头显已保存凭据（**`115_open` 条目若桌面端 `secret` 为空，绝不清空头显已扫码的 Token**）；若 `base_url`/`kind`/`auth_mode` 变更，必须同步更新凭据或显式清空。
  - **不删除**头显端本地独有的连接（防止桌面端未录入头显直配的 115/Emby 时被误覆盖）。
  - 若 `emby_servers` 携带 `password`（兜底），头显在验证通过后仅持久化换得的 `AccessToken` 与 `UserId`，不保存明文密码。
- **容量、超时与确认弹窗上限**：
  - 单类最多 **16 条**；单条限制 `id <= 64`、`name <= 64`、`base_url <= 512`、`username/client_id/user_id <= 128`、`root_path <= 512`、`secret <= 4096`，禁止控制字符与 Unicode Format 字符。
  - **整包体积前置校验**：因 `DesktopPairing.cs` 限制 `body.Length > 65536`（且 `bilibili_cookie` 最高可占 `32768`），桌面端在 `StartPairing` 序列化 `ConfigPayload` 后**必须同时校验 UTF-8 字节数与 UTF-16 字符数均 `<= 65536`**，超限时直接阻断并提示精简同步项，绝不下发必被拒的超大包。
  - **探活策略与总超时预算**（桌面配对 TTL 为 `120s`，默认 `60s`）：
    - `webdav`：发单次 `OPTIONS`（或 `PROPFIND` Depth 0）校验可达与鉴权；
    - `openlist`：校验 `/api/public/settings` + 登录/令牌 `/api/me`；
    - `115_open`：仅下发 `client_id`（无 `secret`）时做格式校验，不阻断，提示“请在头显端网盘页扫码登录”；
    - `emby`/`jellyfin`：校验 `System/Info/Public` + 当前凭据（`/Users/{userId}` 或 `AuthenticateByName`）。
    - **有界并发**：头显端对网盘与 Emby 条目采用**并发度 4、单条总超时 5s、整批总预算 30s**；单条失败不影响其余成功条目落盘，但该类 `verified = false` 并在 `message` 汇总失败条目数与原因（确保 ACK 远小于 16 KB）。
  - **确认弹窗**：[PairingPrompt.cs](../quest-apk/Assets/ABPlayer/Scripts/PairingPrompt.cs) 明细区固定高 `136 px` 无滚动；`ConsentText` 在单类超过 3 条时自动折叠为“前 3 条名称与地址 + 等共 N 项”（或为 `PairingPrompt` 增加 `ScrollRect`）。非 `trustedUsb`（或非回环传输）且本次包含新增/变更条目时必须弹窗确认。
- **旧版 v2 APK 兼容**：
  - *仅同步网盘/Emby → 旧 v2 APK*：旧 `DesktopPairing.cs` 会因无旧项请求返回 `null`，`ExternalPlaybackBridge.cs` 直接中止且**不发送 `/ack`**。桌面端在 `s.Consumed() == true` 且本次**仅包含**网盘/Emby 时，将超时明确提示为“头显版本过旧，未识别网盘/Emby 同步，请升级头显 APK”（而非普通网络超时）。
  - *混合同步 → 旧 v2 APK*：旧 APK 会返回不含 `cloud_drive`/`emby` 字段的 `/ack`。`pairing.go` 校验时区分“合法 v2 回执但缺失新子项”，明确返回 `partial`/升级 APK 提示（而非笼统的“头显回执无效”）。
  - *未勾选新项 → 旧 v2 APK*：`ConfigPayload` 与旧版字节语义完全一致。
  - *Tier 4A 隔离*：在 `a.settings.Staging()`（`.tier4a`）下同步禁用网盘与 Emby 同步（与 B站/外部源一致）。

### 4. URL 校验、敏感头防泄露与封面/字幕边界

- **URL 归一化**（新建 `RemoteMediaRules.TryNormalizeBaseUrl`）：
  - 仅允许 `http://` 与 `https://`；允许端口与规范化后的子路径（移除末尾 `/`），拒绝 `UserInfo`（`@`）、反斜杠（`\`）、`..` 路径穿越段、控制字符、query 与 fragment。
- **敏感头补齐**：
  - 在 [ExternalLaunchParser.java](../quest-apk/Assets/Plugins/Android/ExternalLaunchParser.java)（`isSensitiveAuthHeader`）与 [PlaybackSourceDescriptor.cs](../quest-apk/Assets/ABPlayer/Scripts/PlaybackSourceDescriptor.cs)（`ExternalLaunchRequest.IsSensitiveAuthHeader`，`private static`）同步加入 **`X-Emby-Token`** 与 **`X-MediaBrowser-Token`**。
  - 配合 [PlayerAPI.java](../quest-apk/Assets/Plugins/Android/PlayerAPI.java) 的 OkHttp 网络拦截器（已核实默认 `followRedirects = true`、`followSslRedirects = true`），发生 302 跨源跳转（如 Emby/OpenList 跳 115 CDN 或 OSS）时逐跳剥离所有敏感头，同时保留安全媒体头（如 `User-Agent`，满足 115 直链 UA 校验）。
  - 所有带凭据的 `UnityWebRequest`（`EmbyClient`、`CloudDriveClient`、`CoverTextureCache`）**显式设置 `redirectLimit = 0`**，防止自动跨源重定向携带鉴权头。
- **同源反代路径隔离与 `CoverTextureCache`**：
  - 鉴权匹配必须按 **精确同源 + 规范化 `base_url` 路径前缀（含 `/` 边界，防止 `/emby` 误伤 `/emby2`）**，避免同一反代域名挂载 `/emby` 与 `/alist` 时串发 Token；若同前缀存在多账号，优先匹配当前活动服务器。
  - 扩展 [CoverTextureCache.cs](../quest-apk/Assets/ABPlayer/Scripts/CoverTextureCache.cs)：Emby 封面请求附加 `redirectLimit = 0` 与 `Accept: image/jpeg, image/png`（并在构造 Emby 图片 URL 时显式附带 `format=jpg&maxWidth=...`，规避 `UnityWebRequestTexture` 不支持 WebP）；同步扩展 `ClearForOrigin` 以检查活动 Emby/网盘前缀并补齐 `/` 边界。
- **115 直链与 `User-Agent`**：115 开放平台 `downurl` 必须在头显本机使用固定、统一的 `User-Agent` 发起，并将**同一 `User-Agent`** 写入 `PlaybackTrackSpec.Headers`。

---

## 四、改动范围与现成基建复用

### 1. 修改现有文件

- **头显端（Unity C# / Android Java / Editor / 构建脚本）**
  - [quest-apk/Assets/ABPlayer/Scripts/CatalogRail.cs](../quest-apk/Assets/ABPlayer/Scripts/CatalogRail.cs)：新增 `cloud_drive`（「网盘」）与 `emby`（「Emby」）两项，绑定新程序化图标与显隐开关；并在项数减少时同步缩回 `canvasRect` 与 `BoxCollider` 高度（不留幽灵碰撞区）。
  - [quest-apk/Assets/ABPlayer/Scripts/CatalogWidgets.cs](../quest-apk/Assets/ABPlayer/Scripts/CatalogWidgets.cs)：新增 `CloudGlyph`、`LibraryGlyph` 程序化图标绘制函数（仿 `FolderGlyph`/`PluginGlyph`）。
  - [quest-apk/Assets/ABPlayer/Scripts/CatalogHomeView.cs](../quest-apk/Assets/ABPlayer/Scripts/CatalogHomeView.cs)：注册新路由与默认 Tab、处理启动/切换/关闭开关时的安全回落；接入 `Fetch`、`Open`（区分网盘目录与 `AvmFolderBrowser.Tab`）、`twoRowHeader`、`SelectTab`、`CloseTopOverlay`（返回键回上级目录）与 Emby 竖版海报列数/比例。
  - [quest-apk/Assets/ABPlayer/Scripts/CatalogToolbar.cs](../quest-apk/Assets/ABPlayer/Scripts/CatalogToolbar.cs)：在 `BuildToolbar` 与来源展示名映射处分发网盘与 Emby 工具栏。
  - [quest-apk/Assets/ABPlayer/Scripts/CatalogFolders.cs](../quest-apk/Assets/ABPlayer/Scripts/CatalogFolders.cs)：将 `FolderCells` 点击回调由硬编码 `home.InPcFolders` 泛化为可复用于 `InPcFolders || InCloudDrive`（并复用尺寸格式化）。
  - [quest-apk/Assets/ABPlayer/Scripts/CatalogCard.cs](../quest-apk/Assets/ABPlayer/Scripts/CatalogCard.cs)：禁止对 `cloud_drive` / `emby` 卡片触发长按提交 PC 3D 转换。
  - [quest-apk/Assets/ABPlayer/Scripts/Catalog.cs](../quest-apk/Assets/ABPlayer/Scripts/Catalog.cs)：在 `partial class NetworkManager` 挂载 `CloudDrives`、`CloudDriveClient`、`EmbyServers`、`EmbyClient` 懒加载实例。
  - [quest-apk/Assets/ABPlayer/Scripts/ConnectionSettings.cs](../quest-apk/Assets/ABPlayer/Scripts/ConnectionSettings.cs)：新增 `CloudDriveEnabled`、`EmbyEnabled`（默认 `true`）及 `NetworkManager.SetCloudDriveEnabled` / `SetEmbyEnabled`。
  - [quest-apk/Assets/ABPlayer/Scripts/SettingsPanelView.cs](../quest-apk/Assets/ABPlayer/Scripts/SettingsPanelView.cs)：新增独立「侧栏显示」行（归入 AVM/网盘/Emby 三个开关），整体下移下方状态文本、分割线与空间音频区块的固定 Y 坐标（画布 `1920 × 1080`，底边 `-540`）。
  - [quest-apk/Assets/ABPlayer/Scripts/MediaCatalogRepository.cs](../quest-apk/Assets/ABPlayer/Scripts/MediaCatalogRepository.cs)：`ResolveOnlineSource` 分发 `cloud_drive` / `emby`；`EnqueueWithPreset` 拒绝 PC 3D 并提示改用端侧实时 3D；`PublishCapabilitiesIfChanged` 的 `sig` 纳入 `CloudDriveEnabled`/`EmbyEnabled`；`CanonicalKeyOf` 排除 `cloud_drive`/`emby` 防止含 `bilibili.com` 字符串的 URI 被误改写。
  - [quest-apk/Assets/ABPlayer/Scripts/PlaybackSourceDescriptor.cs](../quest-apk/Assets/ABPlayer/Scripts/PlaybackSourceDescriptor.cs)：`ServiceCapabilitySnapshot` 透传两项显隐标记；`ExternalLaunchRequest.IsSensitiveAuthHeader` 补齐 `X-Emby-Token`、`X-MediaBrowser-Token`；补充 Emby 会话字段（`PlaySessionId`、`MediaSourceId`、`PlayMethod`、`EmbyServerId`、`EmbyItemId`）；注意 `AllowPcRtx3D` 默认 `true`，网盘/Emby 构造 descriptor 时必须显式置 `false`。
  - [quest-apk/Assets/ABPlayer/Scripts/VideoPlayerManager.cs](../quest-apk/Assets/ABPlayer/Scripts/VideoPlayerManager.cs)：
    - `CanAutoReResolveExpiredOnline` 扩展支持 `cloud_drive` / `emby`，将 `Bilibili.InvalidateDashCache` 限定为 `Source == "bilibili"`，支持按 60s 冷却间隔刷新（单次播放上限 3 次，连续播放 10 分钟重置计数）；区分处理 `HTTP_401`（Token 类凭据允许触发 1 次刷新，静态 Basic 密码不死循环）。
    - 扩展 `Play()` 报错后手动重试（清 `sourceDescriptor` 并置 `forceRefreshNextResolve = true`）与 `IsDescriptorFreshForCurrentAuth`（校验 `CloudDriveStore`/`EmbyStore` 的 `AuthVersion`）覆盖 `cloud_drive` / `emby`。
    - `OnlineStartSeconds` 对 `emby` **优先采用服务端 `StartPositionMs`**，避免旧本地 `PlayerPrefs` 倒灌覆盖跨设备进度；将 `cloud_drive` / `emby` 加入 `LoadSavedResumeSeconds` 的 `legacyKey` 豁免与 `OnPartEnded` 首帧未出不自动跳集保护。
    - 完整挂接 Emby 5 个会话上报节点：起播首帧（`Sessions/Playing`）、15s/Seek（`Progress`）、`Pause`（`Progress, IsPaused=true`）、`Play` 恢复（`Progress, IsPaused=false`）、切集旧集/退出/播完（`Stopped`，经 `network.StartCoroutine` 发出以防协程随视图销毁中断，携带 `PlaySessionId` 释放服务端转码）。
  - [quest-apk/Assets/ABPlayer/Scripts/VideoConversionController.cs](../quest-apk/Assets/ABPlayer/Scripts/VideoConversionController.cs)：`PreloadAdjacentMedia` 跳过 `cloud_drive` / `emby`（避免触发 115 限频与多余 Emby 会话）。同目录/同季连播直接复用现有 `CanSwitchAdjacentMedia` + `SetActivePlaylist`，**不将 `cloud_drive`/`emby` 接入 `HasSequentialSource`**（避免触发仅面向外部源的 `OnExternalPageAppended` 未过滤目录逻辑）。
  - [quest-apk/Assets/ABPlayer/Scripts/SubtitleController.cs](../quest-apk/Assets/ABPlayer/Scripts/SubtitleController.cs)：在 `CanUseRemoteSubtitles` 与 `StartTranscription` 禁用 `cloud_drive` / `emby` 的 PC AI 语音转写（仅保留内嵌与 `ExternalSubtitles` 外挂字幕），满足契约 B。
  - [quest-apk/Assets/ABPlayer/Scripts/PlaybackToolbar.cs](../quest-apk/Assets/ABPlayer/Scripts/PlaybackToolbar.cs)：对 `cloud_drive` / `emby` 隐藏或禁用本地“收藏”按钮（避免写入无处查看的 `Bookmarks` 并误提示“不同步 B站账号”）。
  - [quest-apk/Assets/ABPlayer/Scripts/CoverTextureCache.cs](../quest-apk/Assets/ABPlayer/Scripts/CoverTextureCache.cs)：扩展路径前缀隔离的同源图片鉴权、`redirectLimit = 0`、`Accept: image/jpeg, image/png` 与 `ClearForOrigin`。
  - [quest-apk/Assets/ABPlayer/Scripts/DesktopPairing.cs](../quest-apk/Assets/ABPlayer/Scripts/DesktopPairing.cs)：解析、校验、授权摘要、有界并发探活、Upsert 应用与回执 `cloud_drives`、`emby_servers` 及两项开关。
  - [quest-apk/Assets/ABPlayer/Scripts/ExternalPlaybackBridge.cs](../quest-apk/Assets/ABPlayer/Scripts/ExternalPlaybackBridge.cs)：更新 `packet.NeedsConsent(...)` 调用参数传入 `CloudDrives` / `EmbyServers`。
  - [quest-apk/Assets/ABPlayer/Scripts/PairingPrompt.cs](../quest-apk/Assets/ABPlayer/Scripts/PairingPrompt.cs)：当明细超出 `136 px` 时配合折叠摘要展示或增加 `ScrollRect`。
  - [quest-apk/Assets/Plugins/Android/BiliAccountBridge.java](../quest-apk/Assets/Plugins/Android/BiliAccountBridge.java)：新增 `saveCloudDriveCredentials` / `loadCloudDriveCredentialsStatusJson` 与 `saveEmbyCredentials` / `loadEmbyCredentialsStatusJson`。
  - [quest-apk/Assets/Plugins/Android/ExternalLaunchParser.java](../quest-apk/Assets/Plugins/Android/ExternalLaunchParser.java)：`isSensitiveAuthHeader` 补齐 `X-Emby-Token`、`X-MediaBrowser-Token`。
  - [quest-apk/Assets/Plugins/Android/DecodeCapabilities.java](../quest-apk/Assets/Plugins/Android/DecodeCapabilities.java)：新增 `supportsAudio(String mime)`（检查 `getAudioCapabilities()`，不要求硬件加速）。
  - [quest-apk/Assets/Editor/Stage3Verification.cs](../quest-apk/Assets/Editor/Stage3Verification.cs)：更新左侧栏几何断言（原硬编码 `new Vector2(68, 240)`，新增两项默认开启后预览环境 `visibleCount` 变为 7、高度 `332`）。
  - [quest-apk/Tools/PlaybackRules.Tests/PlaybackRules.Tests.csproj](../quest-apk/Tools/PlaybackRules.Tests/PlaybackRules.Tests.csproj)：引入新增纯 C# 规则与解析文件（注意这些文件须**严格兼容 Unity `.NET Standard 2.1`**，避免使用 `net10.0` 独有 API）。
  - [scripts/build_apk.ps1](../scripts/build_apk.ps1)（及对应 Unity 构建钩子脚本）：透传可选 `ABPLAYER_115_CLIENT_ID` 并在构建后回收清理临时资源文件。
- **桌面端（Go）**
  - [desktop/internal/config/config.go](../desktop/internal/config/config.go)：新增 `CloudDriveConfig`、`EmbyServerConfig` 及开关/同步勾选字段（`*bool` 兼容旧 `settings.json` 默认 `true`）。
  - [desktop/internal/syncpush/pairing.go](../desktop/internal/syncpush/pairing.go)：扩展 `ConfigPayload`、`Results`、`StartPairing`（含 64 KB 双计数校验与 `Staging` 禁用）与旧版 v2 回执缺项识别。
  - [desktop/uiapp/app.go](../desktop/uiapp/app.go)：加载网盘/Emby DPAPI 凭据并更新 `buildPushPayloadLocked` / `buildPushPayloadForAllLocked`（含 `Staging()` 屏蔽）。
  - [desktop/uiapp/page_settings.go](../desktop/uiapp/page_settings.go)：在设置抽屉新增「网盘与 Emby」配置区（条目列表、新增/编辑/删除、测试连接、显隐开关）。
  - [desktop/uiapp/view.go](../desktop/uiapp/view.go)：在 `syncPicker` 同步选择弹窗新增「网盘配置」「Emby 配置」复选框。
  - [desktop/uiapp/page_sync.go](../desktop/uiapp/page_sync.go) 与 [desktop/uiapp/pairing.go](../desktop/uiapp/pairing.go)：更新 `syncSelection`、`syncPickerState`、`partial` 重试项与 `pairSelection`（**使用规范化序列化后的 `[sha256.Size]byte` 指纹，不直接放切片以免破坏 `==` 可比性**）。

> **说明**：[CatalogDetailDrawer.cs](../quest-apk/Assets/ABPlayer/Scripts/CatalogDetailDrawer.cs)（1016 行）强耦合 AVM `MovieId` 与 `/api/movies/*` 接口，**本次不修改该文件**，Emby 详情抽屉在 `CatalogEmby` 中基于 `FloatingOverlayHost` + `CatalogWidgets` 独立实现，避免 AVM 回归风险。

### 2. 新建文件（Unity 脚本须同步维护 `.meta`）

- `quest-apk/Assets/ABPlayer/Scripts/RemoteMediaRules.cs`（纯 C#，`.NET Standard 2.1`）：公共常量（`CloudDriveSourceId = "cloud_drive"`、`EmbySourceId = "emby"`）、不透明稳定 URI 构造（`cloud:<driveId>:<id>`、`emby:<serverId>:<itemId>`，不含签名直链）、`TryNormalizeBaseUrl`、`(kind, auth_mode)` 校验、Upsert 合并规则、路径前缀匹配（含 `/` 边界）与视频/字幕/VR180-360 文件名扩展规则。
- `quest-apk/Assets/ABPlayer/Scripts/WebDavXmlParser.cs`（纯 C#）：解析 WebDAV `207 Multi-Status` XML（禁用 DTD/外部实体，防 XXE）。
- `quest-apk/Assets/ABPlayer/Scripts/CloudDriveRules.cs`（纯 C#）：115 PKCE `code_verifier`/`code_challenge` 生成、OpenList/115 响应解析与限频退避计算。
- `quest-apk/Assets/ABPlayer/Scripts/EmbyRules.cs`（纯 C#）：Emby/Jellyfin 鉴权头构造、Tick↔秒换算、季集/多版本/字幕提取、`Video3DFormat` 到立体模式映射、`DeviceProfile` 与 `PlaybackInfo` URL 归一化。
- `quest-apk/Assets/ABPlayer/Scripts/CloudDriveStore.cs`：多网盘条目持久化、`AuthVersion` 计数与 Keystore 状态化凭据封装（支持编辑器预览内存字典）。
- `quest-apk/Assets/ABPlayer/Scripts/CloudDriveBrowser.cs`：不透明路径/目录 ID 栈、分页游标与滚动偏移记忆。
- `quest-apk/Assets/ABPlayer/Scripts/CloudDriveClient.cs`：WebDAV（使用**单例 `HttpClient` + `HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }`**，与 [DesktopHls.cs](../quest-apk/Assets/ABPlayer/Scripts/DesktopHls.cs) 一致，**不使用 Unity `.NET Standard 2.1` 中不存在的 `SocketsHttpHandler`**，规避 `UnityWebRequest` 对 `PROPFIND` 的兼容风险）、OpenList/AList、115 开放平台（扫码轮询、Token 串行刷新锁、短时目录缓存与退避）。
- `quest-apk/Assets/ABPlayer/Scripts/CatalogCloudDrive.cs`：`CatalogHomeView` 的 `partial`，负责网盘工具栏、空态/管理弹窗、115 二维码弹窗与起播（含同目录连播与本地最近播放）。
- `quest-apk/Assets/ABPlayer/Scripts/EmbyStore.cs`：多 Emby 服务器持久化、稳定 `DeviceId`、`AuthVersion` 计数与 Keystore 状态化凭据封装。
- `quest-apk/Assets/ABPlayer/Scripts/EmbyClient.cs`：登录、媒体库/继续观看/最近添加/搜索、详情与季集、播放协商与 5 节点会话上报。
- `quest-apk/Assets/ABPlayer/Scripts/CatalogEmby.cs`：`CatalogHomeView` 的 `partial`，负责 Emby 工具栏、空态/管理弹窗、海报墙切换、**基于 `FloatingOverlayHost` + `CatalogWidgets` 的独立 Emby 详情抽屉**与起播。
- `quest-apk/Tools/PlaybackRules.Tests/RemoteMediaRulesRegressions.cs`：纯 C# 单元测试（URL 与子路径校验、路径前缀 `/` 边界、WebDAV XXE/XML、PKCE、Emby 鉴权/Tick/`Video3DFormat`、Upsert 合并、敏感头过滤、64 KB/条目数校验）。
- `desktop/internal/syncpush/remote_media.go` 与 `remote_media_test.go`：互斥保护的 DPAPI 加密读写、非 `ErrNotExist` 禁覆写、URL 与 `(kind, auth_mode)` 校验、WebDAV/OpenList/Emby 连通性探测（含 Emby 密码换 Token）、64 KB 校验与配对合并测试。

### 3. 本期明确不做（防范围蔓延）

- **不修改** `services/avm/`、`services/spatial/`、`contracts/schema_version.json`、`CatalogDetailDrawer.cs` 及仓库外任何旧自用目录。
- **不支持** SMB / CIFS 协议原生直连（沿用现有 NAS 虚拟磁盘走 AVM 推流）。
- **不支持** 115 非官方网页/TV Cookie 逆向登录，或其他私有国产网盘直连（先由 OpenList/AList 覆盖）。
- **不支持** 离线下载到本地、缓存整片到头显，或任何网盘写操作（上传/删除/改名/新建目录）。
- **不支持** 网盘/Emby 侧栏的 PC 3D 转换、固定缓存与 PC AI 远程语音转写；一期仅使用端侧实时 3D 与内嵌/外挂字幕。
- **不集成** Media3 FFmpeg 音频软解扩展（网盘纯文件源遇到 DTS/TrueHD/杜比视界无音或无法解码时，给出清晰格式提示）。
- **不做** 桌面端网盘/Emby 浏览界面、多服务器跨库统一搜索或本地刮削。
- **不改动** `scripts/export_services.py` 与 `services/` 打包内容。

---

## 五、异常、安全、兼容与打包边界

1. **并发与中途取消**：
   - 复用 `CatalogBrowseState.Version` 与 `VideoPlayerManager.selection` 代次，快速切目录/切账号/切侧栏/退出播放时丢弃过期回调。
   - **115 Token 刷新串行化**：同一 `driveId` 并发遇到 `401` 时只发起一次 `refresh_token` 请求，其余协程等待结果或提示重试，避免并发轮换导致 Token 作废；刷新成功后递增 `CloudDriveStore.AuthVersion`。
   - **WebDAV `HttpClient` 生命周期**：单例 `HttpClient` 搭配 `HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }`，每次请求带 `CancellationTokenSource`（默认 15s 超时），禁止每次 `PROPFIND` 新建 `HttpClient` 泄漏 socket。
2. **空状态、冷却与网络/限频失败**：
   - 首次进入且无条目时展示清晰引导（「添加连接」/「桌面端一键同步」）。
   - 115 接口触发限频时执行指数退避（至少 1s/2s/4s）并给出“请求过于频繁，请稍后再试”提示；目录列表做短时内存缓存（如 60s），禁用自动预拉取下一文件直链。
   - 在 60s 自动续链冷却期内再次遭遇播放错误时，正常进入 `HasTerminalPlaybackError` 展示终态提示；用户点击手动重试（`Play()`）会强制清空旧 descriptor 并重新拉链。
   - Emby 进度上报失败仅静默记轻量日志，绝不中断播放或弹窗打扰。
3. **安全与输入处理**：
   - `WebDavXmlParser` 使用 `XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null }`，限制最大响应体（8 MB）与单目录条目数上限（5000 条）。
   - 日志与配对回执严禁打印 `secret`、`access_token`、`refresh_token`、`Authorization`、`X-Emby-Token`、`X-MediaBrowser-Token` 或带签名的 115 `downurl`。
   - 遵循 [desktop/privacy_audit_test.go](../desktop/privacy_audit_test.go)，源码与测试中不得出现个人局域网 IP、本机路径或真实 Token。
   - Android 14（`targetSdk 34`）下所有新建 C#/Java 逻辑均静态编译入 APK，不涉及动态加载 `.dex`/`.so`。
4. **向后兼容**：
   - 旧版 `settings.json` 缺少 `cloud_drive_enabled` / `emby_enabled` 时默认 `true`；显式设为 `false` 后重启保持 `false`。
   - 旧版桌面端与新版头显配对：缺少新字段时头显端不报错、不改动现有网盘/Emby 连接与开关。
   - 新版桌面端与旧版头显配对：未勾选新项时完全兼容；仅勾选新项或混合勾选时，按第三.3 节明确提示升级 APK，绝不伪造绿色成功。
   - 关闭侧栏仅隐藏入口与阻止直接导航，**不删除已保存的连接与凭据**，重新打开即恢复。
5. **打包与正式运行边界**：
   - 新建两个侧栏图标采用 `CatalogWidgets` 程序化绘制，不新增外部磁盘路径资源；不触碰 `Assets/Resources/DevAgentSettings.asset(.meta)`。
   - 已核实 `ProjectSettings.asset` 中 `insecureHttpOption = 2` 且 `LauncherManifest.xml` 无限制性 `networkSecurityConfig`，局域网明文 HTTP 默认放行；仍需真机复核 `http://局域网Emby` → `https://外部CDN` 的 302 跳转。
   - 8 项侧栏满开高度为 `378`（× `0.0016` = `0.6048`，仍在主面板 `1.08` 高度内），需在真机核验默认视距下的舒适度与射线命中；隐藏后 `canvasRect` / `BoxCollider` 同步缩回。

---

## 六、分波次实施计划

按依赖拆为 4 个波次，每个波次完成后只跑对应局部快测，全部完成后统一走合并门禁：

1. **Wave A — 公共规则、安全底座与侧栏骨架**
   - 落地 `RemoteMediaRules`、`WebDavXmlParser`、`CloudDriveRules`、`EmbyRules` 与 `PlaybackRules.Tests`（确保 `.NET Standard 2.1` 兼容）。
   - 补齐 `BiliAccountBridge.java` 状态化加密槽位、`ExternalLaunchParser.java` & `ExternalLaunchRequest.IsSensitiveAuthHeader` 敏感头、`DecodeCapabilities.supportsAudio`、`CatalogRail` 2 入口 + 图标 + 缩回、`ConnectionSettings` / `MediaCatalogRepository` `sig` / `SettingsPanelView` 独立「侧栏显示」行与 `CatalogHomeView` / `CatalogToolbar` 路由回落、更新 `Stage3Verification.cs` 侧栏高度断言。
2. **Wave B — 网盘侧栏与 3 个协议驱动**
   - 落地 `CloudDriveStore`、`CloudDriveBrowser`、`CloudDriveClient`（WebDAV `HttpClientHandler` / OpenList-AList / 115 PKCE + 230B QR 兜底）与 `CatalogCloudDrive`，泛化复用 `CatalogFolders.FolderCells`。
   - 接入 `MediaCatalogRepository`、`VideoPlayerManager`（过期自动续链、手动重试刷新、`AuthVersion`、`legacyKey` 豁免）、`VideoConversionController`（禁相邻预加载）、`SubtitleController`（禁 PC 转写）、`PlaybackToolbar`（禁用收藏）与 `scripts/build_apk.ps1` `ABPLAYER_115_CLIENT_ID` 注入。
3. **Wave C — Emby / Jellyfin 侧栏**
   - 落地 `EmbyStore`、`EmbyClient`、`CatalogEmby`（含独立 `FloatingOverlayHost` 详情抽屉）与 `CoverTextureCache` 路径前缀隔离鉴权 + JPEG/PNG 协商。
   - 接入 `DirectPlay`/302 与 `DeviceProfile` 转码回退、外挂字幕、季集切换、`OnlineStartSeconds` 服务端进度优先与 5 节点会话上报。
4. **Wave D — 桌面端配置与 v2 配对同步**
   - 落地 Go 配置、互斥保护 DPAPI 存储、Emby 密码换 Token、连通性探测、64 KB 校验、`pairing.go` 扩展与旧 APK 缺项识别、`uiapp/app.go` / `page_settings.go` / `view.go` / `page_sync.go` / `pairing.go`（`pairSelection` 指纹与 `Staging` 隔离），以及头显端 `DesktopPairing.cs` / `ExternalPlaybackBridge.cs` / `PairingPrompt.cs`。

---

## 七、分层验证标准

### 1. 各波次局部快测（开发过程中仅在波次收尾跑一次）

- **纯 C# 规则与解析（Wave A/B/C）**：
  ```powershell
  dotnet test quest-apk/Tools/PlaybackRules.Tests --configuration Release
  ```
- **桌面端 Go 配置、DPAPI、配对与隐私审计（Wave D）**（若已执行过 `export_services.py --pack-embed`，加 `-tags mygo_noinspector,embed_bundle` 与门禁对齐）：
  ```powershell
  go -C desktop vet -tags mygo_noinspector,embed_bundle ./...
  go -C desktop test -race -count=1 -tags mygo_noinspector,embed_bundle ./...
  ```

### 2. 合并前统一门禁（Tier 1，全程仅跑一次）

按 [AGENTS.md](../AGENTS.md) 执行（先在开发 Shell 中 `. ./scripts/dev_env.ps1`；`verify_all.py` 已包含 `apk` 阶段 `build_apk.ps1 -BaselineCheck`，无需重复运行）：

```powershell
py -3 scripts/export_services.py --pack-embed --verify-clean
py -3 scripts/verify_all.py
pwsh -NoProfile -File scripts/build_desktop.ps1 -SkipExport -SkipTests
```

### 3. 真机验收清单（Tier 2 / Tier 3，合并前或发布前）

| 编号 | 场景 | 预期结果 |
| --- | --- | --- |
| **RM-01** | 8 项侧栏全部显示与隐藏缩回 | 侧栏不裁剪、不遮挡主面板，射线命中与 Hover Tooltip 正常；关闭后无残留幽灵碰撞区 |
| **RM-02** | 停留在「网盘」或「Emby」时于设置中关闭 | 立即隐藏对应图标并切回默认页；重启 APK 仍保持关闭；重新打开后原有配置仍在 |
| **RM-03** | WebDAV / OpenList 浏览与播放 | 子路径、中文文件名、空格/特殊字符、匿名/`Basic`/Token 鉴权正常；退出/切目录无过期列表闪烁 |
| **RM-04** | 115 PKCE 扫码与续链 | 无 `client_id` 时有明确引导；扫码登录后可浏览并起播；模拟直链过期 `403` 自动刷新并从原进度续播；冷却期内手动重试强制换链；`downurl` 与播放 UA 一致 |
| **RM-05** | Emby 浏览、302 与转码 | 海报墙（JPEG/PNG 正常渲染）、继续观看、独立详情抽屉季集切换、外挂字幕正常；302 跳转外域时无 `X-Emby-Token`/`Authorization` 泄露；不支持音轨可切 Emby 服务端转码 |
| **RM-06** | Emby 跨设备续播、会话上报与 Jellyfin | 他端看到新进度后回 Quest 不被旧本地进度倒灌；起播/15s/暂停/恢复/切集/退出均正确上报并释放服务端转码会话；Jellyfin 基础库可浏览与起播 |
| **RM-07** | 3D、字幕与 VR 边界 | 网盘/Emby 卡片无 PC 3D 入口，播放页禁用 PC AI 语音转写与无效本地收藏，可正常开关端侧实时 3D；VR180/360 保持原生立体投影不进深度估计 |
| **RM-08** | 桌面端同步、Upsert 与旧包兼容 | 桌面端填写并同步后头显生效且回执准确；头显本地单独添加的 115 不会被误删或清空 Token；`settings.json` 与 `.dpapi` 中无明文 Emby 密码；超 64 KB 包在桌面端直接拦截；旧 APK 同步新项给出升级提示 |
