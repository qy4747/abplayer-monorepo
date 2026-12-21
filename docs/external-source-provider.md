# 外部媒体源接入协议（Developer External Source Provider）

ABPlayer 主仓库保持纯中立，不内置、不分发、不托管任何第三方内容平台适配器、站点解析脚本或插件安装包。开发者与用户可通过以下两种标准入口自行挂接外部媒体源：

- **入口 A（远程 HTTP 网关）**：在桌面端填入自托管的 `tvcore-1` HTTP 服务地址与鉴权凭据，随有线配对同步至头显。
- **入口 B（本机独立插件 APK · 脱离 PC）**：在头显安装任意实现标准 `Bound Service` 契约的独立 Android APK；ABPlayer 启动或返回片库时自动发现并按需绑定，无需连接 PC。

当既未同步远程源也未安装本机插件 APK 时，头显侧栏不显示「第三方源」入口，现有 B 站、PC 文件夹、AVM 片匣与播放管线均不受影响。

---

## 一、入口 A：远程 HTTP 网关（Desktop → Quest）

1. 打开桌面端 **设置 → 展开高级选项 → 开发者 · 外部媒体源**。
2. 填写：
   - **显示名称**（可选，默认「第三方源」）
   - **服务地址**：仅支持 `http(s)://主机:端口`（不含路径、查询参数或 `user:pass`）。局域网访问请填写电脑或 NAS 的局域网 IP；`127.0.0.1` 仅在配置 `adb reverse` 时可用。
   - **鉴权方式**：
     - `口令登录`：头显向 `POST {origin}/login` 发送 `{"password":"..."}`，自动提取 `Set-Cookie` 中的会话 Cookie 并在后续同源请求中带回，且在 `401` 时自动刷新。
     - `Bearer Token`：头显向同源请求附带 `Authorization: Bearer <token>`。
     - `无鉴权`：仅限受信任内网。
3. 凭据安全：
   - 桌面端明文绝不写入 `settings.json`，而是通过 Windows DPAPI 加密存储在 `config/ext_source.dpapi`。
   - 头显端通过 Android Keystore AES-256-GCM 加密存储（与来源 `origin` + `authMode` 绑定封装），仅向精确同源请求发送鉴权头，且禁止跨源重定向携带凭据。

### 配对协议扩展（向后兼容 `protocol_version = 2`）

`ConfigPayload` 新增可选字段（均 `omitempty`）：

- `ext_source_name`
- `ext_source_origin`
- `ext_source_dialect`（默认 `"tvcore-1"`）
- `ext_source_auth_mode`（`"none"` | `"password"` | `"bearer"`）
- `ext_source_secret`

`AckResult.results` 仅在请求了外部源时附带 `external_source: { requested, saved, verified, message }`。

---

## 二、入口 B：本机独立插件 APK（Android Bound Service）

受 Android 14（`targetSdk 34`）SELinux W^X 策略限制，ABPlayer 不会从可写数据目录（如 `Android/data`）动态加载 `.so` / `.dex`。脱离 PC 的独立插件应打包为标准 Android APK，由系统安装到只读 `nativeLibraryDir`。

### 1. `AndroidManifest.xml` 声明

```xml
<service
    android:name=".MediaProviderService"
    android:exported="true">
    <intent-filter>
        <action android:name="com.abplayer.action.MEDIA_PROVIDER" />
    </intent-filter>
    <meta-data
        android:name="com.abplayer.provider.label"
        android:value="我的媒体源" />
    <meta-data
        android:name="com.abplayer.provider.dialect"
        android:value="tvcore-1" />
    <!-- 可选：声明插件自带登录页支持的模式 ID（逗号分隔）；省略时对所有 canImport=true 模式生效 -->
    <meta-data
        android:name="com.abplayer.provider.authModes"
        android:value="mode_a,mode_b" />
</service>

<!-- 可选：插件自带的 2D 登录 Activity，由 ABPlayer 通过显式组件跳转拉起 -->
<activity
    android:name=".WebLoginActivity"
    android:exported="true"
    android:resizeableActivity="true">
    <intent-filter>
        <action android:name="com.abplayer.action.MEDIA_PROVIDER_AUTH" />
        <category android:name="android.intent.category.DEFAULT" />
    </intent-filter>
</activity>
```

ABPlayer 仅对已注册 `com.abplayer.action.MEDIA_PROVIDER` 服务的包显式拉起 `com.abplayer.action.MEDIA_PROVIDER_AUTH`，并通过 `com.abplayer.extra.MODE_ID` 传入当前模式 ID；登录完成后返回 ABPlayer 时自动刷新模式与登录状态。

当头显通过 USB 连接桌面端时，桌面端会在已安装插件列表提供 **「打开登录」** 按钮：通过 `am start` 传入 `--ez com.abplayer.extra.AUTO_RELAY true` 与非敏感随机 `--es com.abplayer.extra.RELAY_NONCE <nonce>`，等待插件在 `logcat`（tag `ABPProviderRelay`）打印 `ready nonce=<nonce> port=<port>` 后建立 `adb forward tcp:0 tcp:<port>` 并自动打开 `http://127.0.0.1:<localPort>`（PIN、Cookie 与 Token 绝不经由 `logcat` 或命令行传递）。

