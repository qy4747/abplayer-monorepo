"""Folder settings and file-only navigation. PC shares never feed the AVM scanner."""
from __future__ import annotations

import hashlib
import io
import os
import re
import stat
import subprocess
import threading
import uuid
from collections import OrderedDict
from pathlib import Path

from fastapi import APIRouter, HTTPException, Query, Request, Response
from PIL import Image, ImageOps
from pydantic import BaseModel, Field, StrictBool

from . import config, scraper, win_shell_thumb
from .api import launch_reserved_scan
from .db import db, library_id, query_one
from .jobs import SCAN, SCRAPE
from .roots import norm_win_path

router = APIRouter(prefix="/api")
# Keep IDs positive for Unity's Int32 and distinct from ordinary movie IDs.
PC_BASE = 1 << 30
_VIDEO = {".mp4", ".mkv", ".avi", ".mov", ".webm", ".m4v", ".ts", ".mts", ".m2ts",
          ".mpg", ".mpeg", ".wmv", ".flv", ".3gp", ".vob"}
_SYSTEM = {"$recycle.bin", "system volume information", "@eadir", "#recycle"}
_PHOTO = {".jpg", ".jpeg", ".png", ".webp", ".bmp"}
_decoders = threading.BoundedSemaphore(4)
_THUMB_CACHE_MAX_ITEMS = 256
_THUMB_CACHE_MAX_BYTES = 16 * 1024 * 1024
_thumb_cache: OrderedDict[tuple[str, int, str, int, int], bytes] = OrderedDict()
_thumb_cache_bytes = 0
_thumb_cache_lock = threading.Lock()
_TS_PROBE_CACHE_MAX = 1024
_ts_probe_cache: OrderedDict[tuple[str, int, int], bool] = OrderedDict()
_ts_probe_lock = threading.Lock()


def _thumb_get(key: tuple[str, int, str, int, int]) -> bytes | None:
    with _thumb_cache_lock:
        payload = _thumb_cache.get(key)
        if payload is not None:
            _thumb_cache.move_to_end(key)
        return payload


def _thumb_put(key: tuple[str, int, str, int, int], payload: bytes) -> None:
    global _thumb_cache_bytes
    if not payload or len(payload) > _THUMB_CACHE_MAX_BYTES // 4:
        return
    with _thumb_cache_lock:
        prev = _thumb_cache.pop(key, None)
        if prev is not None:
            _thumb_cache_bytes -= len(prev)
        _thumb_cache[key] = payload
        _thumb_cache_bytes += len(payload)
        while len(_thumb_cache) > _THUMB_CACHE_MAX_ITEMS or _thumb_cache_bytes > _THUMB_CACHE_MAX_BYTES:
            _, evicted = _thumb_cache.popitem(last=False)
            _thumb_cache_bytes -= len(evicted)


def _thumb_clear() -> None:
    global _thumb_cache_bytes
    with _thumb_cache_lock:
        _thumb_cache.clear()
        _thumb_cache_bytes = 0


def _has_ts_sync(head: bytes) -> bool:
    n = len(head)
    for stride in (188, 192, 204):
        if n < 2 * stride:
            continue
        needed = 3 if n >= 3 * stride else 2
        max_off = n - (needed - 1) * stride
        pos = head.find(0x47, 0, max_off)
        while pos != -1:
            if all(head[pos + k * stride] == 0x47 for k in range(1, needed)):
                return True
            pos = head.find(0x47, pos + 1, max_off)
    return False


def _is_mpeg_ts(path: Path, size: int, mtime_ns: int = 0) -> bool:
    """Exclude non-video TypeScript/text `.ts` files by scanning for MPEG-TS 0x47 sync strides."""
    if size < 376:
        return False
    cache_key = (str(path), size, mtime_ns)
    with _ts_probe_lock:
        cached = _ts_probe_cache.get(cache_key)
        if cached is not None:
            _ts_probe_cache.move_to_end(cache_key)
            return cached
    try:
        with path.open("rb") as fp:
            head = fp.read(4096)
    except OSError:
        return False
    matched = _has_ts_sync(head)
    with _ts_probe_lock:
        _ts_probe_cache[cache_key] = matched
        _ts_probe_cache.move_to_end(cache_key)
        while len(_ts_probe_cache) > _TS_PROBE_CACHE_MAX:
            _ts_probe_cache.popitem(last=False)
    return matched


