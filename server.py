# -*- coding: utf-8 -*-
"""
YuriLive 一起听/看 服务端 v2
- WS 信令: active host 广播播放状态, client 被动跟随
- host 身份与活跃状态分离: key 正确即 host 身份; 同时刻最多一个 active,
  其余 host 设备处于下线态(观众行为), 可一键上线接管
- 双向应用层心跳: client 15s ping 刷新 last_seen, 45s 无消息服务端强踢
  (治微信webview/运营商NAT/息屏造成的半开连接假死)
- active host 掉线: 全局 state 保留(新host拿它无感接管), 广播 host_gone,
  client 进入 60s 宽限继续播, 超时暂停占位
- 分片自动连播: state 广播携带 next(排除 _merged 文件), host 端 ended 自切
- 音轨异步预热: 换片/上传/下载完成时后台抽取, 原子写+任务去重, 音视切换零等待

.env:
  YL_HOST_KEY=你的host密码
  YL_MEDIA_ROOT=/home/minds/yuristream/downloads   # 视频根目录, 默认 ./media
  YL_PORT=8003
"""

import asyncio
import hashlib
import json
import os
import re
import subprocess
import time
import uuid
from pathlib import Path

from fastapi import FastAPI, File, Header, UploadFile, WebSocket, WebSocketDisconnect
from fastapi.responses import JSONResponse, StreamingResponse
from fastapi.staticfiles import StaticFiles
from pydantic import BaseModel

BASE = Path(__file__).resolve().parent

# ---- .env ----
_ENV = BASE / ".env"
if _ENV.exists():
    for line in _ENV.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if line and not line.startswith("#") and "=" in line:
            k, _, v = line.partition("=")
            os.environ.setdefault(k.strip(), v.strip().strip("'").strip('"'))

HOST_KEY = os.environ.get("YL_HOST_KEY", "change-me")
MEDIA_ROOT = Path(os.environ.get("YL_MEDIA_ROOT", str(BASE / "media"))).resolve()
MEDIA_ROOT.mkdir(parents=True, exist_ok=True)
VIDEO_EXT = {".mp4", ".m4v", ".webm", ".mov"}
# 纯音频文件: /audio/ 直通不抽取, 保持原始音质
AUDIO_CTYPE = {
    ".flac": "audio/flac",
    ".wav": "audio/wav",
    ".mp3": "audio/mpeg",
    ".m4a": "audio/mp4",
    ".aac": "audio/aac",
    ".ogg": "audio/ogg",
    ".opus": "audio/ogg",
}

YTDLP = os.environ.get("YL_YTDLP", "yt-dlp")
# systemd 服务的 PATH 与登录 shell 不同, ffmpeg 不在 PATH 时在此配置绝对路径
FFMPEG = os.environ.get("YL_FFMPEG", "ffmpeg")
# Cookie 三级回落: YL_COOKIE(直接粘贴cookie字符串) > YL_COOKIES_FILE(cookies.txt) > YL_COOKIES_FROM(读本机浏览器)
COOKIE_STR = os.environ.get("YL_COOKIE", "")
COOKIES_FILE = os.environ.get("YL_COOKIES_FILE", "")
COOKIES_FROM = os.environ.get("YL_COOKIES_FROM", "")
PORT = int(os.environ.get("YL_PORT", "8003"))

# 半开连接判定: 客户端 15s 一次 ping, 45s 无任何消息视为已死, 服务端主动 close
WATCHDOG_TIMEOUT = 45.0

app = FastAPI(title="YuriLive", version="0.2.0")

# ---------------- 同步状态 ----------------
state = {"v": "", "playing": False, "pos": 0.0, "srv_ts": 0.0, "next": ""}
clients: set = set()

# state 持久化: VPS 重启后 client 重连能拿回选片/进度, 而不是对着死状态干等
STATE_FILE = BASE / "state.json"
if STATE_FILE.exists():
    try:
        _s = json.loads(STATE_FILE.read_text(encoding="utf-8"))
        if isinstance(_s, dict) and isinstance(_s.get("v"), str):
            for k in ("v", "playing", "pos", "srv_ts", "next"):
                if k in _s:
                    state[k] = _s[k]
            state["playing"] = False  # 重启即失真的运行态: 位置可恢复, 播放态不可信
    except Exception:
        pass


