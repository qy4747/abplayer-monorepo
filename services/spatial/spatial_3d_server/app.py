from __future__ import annotations

import dataclasses
import inspect
import io
import logging
import mimetypes
import subprocess
import threading
import time
from contextlib import asynccontextmanager
from pathlib import Path
from typing import Any, Literal
from urllib.parse import quote, urlsplit

import anyio
from PIL import Image, ImageOps
from fastapi import FastAPI, HTTPException, Query, Request
from .access import AccessGate, desktop_access, lan_peer_status
from . import bili_http
from fastapi.responses import FileResponse, HTMLResponse, Response, StreamingResponse
from fastapi.responses import JSONResponse
from starlette.concurrency import run_in_threadpool
from starlette.background import BackgroundTask
import requests as _requests
from .bilibili_media import BiliTrackExpired, _open_bili_track, bili_range_length
from .hls2d import (
    Hls2DSession,
    Hls2DSessionStore,
    Preview2DCache,
    build_hls_master_playlist,
    build_hls_media_playlist,
    parse_quality_height,
    probe_mp4_sidx_segments,
)
from .sources import (avm_identity, is_avm_path, lookup_avm_file, parse_avm_uri, registered_file,
                      remote_source, unwrap_spatial_stream_uri)

from . import __version__
from .cache_manager import CacheCapacityError, CacheRemovalError
from .config import ServerConfig, photo_model
from .dashboard import DASHBOARD_HTML
from .job_manager import EngineProtocol, SpatialJobManager
from .media_streams import MediaRead, MediaRouteError
from .models import (
    CacheUsage,
    CreateEnhanceSessionRequest,
    CreateJobRequest,
    OutputProfile,
    DeleteResponse,
    EnhanceCapabilitiesInfo,
    EnhanceSessionResponse,
    HealthResponse,
    JobMetrics,
    RetainRequest,
    SeekEnhanceSessionRequest,
    SpatialItem,
    SpatialItemsResponse,
)
from .enhance_worker import EnhanceSessionManager
from .net_diag import format_startup_banner
from .pipeline.engine import Spatial3DEngine
from .realtime import scrub_frame
from .sources import lookup_photo
from .subtitles.api import Translator, router as subtitle_router
from .subtitles.jobs import SubtitleJobs
from .subtitles.timeline import SubtitleError

logger = logging.getLogger(__name__)

MEDIA_MIME_MAP = {
    ".m3u8": "application/vnd.apple.mpegurl",
    ".ts": "video/mp2t",
    ".m4s": "video/iso.segment",
    ".mp4": "video/mp4",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".png": "image/png",
    ".vtt": "text/vtt; charset=utf-8",
    ".xml": "application/xml; charset=utf-8",
}


def _resolve_media_mime(path: Path) -> str:
    ext = path.suffix.lower()
    if ext in MEDIA_MIME_MAP:
        return MEDIA_MIME_MAP[ext]
    guessed, _ = mimetypes.guess_type(str(path))
    return guessed or "application/octet-stream"


def _fetch_bytes(urls: list[str], headers: dict[str, str], start: int, end: int) -> bytes:
    if start < 0 or not 1 <= end - start + 1 <= 1024 * 1024:
        raise MediaRouteError("HLS 索引探测范围超过限制或无效")
    requested = f"bytes={start}-{end}"
    media = _open_bili_track(urls, headers, requested)
    try:
        length = bili_range_length(requested, media.status, media.headers.get("Content-Range", ""))
        if length is None:
            raise MediaRouteError("HLS 索引探测未收到匹配的 206 Content-Range")
        buf = bytearray()
        for chunk in media.body:
            if len(chunk) > length - len(buf):
                raise MediaRouteError("HLS 索引响应超过请求范围")
            buf.extend(chunk)
            if len(buf) == length:
                return bytes(buf)
        raise MediaRouteError("HLS 索引响应不完整")
    except _requests.RequestException as exc:
        raise MediaRouteError("HLS 索引读取失败") from exc
    finally:
        media.close()


def _build_default_auth_and_feeds(cfg: ServerConfig, auth: Any = None) -> tuple[Any, Any]:
    from .online_feeds import CookieAuthManager, OnlineFeedService

    if auth is None:
        auth = CookieAuthManager(cfg.cache_dir)
    feeds = OnlineFeedService(
        auth=auth,
        cache_dir=cfg.cache_dir,
        ffmpeg_bin=cfg.ffmpeg_bin,
        ffprobe_bin=cfg.ffprobe_bin,
    )
    return auth, feeds