class FolderEdit(BaseModel):
    library_id: str
    previous: list[str]
    paths: list[str]
    rescan: bool = False
    min_size_mb: float | None = Field(default=None, ge=0, allow_inf_nan=False)
    previous_min_size_mb: float | None = Field(default=None, ge=0, allow_inf_nan=False)
    auto_scrape: StrictBool | None = None
    previous_auto_scrape: StrictBool | None = None
    scrape_now: StrictBool = False


def _desktop(request: Request, edit: FolderEdit | None = None):
    if not request.state.is_local or config.STAGING or config.read_only():
        raise HTTPException(403, "请在电脑上管理文件夹")
    if edit and edit.library_id != library_id():
        raise HTTPException(409, "片库已切换，请刷新后重试")


def _conflict():
    raise HTTPException(409, "文件夹设置已变更，请刷新后重试")


def _selected_paths(edit: FolderEdit) -> list[str]:
    # Allow keeping or removing existing unplugged drives without probing them.
    previous = {norm_win_path(p): p for p in edit.previous}
    unique = {}
    for raw in edit.paths:
        key = norm_win_path(raw)
        if key in previous:
            unique[key] = previous[key]
            continue
        try:
            path = Path(raw)
            if not path.is_absolute() or not path.is_dir():
                raise ValueError
            path = path.resolve(strict=True)
            with os.scandir(path):
                pass
        except (ValueError, OSError, RuntimeError):
            raise HTTPException(400, "请选择存在且可读取的绝对目录") from None
        unique.setdefault(norm_win_path(str(path)), str(path))
    return list(unique.values())


def _pc_status(paths):
    return {"library_id": library_id(), "paths": paths, "scanning": False, "started": False}


def _share(request: Request):
    # Never interpolate a client-supplied identifier into SQL.
    return "photo" if request.url.path.endswith("/photo-folders") else "pc"


def _roots(conn, share):
    return {row["path"]: row["id"] for row in conn.execute(f"SELECT path,id FROM {share}_roots ORDER BY ordinal")}


@router.get("/desktop/folders")
@router.get("/desktop/photo-folders")
def get_pc_folders(request: Request):
    _desktop(request)
    with db() as conn:
        return _pc_status(list(_roots(conn, _share(request))))


@router.put("/desktop/folders")
@router.put("/desktop/photo-folders")
def set_pc_folders(request: Request, edit: FolderEdit):
    _desktop(request, edit)
    share = _share(request)
    if (edit.rescan or edit.min_size_mb is not None or edit.previous_min_size_mb is not None
            or edit.auto_scrape is not None or edit.previous_auto_scrape is not None or edit.scrape_now):
        raise HTTPException(400, "PC 文件夹不使用片库扫描设置")
    paths = _selected_paths(edit)
    removed_roots = False
    with db() as conn:
        conn.execute("BEGIN IMMEDIATE")
        current = _roots(conn, share)
        if list(current) != edit.previous:
            _conflict()
        for removed in current.keys() - set(paths):
            # Revoke child handles and tickets. Never touch the media on disk.
            conn.execute(f"DELETE FROM {share}_roots WHERE id=?", (current[removed],))
            removed_roots = True
        for i, path in enumerate(paths):
            conn.execute(f"INSERT INTO {share}_roots(id,path,ordinal) VALUES(?,?,?) "
                         "ON CONFLICT(path) DO UPDATE SET ordinal=excluded.ordinal",
                         (uuid.uuid4().hex, path, i))
    if share == "photo" and removed_roots:
        _thumb_clear()
    return _pc_status(paths)


def _library_status(cfg, started=False):
    scan = SCAN.snapshot()
    scrape = SCRAPE.snapshot()
    # Read the database only when opening an idle library or finishing a job.
    pending = 0 if scan["running"] or scrape["running"] else len(scraper.library_missing_ids(cfg))
    followup = scan["counters"].get("scrape_busy") or scan["counters"].get("scrape_failed")
    return {"library_id": library_id(), "paths": config.roots_to_scan(cfg),
            "min_size_mb": cfg["library"].get("min_size_mb", 0),
            "started": started, "scanning": scan["running"],
            "scrape": {"auto": cfg["library"].get("auto_scrape") is True,
                       "enabled": bool(cfg["scraper"].get("enabled", True)),
                       "pending": pending, "running": scrape["running"],
                       "done": scrape["done"], "total": scrape["total"],
                       "message": scrape["message"] if scrape["phase"] == "done" else "",
                       "deferred": bool(followup and pending)},
            "scan_error": bool(scan["errors"]), "scan_message": scan["message"]}