def save_state():
    try:
        STATE_FILE.write_text(json.dumps(state, ensure_ascii=False), encoding="utf-8")
    except Exception:
        pass


# ---------------- 播放队列(host 拖拽排序, 空队列=字典序自动连播) ----------------
QUEUE_FILE = BASE / "queue.json"
queue: list = []
if QUEUE_FILE.exists():
    try:
        _q = json.loads(QUEUE_FILE.read_text(encoding="utf-8"))
        if isinstance(_q, list):
            queue = [x for x in _q if isinstance(x, str)]
    except Exception:
        queue = []


def save_queue():
    try:
        QUEUE_FILE.write_text(json.dumps(queue, ensure_ascii=False), encoding="utf-8")
    except Exception:
        pass


async def _clear_queue():
    """host 消失即清空播放列表(无记忆语义)"""
    global queue
    if queue:
        queue = []
        save_queue()
        await broadcast({"t": "queue", "items": []})


meta: dict = {}  # ws -> {"role", "device", "active", "last_seen"}
active_host = None  # 当前上线(唯一有播放控制权)的 host ws


async def broadcast(msg: dict):
    dead = []
    for c in list(clients):
        try:
            await c.send_json(msg)
        except Exception:
            dead.append(c)
    for c in dead:
        clients.discard(c)


async def broadcast_count():
    await broadcast({"t": "count", "n": len(clients)})


def _clean_name(name: str, default: str) -> str:
    n = re.sub(r"[\s,]", "", name or "")[:24]
    return n or default


@app.websocket("/ws")
async def ws_endpoint(ws: WebSocket, key: str = "", name: str = ""):
    global active_host
    role = "host" if key and key == HOST_KEY else "guest"
    await ws.accept()
    clients.add(ws)
    is_active = False
    if role == "host":
        # 无 active(或原 active 已死未清理)时自动上线, 拿到 state 即可无感接管
        if active_host is None or active_host not in clients:
            active_host = ws
            is_active = True
        device = _clean_name(name, "主持人")
    else:
        device = _clean_name(name, "观众-" + uuid.uuid4().hex[:4])
    meta[ws] = {
        "role": role,
        "device": device,
        "active": is_active,
        "last_seen": time.time(),
    }
    await ws.send_json(
        {
            "t": "hello",
            "role": role,
            "name": device,
            "active": is_active,
            "host_online": active_host is not None,
            "state": dict(state),
            "queue": list(queue),
        }
    )
    if is_active:
        # hello 自动上线也要广播: 宽限/离屏中的 client 全靠它清除"主持人已离开"
        await broadcast({"t": "host_active", "device": device})
    await broadcast_count()
    try:
        while True:
            msg = await ws.receive_json()
            meta[ws]["last_seen"] = time.time()
            t = msg.get("t")
            if t == "ping":
                await ws.send_json(
                    {"t": "pong", "cts": msg.get("cts", 0), "sts": time.time()}
                )
            elif t == "state" and meta[ws]["active"]:
                # 只有 active host 的上报才被接受, 双host互踩从根上消失
                old_v = state["v"]
                state["v"] = msg.get("v", state["v"])
                state["playing"] = bool(msg.get("playing"))
                state["pos"] = float(msg.get("pos", 0))
                state["srv_ts"] = time.time()
                state["next"] = next_of(state["v"])
                save_state()
                await broadcast({"t": "state", **state})
                # 音轨预热: 换片时抽当前+下一片, 播放中切音频模式零等待
                if state["v"] and state["v"] != old_v:
                    asyncio.create_task(prewarm_audio(state["v"]))
                    if state["next"]:
                        asyncio.create_task(prewarm_audio(state["next"]))
            elif t == "queue" and meta[ws]["active"]:
                # host 拖拽排序后的队列: 校验合法性, 持久化并广播
                valid = {f["path"] for f in list_all_files()}
                items = msg.get("items", [])
                queue[:] = [p for p in items if isinstance(p, str) and p in valid][:500]
                save_queue()
                await broadcast({"t": "queue", "items": list(queue)})
                # 下一首可能变了, 顺手预热新 next 的音轨
                if state["v"]:
                    nxt = next_of(state["v"])
                    if nxt:
                        asyncio.create_task(prewarm_audio(nxt))
            elif t == "host_up" and role == "host":
                # 上线接管: 原 active 降为下线态(仍是host身份, 可再抢回)
                if active_host is not ws:
                    old = active_host
                    if old is not None and old in clients:
                        meta[old]["active"] = False
                        try:
                            await old.send_json({"t": "host_inactive", "by": device})
                        except Exception:
                            pass
                    active_host = ws
                    meta[ws]["active"] = True
                    await broadcast({"t": "host_active", "device": device})
                    # 紧随一条 state 给新 active, 前端据此恢复播放
                    await ws.send_json({"t": "state", **state})
            elif t == "host_down" and meta[ws]["active"]:
                # 主动下线: state 保留, 队列清空(无记忆), client 进宽限
                meta[ws]["active"] = False
                active_host = None
                await _clear_queue()
                await broadcast({"t": "host_gone"})
    except WebSocketDisconnect:
        pass
    except Exception:
        pass
    finally:
        clients.discard(ws)
        m = meta.pop(ws, None)
        if m and m.get("active"):
            # active host 掉线: state 保留给下一位接管, 广播宽限开始
            active_host = None
            # 看门狗踢除(假死/休眠)保留队列——host 重连自动接管即续播;
            # 真正关闭(关标签页)才清空, 维持"无记忆"语义
            if not m.get("watchdog_kicked"):
                await _clear_queue()
            await broadcast({"t": "host_gone"})
        await broadcast_count()


