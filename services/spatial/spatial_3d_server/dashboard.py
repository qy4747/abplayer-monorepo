from __future__ import annotations

DASHBOARD_HTML = """<!DOCTYPE html>
<html lang="zh-CN">
<head>
  <meta charset="UTF-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>Spatial 3D Server · Photon 空间影院推流点菜大厅</title>
  <style>
    :root {
      --bg: #0b0d12;
      --panel: rgba(22, 26, 36, 0.88);
      --border: rgba(255, 255, 255, 0.09);
      --text: #eef2f8;
      --muted: #93a0b8;
      --accent: #56b4ff;
      --ok: #36d399;
      --warn: #fbbd23;
      --err: #f87272;
    }
    * { box-sizing: border-box; }
    body {
      margin: 0;
      font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", "PingFang SC", sans-serif;
      background: radial-gradient(circle at 20% 0%, #172036 0%, var(--bg) 55%);
      color: var(--text);
      min-height: 100vh;
      padding: 24px 24px 60px;
    }
    .container { max-width: 1240px; margin: 0 auto; }
    header {
      display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center;
      gap: 16px; margin-bottom: 20px;
    }
    h1 { margin: 0; font-size: 22px; font-weight: 600; letter-spacing: 0.3px; }
    .sub { color: var(--muted); font-size: 13px; margin-top: 4px; }
    .pill {
      padding: 6px 12px; border-radius: 999px; font-size: 12px;
      background: rgba(86, 180, 255, 0.12); border: 1px solid rgba(86, 180, 255, 0.3);
      color: #a9dbff;
    }
    .card {
      background: var(--panel); border: 1px solid var(--border);
      border-radius: 16px; padding: 18px 20px; margin-bottom: 18px;
      backdrop-filter: blur(18px);
    }
    .toolbar { display: flex; flex-wrap: wrap; justify-content: space-between; align-items: center; gap: 12px; margin-bottom: 14px; }
    .seg-group { display: flex; flex-wrap: wrap; gap: 8px; }
    .seg-btn {
      background: rgba(255, 255, 255, 0.05); color: var(--muted);
      border: 1px solid var(--border); border-radius: 999px;
      padding: 7px 14px; font-size: 13px; font-weight: 600; cursor: pointer;
    }
    .seg-btn.active {
      background: rgba(86, 180, 255, 0.18); color: #fff;
      border-color: rgba(86, 180, 255, 0.45);
    }
    .form-row { display: flex; flex-wrap: wrap; gap: 10px; }
    input, select {
      background: rgba(9, 12, 18, 0.8); color: var(--text);
      border: 1px solid var(--border); border-radius: 10px;
      padding: 10px 14px; font-size: 14px; outline: none;
    }
    input:focus, select:focus { border-color: var(--accent); }
    .uri-input { flex: 1 1 380px; }
    .title-input { flex: 0 1 190px; }
    button {
      background: linear-gradient(135deg, #2b8aff, #56b4ff);
      color: #fff; border: none; border-radius: 10px;
      padding: 10px 18px; font-size: 14px; font-weight: 600;
      cursor: pointer; transition: opacity 0.15s;
    }
    button:hover { opacity: 0.92; }
    button.danger {
      background: rgba(248, 114, 114, 0.14); color: var(--err);
      border: 1px solid rgba(248, 114, 114, 0.3); padding: 6px 12px; font-size: 12px;
    }
    button.ghost {
      background: rgba(255, 255, 255, 0.06); color: var(--text);
      border: 1px solid var(--border); padding: 6px 12px; font-size: 12px;
    }
    .grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(330px, 1fr)); gap: 16px; }
    .item-card {
      background: rgba(16, 20, 29, 0.92); border: 1px solid var(--border);
      border-radius: 14px; overflow: hidden; display: flex; flex-direction: column;
    }
    .thumb {
      width: 100%; aspect-ratio: 16 / 9; object-fit: cover; background: #07090d;
      border-bottom: 1px solid var(--border);
    }
    .item-body { padding: 14px 16px; display: flex; flex-direction: column; gap: 10px; flex: 1; }
    .item-top { display: flex; justify-content: space-between; align-items: flex-start; gap: 8px; }
    .item-title { font-weight: 600; font-size: 15px; word-break: break-word; }
    .badge {
      font-size: 11px; padding: 3px 8px; border-radius: 999px; white-space: nowrap; font-weight: 600;
    }
    .st-queued { background: rgba(147,160,184,0.18); color: var(--muted); }
    .st-buffering { background: rgba(251,189,35,0.18); color: var(--warn); }
    .st-ready_partial { background: rgba(86,180,255,0.18); color: var(--accent); }
    .st-ready_full { background: rgba(54,211,153,0.18); color: var(--ok); }
    .st-error { background: rgba(248,114,114,0.18); color: var(--err); }
    .bar-bg { width: 100%; height: 6px; background: rgba(255,255,255,0.08); border-radius: 99px; overflow: hidden; }
    .bar-fill { height: 100%; background: linear-gradient(90deg, #3b82f6, #36d399); transition: width 0.3s; }
    .meta { font-size: 12px; color: var(--muted); display: flex; flex-wrap: wrap; gap: 10px; }
    .actions { display: flex; gap: 8px; margin-top: auto; flex-wrap: wrap; }
    .section-title { font-size: 16px; font-weight: 600; margin: 18px 0 12px; display: flex; align-items: center; gap: 10px; }
    .modal {
      display: none; position: fixed; inset: 0; background: rgba(0,0,0,0.82);
      align-items: center; justify-content: center; padding: 24px; z-index: 50;
    }
    .modal.open { display: flex; }
    .modal-box {
      max-width: 1040px; width: 100%; background: #121621; border: 1px solid var(--border);
      border-radius: 16px; padding: 18px;
    }
    .modal-box img { width: 100%; border-radius: 10px; margin-top: 10px; }
  </style>
</head>
<body>
  <div class="container">
    <header>
      <div>
        <h1>Spatial 3D Server · Photon 空间影院推流点菜大厅</h1>
        <div class="sub">RTX 5090 Dual-Preset (流畅边播档 Fast >=1.0x / 精修画质档 Quality) · Bilibili & 本地片库空间影院</div>
      </div>
      <div style="display:flex;gap:10px;align-items:center;flex-wrap:wrap;">
        <div id="authPill" class="pill">Cookie 状态检测中...</div>
        <div id="healthPill" class="pill">连接检测中...</div>
      </div>
    </header>

    <div class="card">
      <div class="toolbar">
        <div class="seg-group">
          <button type="button" class="seg-btn active" id="src-local" onclick="setSource('local')">本地文件 (Local)</button>
          <button type="button" class="seg-btn" id="src-bilibili" onclick="setSource('bilibili')">Bilibili 推荐流</button>
        </div>
        <div class="seg-group">
          <select id="qualitySelect">
            <option value="fast">流畅边播档 (Fast >=1.0x 实时)</option>
            <option value="quality">精修画质档 (Quality MLBW)</option>
          </select>
          <select id="stereoSelect">
            <option value="sbs">Full SBS 左右 3D</option>
            <option value="ou">OU 上下 3D</option>
            <option value="2d">2D 直通</option>
          </select>
        </div>
      </div>

      <form id="jobForm" class="form-row">
        <input id="uriInput" class="uri-input" type="text" placeholder="输入本地 2D 视频路径，或直接粘贴 Bilibili 分享口令 / BV号" required />
        <input id="titleInput" class="title-input" type="text" placeholder="标题（可选）" />
        <button type="submit">+ 加入 3D 点菜队列</button>
      </form>
      <div id="formMsg" class="sub" style="margin-top:8px;"></div>

      <div id="feedControls" style="display:none;margin-top:14px;padding-top:14px;border-top:1px solid var(--border);">
        <div class="toolbar" style="margin-bottom:0;">
          <div class="seg-group">
            <button type="button" class="seg-btn active" id="cat-recommend" onclick="setCategory('recommend')">个性推荐</button>
            <button type="button" class="seg-btn" id="cat-popular" onclick="setCategory('popular')">热门榜单</button>
            <button type="button" class="seg-btn" id="cat-dynamic" onclick="setCategory('dynamic')">关注动态</button>
            <button type="button" class="seg-btn" id="cat-favorite" onclick="setCategory('favorite')">稍后再看 / 收藏</button>
          </div>
          <div class="form-row">
            <input id="feedSearchInput" type="text" placeholder="搜索关键词或粘贴链接..." style="width:220px;padding:7px 12px;font-size:13px;" />
            <button type="button" class="ghost" onclick="loadFeeds(false)">搜索</button>
            <button type="button" class="ghost" onclick="loadFeeds(true)">换一批</button>
          </div>
        </div>
      </div>
    </div>

    <div id="feedSection" style="display:none;">
      <div class="section-title">
        <span id="feedHeading">在线推流点菜台</span>
        <span class="sub" id="feedSub">点击卡片即可后台静默点菜，不打断浏览</span>
      </div>
      <div id="feedsGrid" class="grid"></div>
    </div>

    <div class="section-title">
      <span>3D 渲染与空间片单队列</span>
    </div>
    <div id="itemsGrid" class="grid"></div>
  </div>

  <div id="previewModal" class="modal" onclick="if(event.target===this)this.classList.remove('open')">
    <div class="modal-box">
      <div style="display:flex;justify-content:space-between;align-items:center;">
        <strong id="modalTitle">3D 预览</strong>
        <button class="ghost" onclick="document.getElementById('previewModal').classList.remove('open')">关闭</button>
      </div>
      <img id="modalImg" src="" alt="3D preview" />
    </div>
  </div>

  <script>
    let currentSource = "local";
    let currentCategory = "recommend";
    let currentCursor = "";

    const stageLabels = {
      queued: "排队中",
      downloading: "下载中",
      weak_net_caching: "弱网全缓",
      rendering_prebuffer: "3D 预热",
      prewarmed: "▶ 3D 可播 · 后台续算",
      rendering_full: "▶ 3D 续算全片",
      ready_full: "▶ 3D 已全缓",
      error: "转换失败"
    };

    function setSource(src) {
      currentSource = src;
      ["local", "bilibili"].forEach(s => {
        document.getElementById("src-" + s).classList.toggle("active", s === src);
      });
      document.getElementById("qualitySelect").value = (src === "local") ? "quality" : "fast";
      const showFeeds = src === "bilibili";
      document.getElementById("feedControls").style.display = showFeeds ? "block" : "none";
      document.getElementById("feedSection").style.display = showFeeds ? "block" : "none";
      if (showFeeds) {
        currentCursor = "";
        loadFeeds(false);
      }
    }

    function setCategory(cat) {
      currentCategory = cat;
      ["recommend", "popular", "dynamic", "favorite"].forEach(c => {
        document.getElementById("cat-" + c).classList.toggle("active", c === cat);
      });
      currentCursor = "";
      loadFeeds(false);
    }

    async function loadHealth() {
      try {
        const r = await fetch("/api/spatial/health");
        const d = await r.json();
        const tier = d.gpu_profile ? ` · ${d.gpu_profile}` : "";
        document.getElementById("healthPill").textContent = d.conversion_error || `${d.gpu}${tier} · v${d.version}`;
        document.querySelectorAll('button[type="submit"],button[onclick^="orderFeedItem"],button[onclick^="focusItem"]')
          .forEach(btn => btn.disabled = !d.conversion_available);
      } catch (e) {
        document.getElementById("healthPill").textContent = "服务离线";
      }
    }

    async function loadAuthStatus() {
      try {
        const r = await fetch("/api/spatial/auth/status");
        const d = await r.json();
        const b = d.bilibili || {};
        const bTxt = b.logged_in ? `B站:${b.username || "已登录"}` : "B站:游客(WBI)";
        document.getElementById("authPill").textContent = bTxt;
      } catch (e) {
        document.getElementById("authPill").textContent = "Cookie 未就绪";
      }
    }

    async function loadFeeds(advanceCursor) {
      if (currentSource === "local") return;
      const q = document.getElementById("feedSearchInput").value.trim();
      const cur = advanceCursor ? (currentCursor || "2") : "";
      const url = `/api/spatial/feeds?source=${currentSource}&category=${currentCategory}&q=${encodeURIComponent(q)}&cursor=${encodeURIComponent(cur)}`;
      const grid = document.getElementById("feedsGrid");
      grid.innerHTML = `<div class="sub">正在加载 ${currentSource.toUpperCase()} 推荐流...</div>`;
      try {
        const r = await fetch(url);
        const data = await r.json();
        currentCursor = data.cursor || "";
        const items = data.items || [];
        if (!items.length) {
          grid.innerHTML = `<div class="sub">暂无推荐内容，可尝试切换分类或搜索关键词。</div>`;
          return;
        }
        grid.innerHTML = items.map(fd => `
          <div class="item-card">
            <img class="thumb" src="${fd.cover_url}" onerror="this.style.opacity=0.2" alt="cover" />
            <div class="item-body">
              <div class="item-top">
                <div class="item-title">${fd.title}</div>
                <span class="badge st-ready_partial">${fd.is_native_3d ? "VR180 直通" : "+ 点菜"}</span>
              </div>
              <div class="meta">
                <span>UP: ${fd.creator || fd.source}</span>
                <span>${Math.round(fd.duration_seconds || 0)}s · ${fd.views_text || ""}</span>
              </div>
              <div class="actions">
                <button type="button" onclick='orderFeedItem(${JSON.stringify(fd).replace(/'/g, "&#39;")})'>+ 静默点菜 (${document.getElementById("qualitySelect").value.toUpperCase()})</button>
              </div>
            </div>
          </div>
        `).join("");
      } catch (e) {
        grid.innerHTML = `<div class="sub">推荐流加载失败: ${e.message}</div>`;
      }
    }

    async function orderFeedItem(fd) {
      const msg = document.getElementById("formMsg");
      const preset = document.getElementById("qualitySelect").value;
      msg.textContent = `正在静默点菜「${fd.title}」...`;
      try {
        const res = await fetch("/api/spatial/jobs", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            source: fd.source,
            uri: fd.uri,
            title: fd.title,
            creator: fd.creator,
            cover_url: fd.cover_url,
            duration_seconds: fd.duration_seconds,
            stereo_mode: fd.suggested_stereo_mode || "sbs",
            quality_preset: preset,
            is_native_3d: !!fd.is_native_3d
          })
        });
        const body = await res.json();
        if (!res.ok) throw new Error(body.detail || "点菜失败");
        msg.textContent = `已点菜「${body.title}」· 后台下载与 3D 预热中，可继续浏览`;
        loadItems();
      } catch (err) {
        msg.textContent = "错误：" + err.message;
      }
    }

    async function focusItem(id) {
      await fetch(`/api/spatial/items/${id}/focus`, { method: "POST" });
      loadItems();
    }

    function showPreview(title, url) {
      document.getElementById("modalTitle").textContent = title;
      document.getElementById("modalImg").src = url + "?t=" + Date.now();
      document.getElementById("previewModal").classList.add("open");
    }

    async function removeItem(id) {
      await fetch(`/api/spatial/items/${id}`, { method: "DELETE" });
      loadItems();
    }

    async function loadItems() {
      const r = await fetch("/api/spatial/items?output_profile=all");
      const data = await r.json();
      const grid = document.getElementById("itemsGrid");
      if (!data.items.length) {
        grid.innerHTML = `<div class="sub">当前队列为空，可在上方浏览 B站 点菜或提交本地视频路径。</div>`;
        return;
      }
      grid.innerHTML = data.items.map(it => {
        const isDl = it.stage === "downloading" || it.stage === "weak_net_caching";
        const pct = Math.round(((isDl ? it.download_progress : it.progress) || 0) * 100);
        const playReady = it.status === "ready_partial" || it.status === "ready_full";
        const label = stageLabels[it.stage] || stageLabels[it.status] || it.status;
        return `
          <div class="item-card">
            <img class="thumb" src="${it.cover_url}" onerror="this.style.opacity=0.2" alt="cover" />
            <div class="item-body">
              <div class="item-top">
                <div class="item-title">${it.focused ? "🎯 " : ""}${it.title}</div>
                <span class="badge st-${it.status}">${label} ${pct}%</span>
              </div>
              <div class="bar-bg"><div class="bar-fill" style="width:${pct}%"></div></div>
              <div class="meta">
                <span>${it.source.toUpperCase()} · ${(it.quality_preset || "fast").toUpperCase()} · ${it.ingest_mode || "local"}</span>
                <span>${it.width}×${it.height} · ${Number(it.fps).toFixed(1)}fps · ${it.stereo_mode.toUpperCase()}</span>
                <span>已缓 ${it.buffered_seconds.toFixed(1)}s / ${it.duration_seconds.toFixed(1)}s</span>
              </div>
              ${it.error ? `<div style="color:#f87272;font-size:12px;">${it.error}</div>` : ""}
              <div class="actions">
                ${playReady ? `<a href="${it.hls_url}" target="_blank" onclick="focusItem('${it.id}')"><button class="ghost" type="button">▶ 播放 / HLS</button></a>` : ""}
                ${it.status !== "ready_full" ? `<button class="ghost" type="button" onclick="focusItem('${it.id}')">🎯 焦点优先渲染</button>` : ""}
                <button class="ghost" type="button" onclick="showPreview('${it.title} · SBS 3D', '/api/spatial/media/${it.id}/preview_sbs.png')">SBS 预览</button>
                <button class="ghost" type="button" onclick="showPreview('${it.title} · 深度图', '/api/spatial/media/${it.id}/preview_depth.png')">深度图</button>
                <button class="danger" type="button" onclick="removeItem('${it.id}')">清理缓存</button>
              </div>
            </div>
          </div>
        `;
      }).join("");
    }

    document.getElementById("jobForm").addEventListener("submit", async (ev) => {
      ev.preventDefault();
      const msg = document.getElementById("formMsg");
      msg.textContent = "正在提交任务...";
      try {
        const res = await fetch("/api/spatial/jobs", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            source: currentSource,
            uri: document.getElementById("uriInput").value.trim(),
            title: document.getElementById("titleInput").value.trim() || null,
            stereo_mode: document.getElementById("stereoSelect").value,
            quality_preset: document.getElementById("qualitySelect").value
          })
        });
        const body = await res.json();
        if (!res.ok) throw new Error(body.detail || "提交失败");
        msg.textContent = `已加入队列：${body.title} (${body.id})`;
        loadItems();
      } catch (err) {
        msg.textContent = "错误：" + err.message;
      }
    });

    loadHealth();
    loadAuthStatus();
    loadItems();
    setInterval(loadItems, 2000);
  </script>
</body>
</html>
"""