@router.get("/desktop/library-folders")
def get_library_folders(request: Request):
    _desktop(request)
    return _library_status(config.load_config())


@router.put("/desktop/library-folders")
def set_library_folders(request: Request, edit: FolderEdit):
    _desktop(request, edit)
    paths = _selected_paths(edit)
    cfg = config.load_config()
    if edit.previous != config.roots_to_scan(cfg):
        _conflict()
    if edit.scrape_now:
        if (paths != edit.previous or edit.rescan or edit.min_size_mb is not None
                or edit.auto_scrape is not None):
            raise HTTPException(400, "请先保存扫描设置，再补刮缺失资料")
        if not cfg["scraper"].get("enabled", True):
            raise HTTPException(400, "请先在 AVM 中启用刮削")
        if SCAN.running or SCRAPE.running:
            raise HTTPException(409, "已有任务在执行中，请稍后重试")
        ids = scraper.library_missing_ids(cfg)
        if ids and not scraper.start_scrape_async(ids=ids, scope="missing", overwrite=False):
            raise HTTPException(409, "已有刮削任务在执行中，请稍后重试")
        return _library_status(cfg)
    changed_size = edit.min_size_mb is not None and edit.min_size_mb != cfg["library"].get("min_size_mb")
    start = bool(paths and (edit.rescan or changed_size or set(paths) - set(edit.previous)))
    if not SCAN.start():
        raise HTTPException(409, "已有扫描任务在执行中，请稍后重试")
    try:
        cfg = config.replace_library_paths(edit.previous, paths, edit.previous_min_size_mb, edit.min_size_mb,
                                           auto_scrape=edit.auto_scrape, previous_auto_scrape=edit.previous_auto_scrape)
        if cfg is None:
            _conflict()
    except Exception:
        SCAN.finish("目录未更改")
        raise
    if start:
        launch_reserved_scan({"incremental": True, "auto_cleanup": False})
    else:
        SCAN.finish("目录已更新")
    return _library_status(cfg, start)


def _folder_id(root_id: str, root: Path, directory: Path) -> str:
    if root == directory:
        return root_id
    return hashlib.sha256((root_id + str(directory.relative_to(root))).encode()).hexdigest()[:32]


def _safe_path(root: Path, path: Path) -> bool:
    # Compare both before and after resolution. A previously listed directory
    # can be replaced with a symlink or Windows junction at any time.
    try:
        return (root.is_absolute() and path.is_relative_to(root)
                and path.resolve(strict=True) == path and root.resolve(strict=True) == root)
    except (OSError, ValueError, RuntimeError):
        return False


def _root_names(roots):
    seen = {}
    for path, key in roots.items():
        root = Path(path)
        label = root.name or "磁盘"
        count = seen[label.casefold()] = seen.get(label.casefold(), 0) + 1
        name = label if count == 1 else f"{label} ({count})"
        yield key, root, name


def _sort_key(entry):
    return (not entry[0], tuple((0, int(x)) if x.isdecimal() and len(x) < 16 else (1, x.casefold())
                               for x in re.split(r"(\d+)", entry[1])), entry[1])


def _children(directory: Path, extensions):
    children = []
    try:
        with os.scandir(directory) as listing:
            for entry in listing:
                if entry.name.startswith(".") or entry.name.casefold() in _SYSTEM:
                    continue
                try:
                    data = entry.stat(follow_symlinks=False)
                except OSError:
                    continue
                flags = getattr(data, "st_file_attributes", 0)
                if flags & (stat.FILE_ATTRIBUTE_REPARSE_POINT | stat.FILE_ATTRIBUTE_HIDDEN | stat.FILE_ATTRIBUTE_SYSTEM):
                    continue
                is_dir = stat.S_ISDIR(data.st_mode)
                if is_dir:
                    children.append((True, entry.name, data))
                elif stat.S_ISREG(data.st_mode):
                    suffix = Path(entry.name).suffix.lower()
                    if suffix in extensions and (suffix != ".ts" or _is_mpeg_ts(directory / entry.name, data.st_size, data.st_mtime_ns)):
                        children.append((False, entry.name, data))
    except OSError:
        raise HTTPException(503, "电脑文件夹暂时不可用") from None
    return sorted(children, key=_sort_key)