@app.on_event("startup")
async def _bg_tasks():
    # 服务端心跳: 25s 广播一次, 兼作客户端的假死检测锚点
    async def hb_loop():
        while True:
            await asyncio.sleep(25)
            await broadcast({"t": "hb", "sts": time.time()})

    # 看门狗: 45s 无任何消息的连接视为半开, 主动 close 触发 finally 清理
    async def watchdog_loop():
        while True:
            await asyncio.sleep(10)
            now = time.time()
            for ws in list(clients):
                m = meta.get(ws)
                if m and now - m["last_seen"] > WATCHDOG_TIMEOUT:
                    print(
                        f"[yurilive] 看门狗踢掉半开连接({m['device']}/{m['role']})",
                        flush=True,
                    )
                    # 假死特征(TCP 还在只是没心跳, 常见于标签页休眠): 标记, 保留播放队列
                    m["watchdog_kicked"] = True
                    try:
                        await ws.close()
                    except Exception:
                        pass

    for f in AUDIO_CACHE.glob("*.tmp"):
        try:
            f.unlink()
        except OSError:
            pass

    asyncio.create_task(hb_loop())
    asyncio.create_task(watchdog_loop())


# ---------------- 视频清单与下一个分片 ----------------


def list_all_files(include_merged: bool = True):
    files = []
    if MEDIA_ROOT.exists():
        # 按文件名排序而非 mtime: 分片转封装是多线程并行的, mtime 顺序随机,
        # 文件名顺序才符合 "000→004 同一场录播连续" 的心智模型
        for p in sorted(
            MEDIA_ROOT.rglob("*"),
            key=lambda x: (str(x.parent.relative_to(MEDIA_ROOT)), x.name),
        ):
            if p.is_file() and p.suffix.lower() in (VIDEO_EXT | set(AUDIO_CTYPE)):
                if not include_merged and "_merged" in p.name:
                    continue
                st = p.stat()
                files.append(
                    {
                        "path": str(p.relative_to(MEDIA_ROOT)),
                        "name": p.name,
                        "size": st.st_size,
                    }
                )
    return files


def dict_next(path: str) -> str:
    """字典序(排除 _merged)后的下一个; 最后返回空串"""
    if not path:
        return ""
    paths = [f["path"] for f in list_all_files(include_merged=False)]
    if path in paths:
        i = paths.index(path)
        return paths[i + 1] if i + 1 < len(paths) else ""
    # 当前文件不在列表(merged 或已删除): 取排序上紧随其后的第一个
    for p in paths:
        if p > path:
            return p
    return ""


def next_of(path: str) -> str:
    """播放队列优先且循环: 当前曲在队列中 → 下一个(末尾回队头);
    不在队列 → 回退字典序。host 点歌时前端会生成以当前曲开头的旋转队列"""
    if not path:
        return ""
    if path in queue:
        i = queue.index(path)
        return queue[(i + 1) % len(queue)]
    return dict_next(path)