### 2. `Messenger` 握手协议（无需 AIDL）

ABPlayer 通过 `bindService(..., BIND_AUTO_CREATE)` 绑定服务，并在退出或切换源时自动 `unbindService`：

| 方向 | `Message.what` | 说明 |
|---|---:|---|
| ABPlayer → 插件 | `1`（`MSG_GET_ENDPOINT`） | `msg.replyTo` 为回调 `Messenger`，`msg.arg1` 为请求代次（请原样回传）；`msg.arg2 = 1` 表示客户端因连接失败或 `401` 请求强制探活/刷新端点（可忽略以向后兼容）。 |
| 插件 → ABPlayer | `2`（`MSG_ENDPOINT_READY`） | `msg.arg1` 回传请求的 `arg1`，通过 `msg.data`（`Bundle`）返回端点信息。 |
| ABPlayer → 插件 | `3`（`MSG_TRIM_MEMORY`） | 可选内存回收提示。 |

`MSG_ENDPOINT_READY` 的 `Bundle` 字段：

- `origin`（必填）：**必须**为本机回环地址（`http://127.0.0.1:<port>`、`http://localhost:<port>` 或 `http://[::1]:<port>`），非回环地址会被客户端拒绝。
- `mediaOrigin`（可选）：独立媒体代理的本机回环地址（同样强制校验为回环）。
- `dialect`（可选）：默认 `"tvcore-1"`。
- `authMode`（可选）：`"bearer"`（默认）或 `"none"`。
- `token`（可选）：本次会话的 Bearer Token，仅驻留内存，不落盘、不写日志。
- `label`（可选）：覆盖清单里的显示名。
- `error`（可选）：非空表示启动失败原因。

### 3. 桌面端导入与管理插件 APK

- 在桌面端 **设置 → 展开高级选项 → 开发者 · 外部媒体源 → 本机独立插件 APK** 可选择安装、刷新列表或卸载头显上的独立插件 APK；**头显 → 安装头显应用** 卡片旁亦提供快捷 **「装插件包」** 入口。
- 桌面端会直接解析 APK 内的二进制 `AndroidManifest.xml`，**仅放行**同时满足以下条件的安装包：
  - 声明了至少一个 `android:exported="true"` 且 `android:enabled="true"`、包含 `com.abplayer.action.MEDIA_PROVIDER` 的 `<service>`；
  - 包名不是主应用保留包（`com.abplayer.vr` / `com.abplayer.xr`），且不低于头显已安装版本号。
- 插件安装与主应用 `InstallAPK` 路径完全隔离，不会覆盖 `LastLocalAPK`；卸载前也会再次核验目标包确为已注册插件。

---

## 三、`tvcore-1` 消费接口清单

- `GET /api/v1/health` → `{"ok": true, "version": "tvcore-1"}`
- `GET /api/v1/modes`
- `GET /api/v1/auth/status`（可选，用于合并各模式的 `signedIn`、`account`、`canQr`、`canImport`）
- `GET /api/v1/modes/{mode}/channels`
- `GET /api/v1/modes/{mode}/feed?channel=&cursor=&filter=`。首页可返回 `filters: [{key, label, options: [{value, label}]}]`，首项为默认选项。选择后将筛选键值编码成查询串，再作为单个 `filter` 参数传递（如 `filter=tab%3Dlikes`），后续翻页沿用该筛选。无筛选时省略该参数。
- `GET /api/v1/search?q=&mode=&cursor=`
- `GET /api/v1/modes/{mode}/detail?id=&extra=`
- `POST /api/v1/play`（新非直播点播会话由服务端自动替换旧会话）
- `POST /api/v1/auth/{mode}/qr/start`
- `GET /api/v1/auth/{mode}/qr/poll?sessionId=`
- `POST /api/v1/auth/{mode}/logout`

说明：
- 响应中的相对路径：`/api/...` 统一基于 `origin` 解析；当本机插件同时提供 `mediaOrigin` 时，媒体相对路径（如 `/s/...`、`/media/...`）优先基于 `mediaOrigin` 解析（未提供则回退至 `origin`）。
- 本机插件的 `Bearer` 鉴权头仅发送给精确同源的 `origin` 及已校验为本机回环的 `mediaOrigin`，绝不携带至外域或跨源重定向目标。
- 封面图片请求会附带 `Accept: image/jpeg, image/png` 以便服务端将 HEIC/WebP 转为 Unity 原生支持的格式。
- 播放时直接复用 ABPlayer 现有 `PlaybackSourceDescriptor` 与 `Media3` 管线（支持双轨、Headers、选集、画质、外挂字幕、羽化、染光、空间音频与端侧实时 3D；不向 PC 3D 转换服务提交外部源 URL）。
- **漫听空间（漫画 + 音乐）扩展协议**：面向独立漫画与音乐沉浸场景的 `comic-1` / `music-1` 增量契约（向后完全兼容 `tvcore-1`），见 [comic-music-provider-contract.md](./comic-music-provider-contract.md)。