def _entry_item(share: str, name: str, is_dir: bool, folder_id: str | None, row_id: int, size: int):
    if is_dir:
        return {"kind": "folder", "name": name, "folder_id": folder_id}
    if share == "photo":
        return {"kind": "photo", "name": name, "photo_id": row_id, "size": size}
    return {"kind": "file", "name": name, "file_id": PC_BASE + row_id,
            "movie_id": PC_BASE + row_id, "size": size}


def _register(conn, share, root_id, root, path, is_dir, data):
    """Only issue handles for the requested page. No recursive scan, thumbnails or metadata jobs."""
    folder_id = _folder_id(root_id, root, path) if is_dir else None
    size, stamp = (0, 0) if is_dir else (data.st_size, data.st_mtime_ns)
    current = query_one(conn, f"SELECT id,folder_id,size,mtime_ns FROM {share}_entries WHERE root_id=? AND path=?",
                        (root_id, str(path)))
    if current and (current["folder_id"], current["size"], current["mtime_ns"]) != (folder_id, size, stamp):
        conn.execute(f"DELETE FROM {share}_entries WHERE id=?", (current["id"],))
        current = None
    if current:
        row_id = current["id"]
    else:
        row_id = conn.execute(f"INSERT INTO {share}_entries(root_id,path,folder_id,size,mtime_ns) VALUES(?,?,?,?,?)",
                              (root_id, str(path), folder_id, size, stamp)).lastrowid
    return _entry_item(share, path.name, is_dir, folder_id, row_id, size)


@router.get("/quest/folders")
@router.get("/quest/photo-folders")
def browse_folders(request: Request, folder_id: str = Query("", pattern=r"^(?:[0-9a-f]{32})?$"),
                   offset: int = Query(0, ge=0), limit: int = Query(60, ge=1, le=200)):
    if config.read_only():
        raise HTTPException(403, "只读验证期间不登记共享文件")
    result = {"library_id": library_id(), "folder_id": folder_id, "parent_id": "", "name": "",
              "offset": offset, "limit": limit, "scanning": False}
    share = _share(request)
    with db() as conn:
        roots = _roots(conn, share)
        if not folder_id:
            # A disconnected volume should only be probed on its own page.
            entries = [{"kind": "folder", "name": name, "folder_id": key,
                        "offline": not (_safe_path(root, root) and root.is_dir())}
                       for key, root, name in list(_root_names(roots))[offset:offset + limit]]
            return dict(result, entries=entries, total=len(roots))
        by_id = {key: Path(p) for p, key in roots.items()}
        if folder_id in by_id:
            root_id = folder_id
            directory = root = by_id[root_id]
            result["name"] = next(name for key, _, name in _root_names(roots) if key == folder_id)
        else:
            row = query_one(conn, f"SELECT root_id,path FROM {share}_entries WHERE folder_id=?", (folder_id,))
            if not row or row["root_id"] not in by_id:
                raise HTTPException(404, "文件夹已移除，请返回上级")
            root_id, directory = row["root_id"], Path(row["path"])
            root = by_id[root_id]
            result.update(name=directory.name, parent_id=_folder_id(root_id, root, directory.parent))
        if not _safe_path(root, directory) or not directory.is_dir():
            raise HTTPException(503 if not root.is_dir() else 404, "电脑文件夹已移除或暂时不可用")
        children = _children(directory, _PHOTO if share == "photo" else _VIDEO)
        page = children[offset:offset + limit]
        if not page:
            return dict(result, entries=[], total=len(children))
        specs = [
            (
                directory / name,
                is_dir,
                _folder_id(root_id, root, directory / name) if is_dir else None,
                0 if is_dir else data.st_size,
                0 if is_dir else data.st_mtime_ns,
                data,
            )
            for is_dir, name, data in page
        ]
        paths = [str(p) for p, *_ in specs]
        placeholders = ",".join("?" * len(paths))
        existing = {
            row["path"]: row
            for row in conn.execute(
                f"SELECT id,path,folder_id,size,mtime_ns FROM {share}_entries "
                f"WHERE root_id=? AND path IN ({placeholders})",
                (root_id, *paths),
            )
        }
        fast_entries = []
        needs_write = False
        for path, is_dir, fid, size, stamp, _ in specs:
            row = existing.get(str(path))
            if row and (row["folder_id"], row["size"], row["mtime_ns"]) == (fid, size, stamp):
                fast_entries.append(_entry_item(share, path.name, is_dir, fid, row["id"], size))
            else:
                needs_write = True
                break
        if not needs_write:
            return dict(result, entries=fast_entries, total=len(children))
        conn.execute("BEGIN IMMEDIATE")
        if not query_one(conn, f"SELECT 1 FROM {share}_roots WHERE id=?", (root_id,)):
            raise HTTPException(404, "文件夹已移除")
        entries = [_register(conn, share, root_id, root, path, is_dir, data)
                   for path, is_dir, _, _, _, data in specs]
        return dict(result, entries=entries, total=len(children))