@app.get("/api/videos")
def list_videos():
    return {
        "files": list_all_files(include_merged=True),
        "state": {
            "v": state["v"],
            "playing": state["playing"],
            "pos": state["pos"],
            "next": state["next"],
        },
    }


@app.post("/api/upload")
async def upload(file: UploadFile = File(...), x_host_key: str = Header(default="")):
    if x_host_key != HOST_KEY:
        return JSONResponse({"error": "host key 无效"}, status_code=403)
    safe = re.sub(r'[\\/:*?"<>|]', "_", file.filename or "video.mp4")
    dest = MEDIA_ROOT / safe
    if dest.exists():
        dest = MEDIA_ROOT / f"{int(time.time())}_{safe}"
    n = 0
    with open(dest, "wb") as f:
        while chunk := await file.read(1 << 20):
            f.write(chunk)
            n += len(chunk)
    print(f"[yurilive] host 上传: {dest.name} ({n / 1048576:.1f} MB)", flush=True)
    rel = str(dest.relative_to(MEDIA_ROOT))
    asyncio.create_task(prewarm_audio(rel))
    return {"ok": True, "path": rel, "name": dest.name}


# ---------------- B站视频爬取(yt-dlp, 后台任务+轮询) ----------------


class FetchIn(BaseModel):
    url: str


jobs: dict = {}  # job_id -> {status, url, pct, name, path, msg}


async def _run_fetch(job_id: str, url: str):
    j = jobs[job_id]
    before = (
        {p.name for p in MEDIA_ROOT.iterdir() if p.is_file()}
        if MEDIA_ROOT.exists()
        else set()
    )
    cmd = [
        YTDLP,
        "--no-playlist",
        "--windows-filenames",
        "--newline",
        "-f",
        "bv*+ba/b",
        "--merge-output-format",
        "mp4",
    ]
    if COOKIE_STR:
        cmd += ["--add-header", "Cookie:" + COOKIE_STR]
    elif COOKIES_FILE:
        cmd += ["--cookies", COOKIES_FILE]
    elif COOKIES_FROM:
        cmd += ["--cookies-from-browser", COOKIES_FROM]
    cmd += ["-o", str(MEDIA_ROOT / "%(title)s.%(ext)s"), url]

    print(f"[yurilive] 开始下载[{job_id}]: {url}", flush=True)
    try:
        proc = await asyncio.create_subprocess_exec(
            *cmd, stdout=asyncio.subprocess.PIPE, stderr=asyncio.subprocess.STDOUT
        )
    except FileNotFoundError:
        j.update(status="failed", msg="未安装 yt-dlp (pip install yt-dlp)")
        return
    tail_lines = []
    while True:
        line = await proc.stdout.readline()
        if not line:
            break
        text = line.decode("utf-8", "ignore")
        m = re.search(r"\[download\]\s+(\d+\.\d+)%", text)
        if m:
            j["pct"] = float(m.group(1))
        tail_lines.append(text)
        if len(tail_lines) > 40:
            tail_lines.pop(0)
    await proc.wait()
    new_files = [
        p
        for p in MEDIA_ROOT.iterdir()
        if p.is_file() and p.name not in before and p.suffix.lower() in VIDEO_EXT
    ]
    if proc.returncode == 0 and new_files:
        p = max(new_files, key=lambda x: x.stat().st_mtime)
        print(f"[yurilive] 下载完成[{job_id}]: {p.name}", flush=True)
        j.update(status="done", pct=100.0, name=p.name, path=p.name)
        asyncio.create_task(prewarm_audio(p.name))
    else:
        tail = "".join(tail_lines).strip()[-300:] or f"退出码 {proc.returncode}"
        print(f"[yurilive] 下载失败[{job_id}]: {tail}", flush=True)
        j.update(status="failed", msg=tail)


