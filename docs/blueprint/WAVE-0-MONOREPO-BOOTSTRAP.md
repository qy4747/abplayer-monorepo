# Wave 0 施工卡：建立统一分发大仓、数据隔离与最小可用工具链（v1.2）

> **投喂新窗口用法**：让新会话先读 `00-INDEX-AND-CONTRACTS.md` 与本文件，按步骤建立 `H:\dengji85\abplayer-monorepo` 初始基线。
> **硬红线**：
> 1. 本波次只做安全迁入、运行数据路径解耦、建立**最小可用**构建/导出/递增版本号/验证脚本与基线自检，不混入业务功能修改。
> 2. **五个旧源码目录与真实 `avm-review\data\` 全程只读零改动**。
> 3. **严禁使用 `git clone` / `git archive`**：`ab-player-desktop` 尚无提交，`avm-review`、`spatial-3d-server`（含 `gpu_profile.py`）与 `ab-player`（含 3 个配对文件）均有关键未提交工作区代码，**必须直接拷贝当前工作区**并执行「迁入前基线哈希 A → 迁入后 B/C 对照」校验。

---

## 一、迁入源与排除边界

### 1. `desktop/` ← `H:\dengji85\ab-player-desktop\`
- **排除**：`.git`、`dist/`、`services/`（删除旧手工复制副本）、`internal/embedded/assets/*.zip`。
- **带入**：全量 Go 源码与 20 项测试。

### 2. `services/avm/` ← `H:\dengji85\avm-review\`（唯一 AVM 基线）
- **排除**：`.git`、`data/`、`.venv/`、`__pycache__/`、`quest-client/`、`generated-images/`、`web_src/node_modules/`、`dist_pyinstaller/`。
- **带入**：工作区全部未提交改动（`app/roots.py`、`app/parser.py`、`app/dedupe.py` 及当前线上 `web_dist/`）。**绝不**从 `avm-server` 拷贝任何前端文件。

### 3. `services/spatial/` ← `H:\dengji85\spatial-3d-server\`
- **排除**：`.git`、`.venv/`、`cache/`、`models/`、`__pycache__/`、`vendor/` 运行期权重缓存（保留引导脚本 `scripts/bootstrap_nunif.py`）。
- **带入**：工作区全部未提交改动（含 `spatial_3d_server/gpu_profile.py` 及优化测试）。
- **必须立刻清理**：移除 `spatial_3d_server/sources.py:36-40` 中的 5 条 `H:\dengji85\...` 硬编码开发路径。

### 4. `quest-apk/` ← `H:\dengji85\ab-player\`
- **排除**：`.git`、`Library/`、`Temp/`、`Obj/`、`Logs/`、`Build/*.apk`、`Build/*.mp4`、`Build/retired_dav2/`、`.utmp/`。
- **带入**：完整 `Assets/`（含全部 `.meta`、全部 Android `.so`/`.java` 及工作区未提交的 `ExternalPlaybackBridge.cs`、`AbPlayerActivity.java`、`LauncherManifest.xml`）、`Packages/`、`ProjectSettings/`、`Tools/`、`UserSettings/`。
- **Unity Library 硬约束**：新工程必须使用独立 `quest-apk/Library/`（允许一次性只读拷贝缓存提速，**严禁与旧仓共享可写符号链接**）。

---

## 二、分阶段执行与文件所有权（杜绝子代理写冲突）

> **执行节奏**：主代理先落根级骨架与 `.gitignore` → 3 路子代理严格按目录并行迁入 → 主代理再统一跑单源导出脚本、生成迁入哈希核对清单并跑基线验证。

### Stage 0A：主代理生成基线哈希 A 并初始化骨架（独占根级目录与 `scripts/`、`contracts/`）

1. **先生成迁入前旧源码静态基线哈希清单 A**（排除运行库 `data/`、`logs/`、`.venv/`、`cache/`、`Library/` 等动态文件），存至临时校验记录，确保后续能用 `A == B` 严格证明旧目录全程零改动。
2. **初始化仓库与精准 `.gitignore`**：
   - `git init -b main` 于 `H:\dengji85\abplayer-monorepo`。
   - `.gitignore` 必须**按模块限定路径**（禁止写宽泛的 `models/`、`data/`、`cache/` 误杀未来源码资源）：
     - `desktop/dist/`、`desktop/internal/embedded/assets/*.zip`
     - `services/avm/data/`、`services/avm/.venv/`、`services/avm/web_src/node_modules/`、`services/avm/dist_pyinstaller/`
     - `services/spatial/cache/`、`services/spatial/models/`、`services/spatial/.venv/`
     - `quest-apk/Library/`、`quest-apk/Temp/`、`quest-apk/Obj/`、`quest-apk/Logs/`、`quest-apk/.utmp/`、`quest-apk/Build/*.apk`、`quest-apk/Build/*.mp4`
     - 通用运行态：`**/__pycache__/`、`*.db`、`*.sqlite*`、`*.dpapi`、`auth_cookies.json`、`cookies_*.txt`
3. **两层运行数据目录解析规范（禁止硬编码 H 盘进业务代码！）**：
   - **正式分发版业务默认**：`%LOCALAPPDATA%\ABPlayer`（首次使用允许用户为大模型与 3D 缓存另选磁盘）；桌面与脱离桌面独立启动的 AVM/Spatial 遵循**同一套**环境变量优先规则（`ABPLAYER_DATA_DIR` → `%LOCALAPPDATA%\ABPlayer`）。
   - **当前开发机目录**：创建独立开发数据目录 `H:\dengji85\abplayer-data\`（位于 Git 外：`config/`、`avm/`、`spatial/cache/`、`spatial/models/`、`venvs/`、`logs/`），仅通过本地开发启动脚本/环境变量 `ABPLAYER_DATA_DIR=H:\dengji85\abplayer-data` 指向，不写死进业务默认常量。
4. **落盘根级 `AGENTS.md` 与 `contracts/schema_version.json`**（写明全新分发包名 **`com.abplayer.vr`**、协议版本、单源规则、禁用 `rm` 改用回收站与分级门禁）。
5. **落齐 4 个最小可用根级脚本（补齐 Tier 1 全部项与独立打包黑名单）**：
   - `scripts/export_services.py`：单源指向 `services/avm` 与 `services/spatial`；**建立独立打包白名单与禁止项黑名单校验**（显式拒收 `.venv`、私人配置、`*.db`/`*.sqlite*`、认证/cookie 文件、模型权重、服务日志、开发缓存、测试产物，**与 `.gitignore` 分别独立校验**）；先验源目录与关键入口（`run.py`、`web_dist/index.html`、`spatial_3d_server/app.py`）→ 临时目录打包 → 输出清单与 SHA-256 → 原子替换 `desktop/internal/embedded/assets/*.zip`。
   - `scripts/build_desktop.ps1`：支持 `-SkipExport` / `-SkipTests` 复用已通过阶段结果避免重复空跑；每步外部命令后强制 `if ($LASTEXITCODE -ne 0) { throw ... }`。
   - `scripts/build_apk.ps1`：支持 `-BaselineCheck`（基线试编校验包名、Manifest 接收入口、原生 `.so` 与签名，**不消耗正式递增 `versionCode`**）及正式递增构建模式。
   - `scripts/verify_all.py`：完整对齐总纲 Tier 1 定义——依次执行 Go `vet` + `go test -race`（支持环境必跑）、AVM 隔离临时库 `pytest`、Spatial `pytest`、深度 DLL 测试（`quest-apk/Tools/DepthEngine/build.py test`）、Unity 工程导入/编译与既有 PlayMode 片库/外观验证，以及 `build_apk.ps1 -BaselineCheck`；同时内置 `services/avm/web_src` 缺失 `node_modules` 时自动执行 `npm ci` 的前端构建辅助。

### Stage 0B：3 路子代理按目录并行迁入（零写交叉）

- **子代理 1（独占 `desktop/`）**：迁入桌面源码；更新 `desktop/internal/config/config.go:156-184` 默认探测新仓 `services/avm`、`services/spatial`、`quest-apk`、分发包名 `com.abplayer.vr` 与统一数据目录解析（`ABPLAYER_DATA_DIR` → `%LOCALAPPDATA%\ABPlayer`）。
- **子代理 2（独占 `services/avm/` 与 `services/spatial/`）**：迁入两套服务源码；清理 `services/spatial/spatial_3d_server/sources.py:36-40` 的 5 条硬编码路径；如完成运行数据路径隔离需最小调整 AVM/Spatial 配置读取或启动参数，允许一并完成并**逐项记录变更原因**（不混入业务功能修改）。
- **子代理 3（独占 `quest-apk/`）**：迁入 Unity 工程；核对全部 Android `.so`/`.java`/`.meta` 完整性；检查 `Tools/verify_playmode.py`、`Tools/DepthEngine/build.py` 在新路径下无硬编码旧目录 `ab-player`。

### Stage 0C：主代理 A/B/C 哈希校验与完整 Tier 1 基线验证

1. 生成迁入后旧源码哈希 **B** 与新仓源码哈希 **C**：
   - 断言 **`A == B`**（严格证明五个旧源码目录零改动）；
   - 审查 **`A vs C`** 差异清单（确认全部差异仅限运行数据路径解耦与新仓适配所需的最小变更，零业务功能混入）。
2. 执行单源导出、打包黑名单自检与全量 Tier 1 验证（共享已通过步骤避免重复构建）：
   ```powershell
   py -3 H:\dengji85\abplayer-monorepo\scripts\export_services.py --pack-embed --verify-clean
   py -3 H:\dengji85\abplayer-monorepo\scripts\verify_all.py
   pwsh -NoProfile -File H:\dengji85\abplayer-monorepo\scripts\build_desktop.ps1 -SkipExport -SkipTests
   git -C H:\dengji85\abplayer-monorepo status
   ```
3. 核对无运行态敏感/临时文件误入追踪且所有 Unity `.meta` 完整后，打基线提交：`chore(monorepo): bootstrap unified repository baseline`。