def _photo_info(photo_id: int, expected: str) -> tuple[Path, int, int]:
    if expected != library_id() or not 0 < photo_id < 2**31:
        raise HTTPException(404, "请刷新图片文件夹")
    with db() as conn:
        row = query_one(conn, "SELECT e.*,r.path AS root FROM photo_entries e JOIN photo_roots r ON e.root_id=r.id "
                              "WHERE e.id=? AND e.folder_id IS NULL", (photo_id,))
    if row:
        path = Path(row["path"])
        if _safe_path(Path(row["root"]), path) and path.suffix.lower() in _PHOTO:
            try:
                info = path.stat()
                if stat.S_ISREG(info.st_mode) and (info.st_size, info.st_mtime_ns) == (row["size"], row["mtime_ns"]):
                    return path, info.st_size, info.st_mtime_ns
            except OSError:
                pass
    raise HTTPException(404, "共享已取消或图片有变动，请刷新文件夹")


def _photo_path(photo_id: int, expected: str) -> Path:
    return _photo_info(photo_id, expected)[0]


@router.get("/quest/photos/{photo_id}")
def photo(photo_id: int, library: str, thumb: bool = False, max_edge: int = 3072):
    # Decode locally. Send only bounded pixels without EXIF location or embedded previews.
    if not 64 <= max_edge <= 8192:
        raise HTTPException(422, "图片长边应在 64 到 8192 像素之间")
    edge = 320 if thumb else max_edge
    path, size, mtime_ns = _photo_info(photo_id, library)
    cache_key = (library, photo_id, str(path), size, mtime_ns)
    if thumb:
        cached = _thumb_get(cache_key)
        if cached is not None:
            return Response(cached, media_type="image/jpeg", headers={"Cache-Control": "private, no-store"})
    with _decoders:
        path, size, mtime_ns = _photo_info(photo_id, library)
        cache_key = (library, photo_id, str(path), size, mtime_ns)
        if thumb:
            cached = _thumb_get(cache_key)
            if cached is not None:
                return Response(cached, media_type="image/jpeg", headers={"Cache-Control": "private, no-store"})
        try:
            with Image.open(path, formats=("JPEG", "PNG", "WEBP", "BMP")) as src:
                if src.width * src.height > 64_000_000:
                    raise HTTPException(413, "图片像素过多")
                src.thumbnail((edge, edge), Image.Resampling.LANCZOS)
                image = ImageOps.exif_transpose(src).convert("RGB")
                out = io.BytesIO()
                image.save(out, "JPEG", quality=82 if thumb else 95, subsampling=2 if thumb else 0)
        except (ValueError, OSError, SyntaxError, Image.DecompressionBombError):
            raise HTTPException(422, "图片损坏或格式不支持") from None
        _photo_info(photo_id, library)
        payload = out.getvalue()
        if thumb:
            _thumb_put(cache_key, payload)
        return Response(payload, media_type="image/jpeg", headers={"Cache-Control": "private, no-store"})


def _encode_thumb_image(path: Path, max_edge: int = 480) -> bytes | None:
    try:
        with Image.open(path, formats=("JPEG", "PNG", "WEBP", "BMP")) as src:
            if src.width * src.height > 64_000_000:
                return None
            src.thumbnail((max_edge, max_edge), Image.Resampling.LANCZOS)
            image = ImageOps.exif_transpose(src).convert("RGB")
            out = io.BytesIO()
            image.save(out, "JPEG", quality=82, subsampling=2)
            return out.getvalue()
    except (ValueError, OSError, SyntaxError, Image.DecompressionBombError):
        return None


def _sidecar_video_thumb(root: Path, video_path: Path, max_edge: int = 480) -> bytes | None:
    stem = video_path.stem
    parent = video_path.parent
    for ext in (".jpg", ".jpeg", ".png", ".webp"):
        cand = parent / f"{stem}{ext}"
        if cand.is_file() and _safe_path(root, cand):
            data = _encode_thumb_image(cand, max_edge)
            if data:
                return data
    return None