@app.post("/api/fetch")
async def fetch_video(item: FetchIn, x_host_key: str = Header(default="")):
    """host 粘贴B站链接 -> 后台下载 -> 前端轮询 /api/fetch/{job_id} 看进度"""
    if x_host_key != HOST_KEY:
        return JSONResponse({"error": "host key 无效"}, status_code=403)
    url = item.url.strip()
    if not any(h in url for h in ("bilibili.com", "b23.tv")):
        return JSONResponse(
            {"error": "仅支持 bilibili.com / b23.tv 链接"}, status_code=400
        )
    job_id = uuid.uuid4().hex[:8]
    jobs[job_id] = {
        "status": "running",
        "url": url,
        "pct": 0.0,
        "name": "",
        "path": "",
        "msg": "",
    }
    asyncio.create_task(_run_fetch(job_id, url))
    return {"ok": True, "job": job_id}


@app.get("/api/fetch/{job_id}")
def fetch_status(job_id: str):
    j = jobs.get(job_id)
    if not j:
        return JSONResponse({"error": "任务不存在"}, status_code=404)
    return j


# ---------------- 音轨抽取(异步任务 + 原子写 + 去重) ----------------

AUDIO_CACHE = (BASE / "audio_cache").resolve()
AUDIO_CACHE.mkdir(exist_ok=True)
AUDIO_TASKS: dict = {}  # key -> asyncio.Task; 防并发重复抽取/双写损坏


def _audio_key(target: Path) -> str:
    return hashlib.md5(f"{target}|{target.stat().st_mtime}".encode()).hexdigest()[:16]


async def _run_ffmpeg(cmd):
    """返回 (ok, stderr尾部)。失败必须把真实报错带出来, 不再静默吞掉"""
    try:
        proc = await asyncio.create_subprocess_exec(
            *cmd,
            stdout=asyncio.subprocess.DEVNULL,
            stderr=asyncio.subprocess.PIPE,
        )
    except FileNotFoundError:
        return (
            False,
            f"找不到可执行文件: {cmd[0]} (systemd PATH 与登录 shell 不同, 检查 ffmpeg 位置)".encode(),
        )
    except Exception as e:
        return False, str(e).encode()
    try:
        _, err = await asyncio.wait_for(proc.communicate(), timeout=7200)
    except asyncio.TimeoutError:
        try:
            proc.kill()
        except Exception:
            pass
        return False, "ffmpeg 超时(7200s)".encode()
    return proc.returncode == 0, (err or b"")[-500:]


async def _extract_audio(target: Path, out_f: Path) -> bool:
    """ffmpeg 抽音轨到唯一命名 .tmp 临时文件, 成功后原子替换, 杜绝并发双写损坏"""
    tmp_f = out_f.with_name(out_f.name + f".{uuid.uuid4().hex[:8]}.tmp")
    ok, err = await _run_ffmpeg(
        [
            FFMPEG,
            "-y",
            "-i",
            str(target),
            "-vn",
            "-c:a",
            "copy",
            "-f",
            "ipod",
            str(tmp_f),
        ]
    )
    if not ok or not tmp_f.exists() or tmp_f.stat().st_size == 0:
        tmp_f.unlink(missing_ok=True)
        # copy 失败(音轨不兼容)回落转码 aac
        ok, err = await _run_ffmpeg(
            [
                FFMPEG,
                "-y",
                "-i",
                str(target),
                "-vn",
                "-c:a",
                "aac",
                "-b:a",
                "96k",
                "-f",
                "ipod",
                str(tmp_f),
            ]
        )
    if ok and tmp_f.exists() and tmp_f.stat().st_size > 0:
        os.replace(tmp_f, out_f)
        print(
            f"[yurilive] 音轨就绪: {out_f.name} "
            f"({out_f.stat().st_size / 1048576:.0f} MB)",
            flush=True,
        )
        return True
    tmp_f.unlink(missing_ok=True)
    print(
        f"[yurilive] 音轨抽取失败: {target.name} | {err.decode('utf-8', 'ignore')}",
        flush=True,
    )
    return False


async def prewarm_audio(rel_path: str):
    """后台预热: 已缓存/正在抽则立即返回; 纯音频无需抽取"""
    target = _resolve_media(rel_path)
    if target is None or target.suffix.lower() in AUDIO_CTYPE:
        return
    key = _audio_key(target)
    out_f = AUDIO_CACHE / f"{key}.m4a"
    if out_f.exists() or key in AUDIO_TASKS:
        return
    task = asyncio.create_task(_extract_audio(target, out_f))
    AUDIO_TASKS[key] = task
    task.add_done_callback(lambda _t, k=key: AUDIO_TASKS.pop(k, None))
    await task