def create_app(
    config: ServerConfig | None = None,
    engine: EngineProtocol | None = None,
    auth_manager: Any | None = None,
    feed_service: Any | None = None,
    subtitle_translator: Translator | None = None,
    enhance_manager: EnhanceSessionManager | None = None,
) -> FastAPI:
    cfg = config or ServerConfig()
    cfg.ensure_dirs()
    if not avm_identity()[2]:
        logger.warning("Spatial has no verified AVM library binding")
    eng = engine or Spatial3DEngine(cfg)

    auth = auth_manager
    feeds = feed_service
    if auth is None or feeds is None:
        try:
            default_auth, default_feeds = _build_default_auth_and_feeds(cfg, auth)
            auth = auth or default_auth
            feeds = feeds or default_feeds
        except Exception as exc:
            logger.warning("OnlineFeedService bootstrap deferred: %s", type(exc).__name__)

    manager = SpatialJobManager(config=cfg, engine=eng, feed_service=feeds)
    enhancer = enhance_manager or EnhanceSessionManager(
        ffmpeg_bin=cfg.ffmpeg_bin,
        ffprobe_bin=cfg.ffprobe_bin,
        models_dir=cfg.models_dir,
    )

    @asynccontextmanager
    async def lifespan(_app: FastAPI):
        # Streaming proxies (sync iterators), yt-dlp resolution and feed fetches all share the anyio
        # worker pool; the default 40 tokens starve concurrent 2D/HLS playback under load.
        try:
            anyio.to_thread.current_default_thread_limiter().total_tokens = max(
                128, anyio.to_thread.current_default_thread_limiter().total_tokens
            )
        except Exception:  # pragma: no cover - limiter tuning is best-effort
            pass
        if cfg.prewarm_gpu:
            await run_in_threadpool(manager.gpu_startup_done.wait)
        logger.info("\n%s", format_startup_banner(cfg.host, cfg.port))
        # The desktop can finish a download while this server is running.
        # Keep model I/O off health polls and the scheduler's critical section.
        async def refresh_models():
            while True:
                await anyio.sleep(5)
                await run_in_threadpool(subtitles.refresh_models)
                await run_in_threadpool(manager.maybe_recover_prewarm)

        try:
            async with anyio.create_task_group() as tasks:
                tasks.start_soon(refresh_models)
                try:
                    yield
                finally:
                    tasks.cancel_scope.cancel()
        finally:
            try:
                enhancer.shutdown()
            finally:
                try:
                    subtitles.close()
                finally:
                    manager.shutdown()

    app = FastAPI(
        title="Spatial 3D Server",
        version=__version__,
        description="RTX 5090 Quality-First 2D-to-3D Progressive HLS Queue Server for Meta Quest 3",
        lifespan=lifespan,
    )
    app.state.config = cfg
    app.state.engine = eng
    app.state.auth = auth
    app.state.feeds = feeds
    app.state.manager = manager
    app.state.enhancer = enhancer
    preview_2d_cache = Preview2DCache(cfg.cache_dir, index=manager)
    hls2d_store = Hls2DSessionStore()
    app.state.preview_2d_cache = preview_2d_cache
    app.state.hls2d_store = hls2d_store

    def _get_auth_and_feeds() -> tuple[Any, Any]:
        if app.state.auth is None or app.state.feeds is None:
            a, f = _build_default_auth_and_feeds(cfg, app.state.auth)
            app.state.auth = app.state.auth or a
            app.state.feeds = app.state.feeds or f
            manager.feed_service = app.state.feeds
        return app.state.auth, app.state.feeds

    subtitles = SubtitleJobs(
        cfg, _get_auth_and_feeds, manager.wake_gpu, manager.link_full_online_source,
        bilingual=subtitle_translator is not None,
    )
    manager.set_idle_gpu_work(subtitles.run_idle)
    app.state.subtitles = subtitles
    app.include_router(subtitle_router(subtitles, subtitle_translator))

    @app.exception_handler(SubtitleError)
    async def subtitle_error(request: Request, exc: SubtitleError):
        return JSONResponse({"detail": {"code": exc.code, "message": str(exc)}}, status_code=exc.http)

    app.add_middleware(AccessGate, port=lambda: cfg.port, token=desktop_access)

    photo_busy = False
    photo_released: anyio.Event | None = None
    photo_waiters = 0
    max_photo_upload_bytes = 24 * 1024 * 1024

    def _open_photo_image(source: Path | io.BytesIO, max_edge: int) -> Image.Image:
        try:
            with Image.open(source, formats=("JPEG", "PNG", "WEBP", "BMP")) as src:
                if src.width * src.height > 64_000_000 or min(src.size) < 64:
                    raise HTTPException(413, "图片尺寸不适合立体转换")
                src.thumbnail((max_edge, max_edge), Image.Resampling.LANCZOS)
                image = ImageOps.exif_transpose(src).convert("RGB")
                if min(image.size) < 64:
                    raise HTTPException(413, "图片过窄")
                return image
        except HTTPException:
            raise
        except (ValueError, OSError, SyntaxError, Image.DecompressionBombError):
            raise HTTPException(422, "图片损坏或格式不支持") from None

    def _prepare_photo_image(photo_id: int, library: str, max_edge: int) -> tuple[Path, Image.Image]:
        path = lookup_photo(photo_id, library)
        if not path:
            raise HTTPException(404, "请刷新图片文件夹")
        return path, _open_photo_image(path, max_edge)

    def _prepare_uploaded_image(raw: bytes, max_edge: int) -> Image.Image:
        if not raw:
            raise HTTPException(422, "图片为空")
        if len(raw) > max_photo_upload_bytes:
            raise HTTPException(413, "图片体积超过 24 MB 限制")
        return _open_photo_image(io.BytesIO(raw), max_edge)

    def _render_image_sbs(image: Image.Image) -> tuple[bytes, str]:
        try:
            model = photo_model()
            # Verify local photo weights BEFORE preempting an active background video job
            # so missing models return 424 without interrupting ongoing video conversion.
            if getattr(eng.photo_sbs, "__func__", None) is Spatial3DEngine.photo_sbs:
                eng.ensure_photo_assets_ready(model)
            with manager.preempt_for_photo():
                pair = eng.photo_sbs(image, model)
        except FileNotFoundError:
            raise HTTPException(424, "请在电脑端下载所选图片模型") from None
        except Exception:
            logger.exception("Photo stereo synthesis failed")
            raise HTTPException(503, "PC 3D 转换不可用，请检查显卡和模型") from None
        if pair is None:
            raise HTTPException(429, "PC 3D 正忙")
        out = io.BytesIO()
        pair.save(out, "JPEG", quality=95, subsampling=0)
        return out.getvalue(), model

    def _render_photo_sbs(photo_id: int, library: str, path: Path, image: Image.Image) -> tuple[bytes, str]:
        body, model = _render_image_sbs(image)
        if lookup_photo(photo_id, library) != path:
            raise HTTPException(404, "图片已更改或共享已取消")
        return body, model

    async def _run_serialized_photo_sbs(request: Request, max_edge: int, prepare_and_render):
        nonlocal photo_busy, photo_released, photo_waiters
        if not 64 <= max_edge <= 4096:
            raise HTTPException(422, "单眼图片长边应在 64 到 4096 像素之间")
        if photo_busy and photo_waiters >= 32:
            raise HTTPException(429, "正在处理另一张图片")
        photo_waiters += 1
        acquired = False
        try:
            while True:
                if await request.is_disconnected():
                    return Response(status_code=499)
                if not photo_busy:
                    photo_busy = True
                    photo_released = anyio.Event()
                    acquired = True
                    break
                wait_event = photo_released
                with anyio.move_on_after(0.05):
                    if wait_event is not None:
                        await wait_event.wait()
            photo_waiters -= 1
            result = await prepare_and_render()
            if result is None:
                return Response(status_code=499)
            body, model = result
            return Response(body, media_type="image/jpeg",
                            headers={"Cache-Control": "private, no-store", "X-Photo-Model": model})
        finally:
            if not acquired:
                photo_waiters -= 1
            else:
                photo_busy = False
                done_event = photo_released
                photo_released = None
                if done_event is not None:
                    done_event.set()

    @app.get("/api/spatial/photos/{photo_id}")
    async def stereo_photo(photo_id: int, library: str, request: Request,
                           max_edge: int = 2048):
        async def _work():
            path, image = await run_in_threadpool(_prepare_photo_image, photo_id, library, max_edge)
            if await request.is_disconnected():
                return None
            return await run_in_threadpool(_render_photo_sbs, photo_id, library, path, image)

        return await _run_serialized_photo_sbs(request, max_edge, _work)

    @app.post("/api/spatial/photos/render")
    async def stereo_photo_render(request: Request, max_edge: int = 2048):
        if not 64 <= max_edge <= 4096:
            raise HTTPException(422, "单眼图片长边应在 64 到 4096 像素之间")
        content_length = request.headers.get("content-length")
        if content_length:
            try:
                if int(content_length) > max_photo_upload_bytes:
                    raise HTTPException(413, "图片体积超过 24 MB 限制")
            except ValueError:
                raise HTTPException(400, "无效的 Content-Length") from None
        buf = bytearray()
        async for chunk in request.stream():
            buf.extend(chunk)
            if len(buf) > max_photo_upload_bytes:
                raise HTTPException(413, "图片体积超过 24 MB 限制")
        raw = bytes(buf)
        if not raw:
            raise HTTPException(422, "图片为空")

        async def _work():
            image = await run_in_threadpool(_prepare_uploaded_image, raw, max_edge)
            if await request.is_disconnected():
                return None
            return await run_in_threadpool(_render_image_sbs, image)

        return await _run_serialized_photo_sbs(request, max_edge, _work)

    @app.exception_handler(bili_http.BlockedURL)
    async def blocked_url(request: Request, exc: bili_http.BlockedURL):
        return JSONResponse({"detail": str(exc)}, status_code=403)

    def stream_source(uri):
        unwrapped, hint = unwrap_spatial_stream_uri(uri, cfg.cache_dir)
        path = Path(unwrapped)
        if path.is_absolute():
            if not (manager.registered_source(path) or is_avm_path(path)) or not registered_file(path):
                raise HTTPException(403, "未登记的媒体文件")
        elif not parse_avm_uri(unwrapped):
            remote_source(unwrapped)
        return unwrapped, hint

    @app.get("/", response_class=HTMLResponse)
    async def web_dashboard() -> HTMLResponse:
        return HTMLResponse(content=DASHBOARD_HTML)

    @app.get("/api/spatial/health", response_model=HealthResponse)
    def health(request: Request) -> HealthResponse:
        # Re-check the one metadata row in a worker so an AVM replacement is visible.
        db_path, library_id, library_match = avm_identity()
        alive = manager.worker_alive
        peer_ip, peer_active, peer_seen = ("", False, False)
        if getattr(request.state, "is_local", False):
            peer_ip, peer_active, peer_seen = lan_peer_status()
        return HealthResponse(
            conversion_available=not cfg.conversion_error,
            conversion_error=cfg.conversion_error,
            ok=alive and manager.engine_state != "error",
            worker_alive=alive,
            engine_state=manager.engine_state if alive else "error",
            gpu=eng.gpu_name,
            gpu_profile=getattr(eng, "gpu_profile_label", ""),
            version=__version__,
            pipeline=eng.pipeline_description,
            avm_db_path=db_path,
            avm_library_id=library_id,
            avm_library_match=library_match,
            capabilities=subtitles.selection.capabilities,
            enhance=EnhanceCapabilitiesInfo(**enhancer.capabilities().to_dict()),
            lan_peer_ip=peer_ip,
            lan_peer_active=peer_active,
            lan_peer_seen=peer_seen,
        )

    @app.get("/api/spatial/items", response_model=SpatialItemsResponse)
    async def list_items(output_profile: OutputProfile | Literal["all"] = "quest") -> SpatialItemsResponse:
        # Old Quest clients don't supply a profile and cannot safely play Space Pro
        # outputs. The desktop queue and management dashboard opt in to both.
        return SpatialItemsResponse(
            items=[item for item in manager.list_items()
                   if output_profile == "all" or item.output_profile == output_profile],
            cache=CacheUsage(**manager.cache.usage_summary(manager.used_bytes)),
        )

    @app.post("/api/spatial/items/{item_id}/retain", response_model=SpatialItem)
    async def retain_item(item_id: str, request: RetainRequest) -> SpatialItem:
        try:
            item = await run_in_threadpool(manager.retain_job, item_id, request.retained)
        except OSError as exc:
            raise HTTPException(status_code=500, detail="缓存保留设置写入失败") from exc
        if item is None:
            raise HTTPException(status_code=404, detail=f"Spatial item not found: {item_id}")
        return item

    @app.get("/api/spatial/items/{item_id}/status", response_model=SpatialItem)
    def item_status(item_id: str) -> SpatialItem:
        item = manager.get_item(item_id)
        if item is None:
            raise HTTPException(status_code=404, detail=f"Spatial item not found: {item_id}")
        return item

    @app.get("/api/spatial/items/{item_id}/metrics", response_model=JobMetrics)
    def item_metrics(item_id: str) -> JobMetrics:
        metrics = manager.get_metrics(item_id)
        if metrics is None:
            raise HTTPException(status_code=404, detail=f"Spatial item not found: {item_id}")
        return metrics

    @app.post("/api/spatial/items/{item_id}/focus", response_model=SpatialItem)
    def focus_item(item_id: str) -> SpatialItem:
        item = manager.focus_job(item_id)
        if item is None:
            raise HTTPException(status_code=404, detail=f"Spatial item not found: {item_id}")
        return item

    @app.get("/api/spatial/lookup")
    def lookup_item_by_uri(uri: str = Query(...), library_id: str = "",
                           output_profile: OutputProfile = "quest") -> dict[str, Any]:
        """Check if a 2D video URI (AVM 8770 ticket, Bilibili, YouTube, stream2d, or local path) has an active or ready 3D job."""
        try:
            item = manager.find_job_by_uri(uri, library_id=library_id, output_profile=output_profile)
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc
        return {
            "found": item is not None,
            "playable_3d": bool(item is not None and item.status in {"ready_partial", "ready_full"} and item.hls_url),
            "item": item.model_dump() if item is not None else None,
        }

    @app.get("/api/spatial/stream2d")
    async def stream_2d_video(
        request: Request,
        uri: str = Query(...),
        source: str = Query(default="auto"),
        quality: str = Query(default=""),
        max_height: int | None = Query(default=None),
        output_profile: OutputProfile = "quest",
    ) -> Response:
        """
        Universal 2D video stream endpoint for playing local/AVM/Bilibili/YouTube videos in 2D
        with quality selection (`quality` / `max_height`) and seekable cache support.
        """
        eff_max_height = parse_quality_height(quality, max_height)

        # 1. Local resolution (AVM SQLite, disk probes, job-manager lock) runs off the event loop so a
        #    slow disk or a busy job lock never stalls other in-flight 2D/HLS/3D streams.
        def _resolve_local() -> tuple[str, str, Path | None, Path | None, int]:
            unwrapped_, hint_src_ = stream_source(uri)
            avm_key = parse_avm_uri(unwrapped_)
            if avm_key:
                file = lookup_avm_file(avm_key)
                if file is None:
                    raise HTTPException(status_code=404, detail=f"找不到 AVM 原文件：{avm_key.uri}")
                return unwrapped_, hint_src_ or "", file.path, None, 0
            local_cand_ = Path(unwrapped_)
            if local_cand_.is_absolute():
                return unwrapped_, hint_src_ or "", local_cand_, None, 0
            existing_ = manager.find_job_by_uri(unwrapped_, output_profile=output_profile)
            if existing_ is not None:
                jdir_ = manager.touch_media(existing_.id)
                if jdir_ is not None:
                    for fname in ("source_full.mp4", "source.mp4"):
                        cached_mp4_ = jdir_ / fname
                        if registered_file(cached_mp4_) and jdir_.resolve() == cfg.cache_dir.resolve() / existing_.id:
                            return unwrapped_, hint_src_ or "", None, cached_mp4_, int(existing_.height or 0)
            return unwrapped_, hint_src_ or "", None, None, 0

        unwrapped, hint_src, direct_file, local_job_mp4, local_job_height = await run_in_threadpool(_resolve_local)
        eff_source = source if source != "auto" else (hint_src or "auto")
        if direct_file is not None:
            return FileResponse(
                path=direct_file,
                media_type=_resolve_media_mime(direct_file),
                headers={"Accept-Ranges": "bytes"},
            )

        # Prefer local cached source_full.mp4 whenever auto quality is used or it already satisfies
        # the requested quality ceiling (avoiding unnecessary remote YouTube/Bilibili fetches).
        if local_job_mp4 is not None and (
            eff_max_height is None or local_job_height >= eff_max_height or (local_job_height <= 0 and eff_max_height <= 1080)
        ):
            local_headers = {"Accept-Ranges": "bytes"}
            if local_job_height > 0:
                local_headers["X-Spatial-Quality-Height"] = str(local_job_height)
            return FileResponse(
                path=local_job_mp4,
                media_type="video/mp4",
                headers=local_headers,
            )

        # 2. Proxy remote Bilibili / YouTube / HTTP 2D stream with quality selection & Range support
        _, feeds_obj = _get_auth_and_feeds()
        try:
            kwargs: dict[str, Any] = {}
            if "range" in request.headers:
                kwargs["range_header"] = request.headers["range"]
            if eff_max_height is not None:
                kwargs["max_height"] = eff_max_height
            sig = inspect.signature(feeds_obj.resolve_2d_stream_info)
            if "preview_cache" in sig.parameters:
                kwargs["preview_cache"] = preview_2d_cache
            if "max_height" not in sig.parameters:
                kwargs.pop("max_height", None)
            info = await run_in_threadpool(feeds_obj.resolve_2d_stream_info, source=eff_source, uri=unwrapped, **kwargs)
        except MediaRouteError as exc:
            if local_job_mp4 is not None and local_job_mp4.is_file():
                return FileResponse(path=local_job_mp4, media_type="video/mp4", headers={"Accept-Ranges": "bytes"})
            raise HTTPException(status_code=502, detail=str(exc)) from exc
        except Exception as exc:
            if local_job_mp4 is not None and local_job_mp4.is_file():
                return FileResponse(path=local_job_mp4, media_type="video/mp4", headers={"Accept-Ranges": "bytes"})
            raise HTTPException(status_code=404, detail=str(exc)) from exc

        cached_path = info.get("cached_path")
        if (cached_path is not None and registered_file(Path(cached_path))
                and Path(cached_path).parent == preview_2d_cache.root.resolve()):
            q_headers = {"Accept-Ranges": "bytes"}
            if info.get("quality_height"):
                q_headers["X-Spatial-Quality-Height"] = str(info["quality_height"])
            if info.get("quality_label"):
                q_headers["X-Spatial-Quality-Label"] = str(info["quality_label"])
            if info.get("quality_codec"):
                q_headers["X-Spatial-Quality-Codec"] = str(info["quality_codec"])
            return FileResponse(path=Path(cached_path), media_type="video/mp4", headers=q_headers)

        selected = info.get("response")
        if selected is not None:
            return StreamingResponse(selected.body, status_code=selected.status, headers=selected.headers,
                                     background=BackgroundTask(selected.close))

        req_headers = dict(info.get("headers") or {})
        if "range" in request.headers:
            req_headers["Range"] = request.headers["range"]

        try:
            upstream = await run_in_threadpool(
                bili_http.get, info["stream_url"], headers=req_headers, stream=True, timeout=20.0,
            )
        except _requests.RequestException:
            raise HTTPException(status_code=502, detail="上游媒体连接失败") from None
        resp_headers: dict[str, str] = {"Accept-Ranges": "bytes"}
        for h_key in ("Content-Length", "Content-Range", "Content-Type"):
            if h_key in upstream.headers:
                resp_headers[h_key] = upstream.headers[h_key]
        media_type = upstream.headers.get("Content-Type") or "video/mp4"

        def _iter_upstream():
            try:
                for chunk in upstream.iter_content(chunk_size=131072):
                    if chunk:
                        yield chunk
            finally:
                upstream.close()

        return StreamingResponse(
            _iter_upstream(),
            status_code=upstream.status_code,
            media_type=media_type,
            headers=resp_headers,
        )

    @app.get("/api/spatial/stream2d/qualities")
    async def stream_2d_qualities(
        uri: str = Query(...),
        source: str = Query(default="auto"),
    ) -> dict[str, Any]:
        """List available 2D quality tiers with ready-to-use `stream_url` and `hls_url` for UI switcher."""
        unwrapped, hint_src = await run_in_threadpool(stream_source, uri)
        eff_source = source if source != "auto" else (hint_src or "auto")
        _, feeds_obj = _get_auth_and_feeds()
        try:
            data = await run_in_threadpool(feeds_obj.list_2d_qualities, source=eff_source, uri=unwrapped)
        except MediaRouteError as exc:
            raise HTTPException(status_code=502, detail=str(exc)) from exc
        except Exception as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc

        src = data.get("source") or eff_source
        canon = data.get("uri") or unwrapped
        q_uri = quote(str(canon), safe="")
        q_src = quote(str(src), safe="")
        for item in data.get("qualities") or []:
            h = int(item.get("height") or 0)
            suffix = f"&max_height={h}" if h > 0 else ""
            item["stream_url"] = f"/api/spatial/stream2d?source={q_src}&uri={q_uri}{suffix}"
            item["hls_url"] = f"/api/spatial/stream2d.m3u8?source={q_src}&uri={q_uri}{suffix}"
        return data

    def _build_hls2d_session(
        feeds_obj: Any, source: str, uri: str, max_height: int | None, previous: Hls2DSession | None = None,
    ) -> Hls2DSession:
        auth_gen = hls2d_store.generation
        if previous is None:
            cached = hls2d_store.get_by_key(source, uri, max_height)
            if cached is not None:
                return cached

        refresh = {"force_refresh": True} if previous else {}
        plan = feeds_obj.resolve_2d_hls_tracks(source=source, uri=uri, max_height=max_height, **refresh)
        src = plan["source"]
        if src != "bilibili":
            raise MediaRouteError("仅支持 B站 2D HLS 播放")
        headers = dict(plan.get("headers") or {})
        proxies = plan.get("proxies")
        origin = str(plan.get("origin") or "")
        allowed_origins = plan.get("allowed_origins")
        video_urls = list(plan.get("video_urls") or [])
        audio_urls = list(plan.get("audio_urls") or [])
        if not video_urls:
            raise MediaRouteError("未找到可用的 HLS 2D 视频轨")

        v_probe = probe_mp4_sidx_segments(
            lambda s, e: _fetch_bytes(video_urls, headers, s, e),
            init_range=plan.get("video_init_range"),
            index_range=plan.get("video_index_range"),
        )
        if not v_probe:
            raise MediaRouteError("视频轨缺少 sidx 分片索引，无法生成零转码 HLS")
        (v_init_start, v_init_len), v_segs = v_probe

        sid = previous.sid if previous else hls2d_store.new_sid()
        base = f"/api/spatial/hls2d/{sid}"
        video_m3u8 = build_hls_media_playlist(f"{base}/video.m4s", v_init_start, v_init_len, v_segs)

        audio_m3u8: str | None = None
        if audio_urls:
            a_probe = probe_mp4_sidx_segments(
                lambda s, e: _fetch_bytes(audio_urls, headers, s, e),
                init_range=plan.get("audio_init_range"),
                index_range=plan.get("audio_index_range"),
            )
            if not a_probe:
                raise MediaRouteError("音频轨缺少 sidx 分片索引，请使用 stream2d 播放")
            (a_init_start, a_init_len), a_segs = a_probe
            audio_m3u8 = build_hls_media_playlist(f"{base}/audio.m4s", a_init_start, a_init_len, a_segs)

        if previous is not None:
            # Players keep the original byte ranges. Both refreshed indexes must describe the same segments.
            if (video_m3u8, audio_m3u8) != (previous.video_m3u8, previous.audio_m3u8):
                hls2d_store.invalidate(sid)
                raise MediaRouteError("刷新后的分片索引已变化，请重新打开播放列表")
            previous.video_urls = video_urls
            previous.audio_urls = audio_urls
            previous.headers = headers
            return previous

        master_m3u8 = build_hls_master_playlist(
            video_playlist_uri=f"{base}/video.m3u8",
            bandwidth=int(plan.get("bandwidth") or 2500000),
            width=int(plan.get("width") or 0),
            height=int(plan.get("height") or 0),
            fps=float(plan.get("fps") or 0.0) or None,
            video_codecs=str(plan.get("video_codecs") or ""),
            audio_playlist_uri=f"{base}/audio.m3u8" if audio_m3u8 else None,
            audio_codecs=str(plan.get("audio_codecs") or ""),
        )
        session = Hls2DSession(
            sid=sid,
            source=src,
            uri=plan.get("uri") or uri,
            height=int(plan.get("height") or 0),
            label=str(plan.get("label") or ""),
            codec=str(plan.get("codec") or ""),
            master_m3u8=master_m3u8,
            video_m3u8=video_m3u8,
            audio_m3u8=audio_m3u8,
            video_urls=video_urls,
            audio_urls=audio_urls,
            headers=headers,
            proxies=proxies,
            allowed_origins=allowed_origins,
            origin=origin,
        )
        stored = hls2d_store.put((source, uri, max_height), session, expected_generation=auth_gen)
        if stored is None:
            raise MediaRouteError("登录状态已变更，请重新加载播放列表")
        return stored

    @app.get("/api/spatial/stream2d.m3u8")
    async def stream_2d_hls_master(
        uri: str = Query(...),
        source: str = Query(default="auto"),
        quality: str = Query(default=""),
        max_height: int | None = Query(default=None),
    ) -> Response:
        """Zero-transcode HLS v7 fMP4 master playlist for instant-start, full-seek 1080P/2K/4K 2D playback."""
        unwrapped, hint_src = await run_in_threadpool(stream_source, uri)
        eff_source = source if source != "auto" else (hint_src or "auto")
        eff_max_height = parse_quality_height(quality, max_height)
        _, feeds_obj = _get_auth_and_feeds()
        try:
            session = await run_in_threadpool(_build_hls2d_session, feeds_obj, eff_source, unwrapped, eff_max_height)
        except MediaRouteError as exc:
            raise HTTPException(status_code=502, detail=str(exc)) from exc
        except Exception as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc

        return Response(
            content=session.master_m3u8.encode("utf-8"),
            media_type="application/vnd.apple.mpegurl",
            headers={
                "Cache-Control": "no-cache",
                "X-Spatial-Quality-Height": str(session.height),
                "X-Spatial-Quality-Label": session.label,
                "X-Spatial-Quality-Codec": session.codec,
            },
        )

    def _open_hls2d_asset(session: Hls2DSession, asset_name: str, rng: str | None) -> MediaRead:
        track = "video_urls" if asset_name == "video.m4s" else "audio_urls"
        with session.refresh_lock:
            urls, headers = getattr(session, track), session.headers
        if not urls:
            raise HTTPException(status_code=404, detail="Track not found")
        try:
            return _open_bili_track(urls, headers, rng)
        except BiliTrackExpired:
            pass

        with session.refresh_lock:
            if urls is getattr(session, track):
                _, feeds_obj = _get_auth_and_feeds()
                _build_hls2d_session(feeds_obj, session.source, session.uri, session.height or None, previous=session)
            urls, headers = getattr(session, track), session.headers
        return _open_bili_track(urls, headers, rng)

    @app.get("/api/spatial/hls2d/{sid}/{asset_name}")
    async def stream_2d_hls_asset(sid: str, asset_name: str, request: Request) -> Response:
        if asset_name not in {"video.m3u8", "audio.m3u8", "video.m4s", "audio.m4s"}:
            raise HTTPException(404, "Unknown 2D HLS asset")
        session = hls2d_store.get(sid)
        if session is None:
            raise HTTPException(status_code=404, detail="2D HLS session expired")

        if asset_name == "video.m3u8":
            return Response(
                content=session.video_m3u8.encode("utf-8"),
                media_type="application/vnd.apple.mpegurl",
                headers={"Cache-Control": "no-cache"},
            )
        if asset_name == "audio.m3u8":
            if not session.audio_m3u8:
                raise HTTPException(status_code=404, detail="No separate audio playlist")
            return Response(
                content=session.audio_m3u8.encode("utf-8"),
                media_type="application/vnd.apple.mpegurl",
                headers={"Cache-Control": "no-cache"},
            )
        if asset_name in {"video.m4s", "audio.m4s"}:
            try:
                media = await run_in_threadpool(_open_hls2d_asset, session, asset_name, request.headers.get("range"))
            except MediaRouteError as exc:
                raise HTTPException(status_code=502, detail=str(exc)) from exc
            return StreamingResponse(
                media.body,
                status_code=media.status,
                headers=media.headers,
                background=BackgroundTask(media.close),
            )
        raise HTTPException(status_code=404, detail="Unknown 2D HLS asset")

    @app.post("/api/spatial/jobs", response_model=SpatialItem)
    async def create_job(req: CreateJobRequest, request: Request) -> SpatialItem:
        if not request.state.is_local:
            inner, _ = unwrap_spatial_stream_uri(req.uri)
            req = req.model_copy(update={"uri": remote_source(inner)})
        if cfg.conversion_error:
            raise HTTPException(status_code=503, detail=cfg.conversion_error)
        if manager.feed_service is None:
            try:
                _get_auth_and_feeds()
            except Exception:
                pass
        try:
            return await run_in_threadpool(manager.create_job, req)
        except bili_http.BlockedURL:
            raise
        except CacheCapacityError as exc:
            raise HTTPException(status_code=507, detail={
                "code": "cache_quota_exceeded",
                "message": str(exc),
                "used_bytes": exc.used,
                "limit_bytes": exc.limit,
                "reserve_bytes": exc.reserve,
                "disk_constrained": exc.disk_constrained,
                "disk_free_bytes": exc.disk_free,
            }) from exc
        except FileNotFoundError as exc:
            raise HTTPException(status_code=404, detail=str(exc)) from exc
        except NotImplementedError as exc:
            raise HTTPException(status_code=501, detail=str(exc)) from exc
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc

    @app.post("/api/spatial/items/{item_id}/cancel", response_model=DeleteResponse)
    async def cancel_item(item_id: str) -> DeleteResponse:
        try:
            removed = await run_in_threadpool(manager.delete_job, item_id)
        except CacheRemovalError as exc:
            raise HTTPException(status_code=409, detail=str(exc)) from exc
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc
        if not removed:
            raise HTTPException(status_code=404, detail=f"Spatial item not found: {item_id}")
        return DeleteResponse(ok=True)

    @app.post("/api/spatial/cache/clear-unretained")
    async def clear_unretained_cache(request: Request,
                                     output_profile: OutputProfile | Literal["all"] = "quest") -> dict[str, Any]:
        local = bool(getattr(request.state, "is_local", False))
        if output_profile == "all" and not local:
            raise HTTPException(403, "仅桌面端可以同时清理多个平台的缓存")
        # Preserve the legacy local single-platform command, while a scoped
        # headset action never discards another player's shared 2D stream.
        legacy = (local and "output_profile" not in request.query_params
                  and all(item.output_profile == "quest" for item in manager.list_items()))
        result = await run_in_threadpool(manager.clear_unretained, None if output_profile == "all" else output_profile)
        removed_preview2d = []
        if output_profile == "all" or legacy:
            removed_preview2d = await run_in_threadpool(preview_2d_cache.clear_all)
            hls2d_store.clear()
            result["freed_bytes"] += manager.previews_removed(removed_preview2d)
        return {
            "ok": not result["failed"],
            **result,
            "removed_count": len(result["removed"]),
            "removed_preview2d": removed_preview2d,
            "removed_preview2d_count": len(removed_preview2d),
            "cache": manager.cache.usage_summary(manager.used_bytes),
        }

    @app.delete("/api/spatial/items/{item_id}", response_model=DeleteResponse)
    async def delete_item(item_id: str) -> DeleteResponse:
        try:
            removed = await run_in_threadpool(manager.delete_job, item_id)
        except CacheRemovalError as exc:
            raise HTTPException(status_code=409, detail=str(exc)) from exc
        except ValueError as exc:
            raise HTTPException(status_code=400, detail=str(exc)) from exc
        if not removed:
            raise HTTPException(status_code=404, detail=f"Spatial item not found: {item_id}")
        return DeleteResponse(ok=True)

    @app.get("/api/spatial/feeds")
    def get_feeds(
        source: str = Query(default="bilibili"),
        category: str = Query(default="recommend"),
        q: str = Query(default=""),
        query: str = Query(default=""),
        cursor: str = Query(default=""),
        rid: str = Query(default=""),
    ) -> dict[str, Any]:
        src = source.strip().lower()
        if src != "bilibili":
            raise HTTPException(status_code=400, detail=f"Unsupported feed source: {source}")
        auth_obj, feeds_obj = _get_auth_and_feeds()
        search_q = (q or query or "").strip()
        rid_clean = (rid or "").strip()
        feed_kwargs: dict[str, Any] = {"source": src, "category": category, "query": search_q, "cursor": cursor}
        sig = inspect.signature(feeds_obj.fetch_feed)
        if "rid" in sig.parameters or any(p.kind == inspect.Parameter.VAR_KEYWORD for p in sig.parameters.values()):
            feed_kwargs["rid"] = rid_clean
        raw_page = feeds_obj.fetch_feed(**feed_kwargs)
        if dataclasses.is_dataclass(raw_page):
            page = dataclasses.asdict(raw_page)
        elif hasattr(raw_page, "model_dump"):
            page = raw_page.model_dump()
        elif isinstance(raw_page, dict):
            page = dict(raw_page)
        else:
            page = {"items": list(raw_page or [])}

        auth_st = auth_obj.get_status().get(src, {}) if auth_obj is not None else {}
        auth_active = bool(page.get("auth_active", page.get("authActive", auth_st.get("logged_in", False))))
        auth_user = str(page.get("auth_user", page.get("authUser", auth_st.get("username", ""))) or "")

        page.setdefault("source", src)
        page.setdefault("category", category)
        if rid_clean:
            page.setdefault("rid", rid_clean)
        page.setdefault("cursor", str(page.get("next_cursor", cursor) or ""))
        page["auth_active"] = auth_active
        page["authActive"] = auth_active
        page["auth_user"] = auth_user
        page["authUser"] = auth_user
        page.setdefault("items", [])
        return page

    @app.get("/api/spatial/proxy/image")
    def proxy_image(
        url: str = Query(...),
        source: str = Query(default="auto"),
    ) -> Response:
        _, feeds_obj = _get_auth_and_feeds()
        bili_http.checked_url(url)
        img_bytes, content_type = feeds_obj.proxy_image(url=url, source=source)
        return Response(
            content=img_bytes,
            media_type=content_type or "image/jpeg",
            headers={"Cache-Control": "public, max-age=86400"},
        )

    @app.get("/api/spatial/auth/status")
    def auth_status() -> dict[str, Any]:
        auth_obj, _ = _get_auth_and_feeds()
        status = auth_obj.get_status()
        status["extension_dir"] = str((cfg.root_dir / "browser-extension").resolve())
        return status

    @app.post("/api/spatial/auth/clear")
    def auth_clear() -> dict[str, Any]:
        auth_obj, feeds_obj = _get_auth_and_feeds()
        try:
            status = auth_obj.clear_cookies()
        except OSError:
            raise HTTPException(status_code=500, detail="部分登录态文件清除失败，请重试") from None
        finally:
            hls2d_store.clear()
            if hasattr(feeds_obj, "clear_auth_cache"):
                feeds_obj.clear_auth_cache()
        return {"ok": True, **status}

    @app.post("/api/spatial/auth/bilibili/qr/start")
    def bilibili_qr_start() -> dict[str, Any]:
        auth_obj, _ = _get_auth_and_feeds()
        return auth_obj.start_bilibili_qr()

    @app.get("/api/spatial/auth/bilibili/qr/poll")
    def bilibili_qr_poll(qrcode_key: str = Query(...)) -> dict[str, Any]:
        auth_obj, feeds_obj = _get_auth_and_feeds()
        res = auth_obj.poll_bilibili_qr(qrcode_key)
        if isinstance(res, dict) and (res.get("status") == "confirmed" or res.get("logged_in") is True):
            hls2d_store.clear()
            if hasattr(feeds_obj, "clear_auth_cache"):
                feeds_obj.clear_auth_cache()
        return res

    @app.post("/api/spatial/auth/cookies")
    async def auth_cookies(request: Request) -> dict[str, Any]:
        auth_obj, feeds_obj = _get_auth_and_feeds()
        body: dict[str, Any] = {}
        try:
            raw = await request.body()
            if raw:
                body = await request.json()
        except Exception:
            raise HTTPException(status_code=400, detail="登录请求格式错误") from None
        if not isinstance(body, dict):
            raise HTTPException(status_code=400, detail="登录请求格式错误")

        cookies_txt = body.get("cookies_txt") or body.get("cookies")
        source = body.get("source")
        if ("cookies_txt" in body or "cookies" in body) and not (source and cookies_txt):
            raise HTTPException(status_code=400, detail="缺少来源或登录态")
        if str(source or "").strip().lower() == "youtube":
            raise HTTPException(status_code=400, detail="YouTube 支持已移除，仅支持同步 B站 登录态")
        if cookies_txt and source:
            try:
                verify_online = bool(body.get("verify_online", True))
                sig = inspect.signature(auth_obj.import_cookies_txt)
                if "verify_online" in sig.parameters:
                    res = await run_in_threadpool(
                        auth_obj.import_cookies_txt,
                        source=str(source),
                        cookies_txt=str(cookies_txt),
                        verify_online=verify_online,
                    )
                else:
                    res = await run_in_threadpool(auth_obj.import_cookies_txt, source=str(source), cookies_txt=str(cookies_txt))
            except ValueError as exc:
                raise HTTPException(status_code=400, detail=str(exc)) from None
            except OSError:
                raise HTTPException(status_code=500, detail="无法安全保存登录态") from None
        else:
            raise HTTPException(status_code=400, detail="请扫码或导入 B 站 cookies")

        hls2d_store.clear()
        status = await run_in_threadpool(auth_obj.get_status)
        if isinstance(res, dict):
            out = dict(status)
            for key, val in res.items():
                if key != "bilibili":
                    out[key] = val
            out.setdefault("ok", True)
            return out
        return {"ok": True, **status}

    preview_slots = threading.BoundedSemaphore(2)

    @app.get("/api/spatial/media/{item_id}/realtime/preview.jpg")
    def realtime_preview(item_id: str, ms: int = Query(ge=0)) -> Response:
        source = manager.preview_source(item_id, ms)
        if not source:
            raise HTTPException(404, "Preview unavailable")
        if not preview_slots.acquire(blocking=False):
            raise HTTPException(429, "Preview busy")
        try:
            video = registered_file(source[0])
            if not video:
                raise HTTPException(404, "Preview unavailable")
            data = scrub_frame(cfg.ffmpeg_bin, video, source[1], source[2])
            return Response(data, media_type="image/jpeg", headers={"Cache-Control": "no-store"})
        except (OSError, ValueError, subprocess.SubprocessError):
            raise HTTPException(503, "Preview unavailable") from None
        finally:
            preview_slots.release()

    @app.get("/api/spatial/media/{item_id}/realtime/index.m3u8")
    def realtime_playlist(item_id: str) -> Response:
        timeline = manager.realtime_timeline(item_id)
        if not timeline:
            raise HTTPException(404, "Realtime track unavailable")
        return Response(timeline.manifest(), media_type=MEDIA_MIME_MAP[".m3u8"],
                        headers={"Cache-Control": "no-store"})

    @app.get("/api/spatial/media/{item_id}/realtime/{number}.ts")
    async def realtime_segment(item_id: str, number: int, request: Request) -> Response:
        deadline = time.monotonic() + 12
        ticket = None
        while True:
            try:
                part = manager.realtime_segment(item_id, number, ticket)
            except KeyError:
                raise HTTPException(404, "Segment unavailable") from None
            except InterruptedError:
                raise HTTPException(409, "Seek superseded") from None
            except OSError:
                raise HTTPException(503, "Seek failed") from None
            if isinstance(part, Path):
                return await run_in_threadpool(serve_media, item_id, part.name, request)
            if isinstance(part, bytes):
                return Response(part, media_type=MEDIA_MIME_MAP[".ts"], headers={"Cache-Control": "no-store"})
            ticket = part
            if time.monotonic() >= deadline:
                raise HTTPException(504, "Seek timed out")
            if await request.is_disconnected():
                return Response(status_code=499)
            await anyio.sleep(.025)

    @app.get("/api/spatial/media/{item_id}/{asset_name}")
    def serve_media(item_id: str, asset_name: str, request: Request) -> Response:
        if any(c in asset_name for c in ("/", "\\", "..", ":", "\x00")) or asset_name.endswith((" ", ".")):
            raise HTTPException(status_code=400, detail="Invalid asset name")
        job_dir = manager.touch_media(item_id)
        if job_dir is None:
            raise HTTPException(status_code=404, detail=f"Spatial item not found: {item_id}")
        if Path(asset_name).suffix.lower() in {".m3u8", ".ts", ".m4s"} and hasattr(manager, "note_hls_access"):
            manager.note_hls_access(item_id, asset_name)

        target = registered_file(job_dir / asset_name)
        if not target or target.parent != cfg.cache_dir.resolve() / item_id:
            raise HTTPException(status_code=404, detail=f"Media asset not found: {asset_name}")

        mime = _resolve_media_mime(target)
        headers: dict[str, str] = {"Accept-Ranges": "bytes"}

        if target.suffix.lower() == ".m3u8":
            headers["Cache-Control"] = "no-cache, no-store, must-revalidate"
            headers["Pragma"] = "no-cache"
            headers["Expires"] = "0"
            body = target.read_bytes()
            return Response(content=body, media_type=mime, headers=headers)

        if target.suffix.lower() in {".ts", ".m4s"}:
            headers["Cache-Control"] = "public, max-age=3600"
        else:
            headers["Cache-Control"] = "no-cache"

        return FileResponse(path=target, media_type=mime, headers=headers)

    def _resolve_local_enhance_source(uri: str) -> Path:
        unwrapped, _hint = stream_source(uri)
        avm_key = parse_avm_uri(unwrapped)
        if avm_key:
            file = lookup_avm_file(avm_key)
            if file is None:
                raise HTTPException(status_code=404, detail=f"找不到 AVM 原文件：{avm_key.uri}")
            return file.path
        cand = Path(unwrapped)
        if cand.is_absolute():
            reg = registered_file(cand)
            if reg is not None:
                return reg
            raise HTTPException(status_code=404, detail="找不到本地媒体文件")
        raise HTTPException(status_code=400, detail="PC 实时增强仅支持电脑本地/AVM 片源")

    def _enhance_response(sess, gen: int) -> EnhanceSessionResponse:
        p = sess.plan
        return EnhanceSessionResponse(
            session_id=sess.id,
            generation=gen,
            stream_url=f"/api/spatial/enhance/sessions/{sess.id}/g{gen}/index.m3u8",
            applied_width=p.target_width,
            applied_height=p.target_height,
            applied_fps=p.target_fps,
            source_width=p.source_width,
            source_height=p.source_height,
            source_fps=p.source_fps,
            sr_mode=p.sr_mode,
            vfi_mode=p.vfi_mode,
            sr_backend=p.sr_backend,
            vfi_backend=p.vfi_backend,
            video_codec=p.video_codec,
            segment_seconds=p.segment_seconds,
        )

    @app.get("/api/spatial/enhance/capabilities", response_model=EnhanceCapabilitiesInfo)
    def enhance_capabilities() -> EnhanceCapabilitiesInfo:
        return EnhanceCapabilitiesInfo(**enhancer.capabilities().to_dict())

    @app.post("/api/spatial/enhance/sessions", response_model=EnhanceSessionResponse)
    async def create_enhance_session(payload: CreateEnhanceSessionRequest) -> EnhanceSessionResponse:
        def _start() -> tuple[Any, int]:
            src_path = _resolve_local_enhance_source(payload.uri)
            try:
                sess = enhancer.create_session(
                    src_path,
                    sr_mode=payload.sr_mode,
                    vfi_mode=payload.vfi_mode,
                    target_height=payload.target_height,
                    target_fps=payload.target_fps,
                    start_sec=payload.start_sec,
                    segment_seconds=payload.segment_seconds,
                )
            except ValueError as exc:
                raise HTTPException(status_code=400, detail=str(exc)) from exc
            return sess, sess.generation

        sess, gen = await run_in_threadpool(_start)
        return _enhance_response(sess, gen)

    @app.post("/api/spatial/enhance/sessions/{session_id}/seek", response_model=EnhanceSessionResponse)
    async def seek_enhance_session(session_id: str, payload: SeekEnhanceSessionRequest) -> EnhanceSessionResponse:
        res = await run_in_threadpool(enhancer.seek, session_id, payload.position_sec)
        if res is None:
            raise HTTPException(status_code=404, detail=f"Enhance session not found: {session_id}")
        sess, gen = res
        return _enhance_response(sess, gen)

    @app.delete("/api/spatial/enhance/sessions/{session_id}", response_model=DeleteResponse)
    async def delete_enhance_session(session_id: str) -> DeleteResponse:
        await run_in_threadpool(enhancer.delete, session_id)
        return DeleteResponse(ok=True)

    @app.get("/api/spatial/enhance/sessions/{session_id}/g{gen}/index.m3u8")
    async def enhance_playlist(session_id: str, gen: int) -> Response:
        sess = enhancer.get(session_id)
        if sess is None:
            raise HTTPException(status_code=404, detail="Enhance session not found")
        text = await run_in_threadpool(sess.get_playlist, gen)
        if text is None:
            raise HTTPException(status_code=503, detail="Enhance stream not ready")
        return Response(
            content=text,
            media_type=MEDIA_MIME_MAP[".m3u8"],
            headers={"Cache-Control": "no-cache, no-store, must-revalidate"},
        )

    @app.get("/api/spatial/enhance/sessions/{session_id}/g{gen}/init.mp4")
    async def enhance_init(session_id: str, gen: int) -> Response:
        sess = enhancer.get(session_id)
        if sess is None:
            raise HTTPException(status_code=404, detail="Enhance session not found")
        data = await run_in_threadpool(sess.get_init, gen)
        if not data:
            raise HTTPException(status_code=404, detail="Enhance init segment unavailable")
        return Response(
            content=data,
            media_type=MEDIA_MIME_MAP[".mp4"],
            headers={"Cache-Control": "no-store"},
        )

    @app.get("/api/spatial/enhance/sessions/{session_id}/g{gen}/seg/{seg_idx}.m4s")
    async def enhance_segment(session_id: str, gen: int, seg_idx: int) -> Response:
        sess = enhancer.get(session_id)
        if sess is None:
            raise HTTPException(status_code=404, detail="Enhance session not found")
        data = await run_in_threadpool(sess.get_segment, gen, seg_idx)
        if not data:
            raise HTTPException(status_code=404, detail="Enhance segment unavailable")
        return Response(
            content=data,
            media_type=MEDIA_MIME_MAP[".m4s"],
            headers={"Cache-Control": "no-store"},
        )

    return app


app = create_app()