def _ffmpeg_video_thumb(video_path: Path, max_edge: int = 480) -> bytes | None:
    ffmpeg = config.ffmpeg_path(config.load_config())
    if not ffmpeg:
        return None
    for seek in ("3", "0"):
        try:
            proc = subprocess.run(
                [
                    ffmpeg, "-hide_banner", "-loglevel", "error",
                    "-ss", seek, "-i", str(video_path),
                    "-frames:v", "1",
                    "-vf", f"scale='min({max_edge},iw)':-2",
                    "-f", "image2pipe", "-vcodec", "mjpeg", "-q:v", "4",
                    "pipe:1",
                ],
                stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL,
                timeout=6,
                check=False,
            )
            if proc.returncode == 0 and proc.stdout and proc.stdout[:2] == b"\xff\xd8":
                return proc.stdout
        except (OSError, subprocess.SubprocessError):
            return None
    return None


def _folder_thumb_disk_path(video_path: Path, size: int, mtime_ns: int) -> Path:
    digest = hashlib.sha1(f"{video_path}|{size}|{mtime_ns}".encode("utf-8", errors="surrogateescape")).hexdigest()
    return config.COVER_DIR / "folder_thumbs" / f"{digest}.jpg"


@router.get("/quest/folder-thumb/{file_id}")
def folder_video_thumb(file_id: int, library: str):
    """Return a 480px JPEG thumbnail for a shared PC folder video:
    1) exact same-stem sidecar image, 2) Windows Explorer native Shell cache, 3) ffmpeg fallback.
    """
    if library != library_id() or not PC_BASE < file_id < 2**31:
        raise HTTPException(404, "请刷新文件夹")
    with db() as conn:
        row = pc_file(conn, file_id)
    root = Path(row["root"])
    path = Path(row["path"])
    size, mtime_ns = int(row["size"]), int(row["mtime_ns"])
    cache_key = ("vthumb|" + library, file_id, str(path), size, mtime_ns)
    cached = _thumb_get(cache_key)
    if cached is not None:
        return Response(cached, media_type="image/jpeg", headers={"Cache-Control": "private, no-store"})

    disk_path = _folder_thumb_disk_path(path, size, mtime_ns)
    try:
        if disk_path.is_file():
            payload = disk_path.read_bytes()
            if payload[:2] == b"\xff\xd8":
                _thumb_put(cache_key, payload)
                return Response(payload, media_type="image/jpeg", headers={"Cache-Control": "private, no-store"})
    except OSError:
        pass

    with _decoders:
        # Re-verify share authorization and memory cache inside semaphore.
        with db() as conn:
            pc_file(conn, file_id)
        cached = _thumb_get(cache_key)
        if cached is not None:
            return Response(cached, media_type="image/jpeg", headers={"Cache-Control": "private, no-store"})

        payload = (
            _sidecar_video_thumb(root, path, 480)
            or win_shell_thumb.extract_shell_thumbnail(path, 480)
            or _ffmpeg_video_thumb(path, 480)
        )
        if not payload:
            raise HTTPException(404, "暂无缩略图")
        try:
            disk_path.parent.mkdir(parents=True, exist_ok=True)
            tmp = disk_path.with_suffix(".tmp")
            tmp.write_bytes(payload)
            os.replace(tmp, disk_path)
        except OSError:
            pass
        _thumb_put(cache_key, payload)
        return Response(payload, media_type="image/jpeg", headers={"Cache-Control": "private, no-store"})


def pc_file(conn, file_id: int):
    row = query_one(conn, "SELECT e.*,r.path AS root FROM pc_entries e JOIN pc_roots r ON e.root_id=r.id "
                          "WHERE e.id=? AND e.folder_id IS NULL", (file_id - PC_BASE,)) if PC_BASE < file_id < 2**31 else None
    if row:
        path = Path(row["path"])
        suffix = path.suffix.lower()
        if _safe_path(Path(row["root"]), path) and suffix in _VIDEO:
            try:
                data = path.stat()
                if (stat.S_ISREG(data.st_mode)
                        and (data.st_size, data.st_mtime_ns) == (row["size"], row["mtime_ns"])
                        and (suffix != ".ts" or _is_mpeg_ts(path, data.st_size, data.st_mtime_ns))):
                    return row
            except OSError:
                pass
    raise HTTPException(404, "共享已取消或文件有变动，请刷新文件夹")