# ---------------- Range 媒体流(视频/纯音频) ----------------


def _range_stream(target: Path, ctype: str, range: str):
    """统一的 Range 字节流响应(视频/音频通用)"""
    size = target.stat().st_size
    start_b, end_b = 0, size - 1
    if range.startswith("bytes="):
        try:
            rng = range[6:].split(",")[0].strip()
            if rng.startswith("-"):
                start_b = max(size - int(rng[1:]), 0)
            else:
                a, _, b = rng.partition("-")
                start_b = int(a)
                end_b = int(b) if b else size - 1
        except ValueError:
            start_b, end_b = 0, size - 1
    end_b = min(end_b, size - 1)
    if start_b > end_b:
        return JSONResponse({"error": "bad range"}, status_code=416)
    length = end_b - start_b + 1
    headers = {
        "Content-Type": ctype,
        "Accept-Ranges": "bytes",
        "Content-Length": str(length),
        "Content-Range": f"bytes {start_b}-{end_b}/{size}",
    }
    status = 206 if range else 200

    def iterfile():
        with open(target, "rb") as f:
            f.seek(start_b)
            remaining = length
            while remaining > 0:
                chunk = f.read(min(1 << 20, remaining))
                if not chunk:
                    break
                remaining -= len(chunk)
                yield chunk

    return StreamingResponse(iterfile(), status_code=status, headers=headers)


def _resolve_media(full_path: str) -> Path | None:
    target = (MEDIA_ROOT / full_path).resolve()
    if not str(target).startswith(str(MEDIA_ROOT)) or not target.is_file():
        return None
    return target


@app.get("/media/{full_path:path}")
def media(full_path: str, range: str = Header(default="")):
    target = _resolve_media(full_path)
    if target is None:
        return JSONResponse({"error": "not found"}, status_code=404)
    ext = target.suffix.lower()
    if ext in AUDIO_CTYPE:
        ctype = AUDIO_CTYPE[ext]
    elif ext in (".mp4", ".m4v", ".mov"):
        ctype = "video/mp4"
    else:
        ctype = "video/webm"
    return _range_stream(target, ctype, range)


@app.get("/audio/{full_path:path}")
async def audio(full_path: str, range: str = Header(default="")):
    """纯音频模式: 命中缓存直接流; 未命中则挂起等待后台抽取(最长 180s)。
    已被预热的片零等待; 超时返回 503, 客户端 25s 看门狗会自动重试。"""
    target = _resolve_media(full_path)
    if target is None:
        return JSONResponse({"error": "not found"}, status_code=404)
    if target.suffix.lower() in AUDIO_CTYPE:
        # 纯音频文件直通: 无需抽取, 保持无损零延迟
        return _range_stream(target, AUDIO_CTYPE[target.suffix.lower()], range)
    key = _audio_key(target)
    out_f = AUDIO_CACHE / f"{key}.m4a"
    if not out_f.exists():
        task = AUDIO_TASKS.get(key)
        if task is None:
            print(f"[yurilive] 音轨抽取(请求触发): {target.name}", flush=True)
            task = asyncio.create_task(_extract_audio(target, out_f))
            AUDIO_TASKS[key] = task
            # 超时不清任务: 后续请求继续 await 同一抽取, 全生命周期只有一个 ffmpeg
            task.add_done_callback(lambda _t, k=key: AUDIO_TASKS.pop(k, None))
        try:
            await asyncio.wait_for(asyncio.shield(task), timeout=180)
        except asyncio.TimeoutError:
            return JSONResponse({"error": "音轨准备中, 请稍后重试"}, status_code=503)
        if not out_f.exists():
            return JSONResponse({"error": "音轨抽取失败"}, status_code=500)
    return _range_stream(out_f, "audio/mp4", range)


# ---------------- 生产: 托管前端 dist ----------------
if (BASE / "dist").exists():
    app.mount("/", StaticFiles(directory=str(BASE / "dist"), html=True), name="static")

if __name__ == "__main__":
    import uvicorn

    uvicorn.run(app, host="0.0.0.0", port=PORT)
