# -*- coding: utf-8 -*-
"""hook_backend：基于 mengyunqwq/wechat-hook（微信 PC 4.1.10.27）的后端实现。

事实来源（该项目的接入层实测代码，不是推测）：
- 收消息：客户端带参数 `RecvType=1 CallBackURL=http://127.0.0.1:<port>` 启动后，
  DLL 把每条消息 POST 到该地址，JSON 形如::

      {event_type:1001, msgid, type, timestamp, wxid, sender, roomid, content}

  type: 1 文本 / 3 图片 / 34 语音 / 43 视频 / 47 表情 / 48 位置 / 49 应用
        51、10002 为系统同步包（量大，必须过滤）。
  roomid 非空 = 群消息；sender 为发送者 wxid；wxid 在私聊回调里是机器人自己。

- 发送：`POST /SendTextMsg {wxidorgid, msg, atlist}`，`atlist` 传 wxid 逗号串
  才有真正的 @ 红点提醒；`POST /SendImgMsg {wxidorgid, path}` 发图片。

- 通信通道：该构建的 HTTP 端口经常起不来（select/fd_set 限制），作者改用
  `<微信客户端目录>/hook-queue/` 文件队列：写 `req-<id>.json`，hook 轮询执行后
  写 `res-<id>.json`。本后端支持 queue / http / auto 三种模式。

- 数据库接口 `/QueryDB/*` 在该构建上可能不可用，因此登录态以“是否收到回调”为准；
  昵称/群名优先走 `contact_fts.db`（该库通常可读），失败则退化为 wxid/roomid。

本模块只依赖标准库 + Pillow，不引入新依赖。
"""
from __future__ import annotations

import hashlib
import html
import json
import logging
import os
import re
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
import uuid
from collections import deque
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any, Iterator

from . import BackendUnavailableError, register_backend
from .models import MessageType, WeChatMessage

logger = logging.getLogger(__name__)

# 真正当作消息处理的类型（其余同步包只用于判断在线）
_REAL_TYPES = {1, 3, 34, 43, 47, 48, 49}
_TYPE_MAP = {
    1: MessageType.TEXT,
    3: MessageType.IMAGE,
    34: MessageType.VOICE,
    43: MessageType.VIDEO,
    47: MessageType.EMOJI,
    48: MessageType.SYSTEM,
    49: MessageType.FILE,
}
_TYPE_PLACEHOLDER = {
    MessageType.IMAGE: "[图片]",
    MessageType.VOICE: "[语音]",
    MessageType.VIDEO: "[视频]",
    MessageType.EMOJI: "[表情]",
    MessageType.SYSTEM: "[位置]",
    MessageType.FILE: "[应用消息]",
}

# 媒体类型（需要拿原始 XML 去下载/定位）
_MEDIA_TYPES = {MessageType.IMAGE, MessageType.VOICE, MessageType.VIDEO, MessageType.EMOJI, MessageType.FILE}

_GROUP_SUFFIX = "@chatroom"
_IMAGE_KEYS = ("cdnbigimgurl", "cdnmidimgurl", "cdnthumburl", "cdnurl")


class HookError(RuntimeError):
    """Hook 调用失败（业务/协议层）。"""


class HookUnavailable(HookError):
    """Hook 通道不可达（未启动、队列无人处理、HTTP 连不上）。"""


# ---------------------------------------------------------------- 通信层

class _Transport:
    """HTTP 与 hook-queue 文件队列的统一调用层。"""

    def __init__(self, base_url: str, client_dir: str = "", mode: str = "auto",
                 timeout: float = 10.0):
        self.base_url = (base_url or "http://127.0.0.1:30001").rstrip("/")
        self.client_dir = (client_dir or "").strip()
        self.mode = (mode or "auto").strip().lower()
        self.timeout = float(timeout)
        self.active = ""  # "queue" / "http"

    @property
    def queue_dir(self) -> str:
        return os.path.join(self.client_dir, "hook-queue") if self.client_dir else ""

    @property
    def queue_ready(self) -> bool:
        # 队列目录可由我们创建（hook 从 DLL 所在目录推导同一路径），
        # 只要 client_dir 存在即可尝试；不存在则视为不可用。
        return bool(self.client_dir) and os.path.isdir(self.client_dir)

    # ---- 对外 ----
    def probe(self) -> bool:
        """探测通道是否可用，成功时确定 active 通道。"""
        want = self.mode
        if want in ("auto", "queue") and self.queue_ready:
            try:
                self._call_queue("/Ping", {}, "POST", 3.0)
                self.active = "queue"
                return True
            except Exception as ex:  # noqa: BLE001
                logger.debug("hook-queue 探测失败: %s", ex)
                if want == "queue":
                    return False
        if want in ("auto", "http"):
            try:
                self._call_http("/QueryDB/status", None, "GET", 3.0)
                self.active = "http"
                return True
            except Exception as ex:  # noqa: BLE001
                logger.debug("hook HTTP 探测失败: %s", ex)
        return False

    def call(self, path: str, data: dict | None = None, method: str = "POST",
             timeout: float | None = None) -> Any:
        timeout = self.timeout if timeout is None else timeout
        if not self.active:
            if not self.probe():
                raise HookUnavailable(
                    "Hook 通道不可达：请确认微信已带 "
                    "RecvType=1 CallBackURL=... 启动，且 hook 正在运行"
                    + ("（hook-queue 目录不存在）" if self.mode != "http" and not self.queue_ready else ""))
        first = self.active
        try:
            return self._call_active(first, path, data, method, timeout)
        except Exception as ex:  # noqa: BLE001
            p = str(path or "").split("?")[0]
            # 发送类接口不可跨通道重试（可能已执行），只让下次调用重新探测
            if p in ("/SendTextMsg", "/SendImgMsg", "/SendVoiceMsg", "/ForwardXMLMsg"):
                self.active = ""
                raise
            if self.mode != "auto":
                raise
            other = "http" if first == "queue" else "queue"
            logger.debug("Hook %s 通道失败（%s），尝试 %s", first, ex, other)
            self.active = other
            return self._call_active(other, path, data, method, timeout)

    def _call_active(self, mode: str, path: str, data: dict | None, method: str,
                     timeout: float) -> Any:
        if mode == "queue":
            return self._call_queue(path, data, method, timeout)
        return self._call_http(path, data, method, timeout)

    # ---- 文件队列 ----
    @staticmethod
    def _queue_op(path: str, data: dict | None, method: str) -> dict:
        p = str(path or "").split("?")[0]
        payload = data or {}
        if p == "/QueryDB/status" or p.endswith("/QueryDB/status"):
            return {"op": "status"}
        if p == "/QueryDB/execute" or p.endswith("/QueryDB/execute"):
            return {
                "op": "queryDB",
                "optDbName": payload.get("optDbName", ""),
                "SQL": payload.get("SQL", ""),
            }
        if p in ("/Ping", "/ping") or p.endswith("/ping"):
            return {"op": "ping"}
        if p == "/QueryDB/debug" or p.endswith("/QueryDB/debug"):
            return {"op": "dbs"}
        return {
            "op": "http",
            "method": str(method or "POST").upper(),
            "path": p,
            "body": payload,
        }

    def _call_queue(self, path: str, data: dict | None, method: str,
                    timeout: float) -> Any:
        if not self.queue_ready:
            raise HookUnavailable(f"hook-queue 目录不存在: {self.queue_dir or '(未配置 client_dir)'}")
        op = self._queue_op(path, data, method)
        dir_ = self.queue_dir
        os.makedirs(dir_, exist_ok=True)
        rid = f"{int(time.time() * 1000):x}-{uuid.uuid4().hex[:8]}"
        req = os.path.join(dir_, f"req-{rid}.json")
        res = os.path.join(dir_, f"res-{rid}.json")
        tmp = req + ".tmp"
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump({"id": rid, **op}, f, ensure_ascii=False)
        os.replace(tmp, req)
        deadline = time.time() + timeout
        try:
            while time.time() < deadline:
                if os.path.exists(res):
                    try:
                        raw = Path(res).read_text(encoding="utf-8", errors="replace")
                    finally:
                        try:
                            os.unlink(res)
                        except OSError:
                            pass
                    try:
                        body = json.loads(raw)
                    except json.JSONDecodeError as ex:
                        raise HookError(f"队列返回非法 JSON: {ex}") from ex
                    if body.get("ok") is False:
                        raise HookError(str(body.get("error") or "队列执行失败"))
                    return body.get("data", body)
                time.sleep(0.06)
        finally:
            try:
                if os.path.exists(req):
                    os.unlink(req)
            except OSError:
                pass
        raise HookUnavailable(
            f"hook-queue 超时（{timeout:.1f}s）：{op.get('op')}。hook 可能没在轮询。")

    # ---- HTTP ----
    def _call_http(self, path: str, data: dict | None, method: str,
                   timeout: float) -> Any:
        url = self.base_url + (path if str(path).startswith("/") else "/" + str(path))
        body = None
        headers = {"Content-Type": "application/json", "Connection": "close"}
        if str(method).upper() != "GET":
            body = json.dumps(data or {}, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(url, data=body, headers=headers,
                                     method=str(method).upper())
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                raw = resp.read().decode("utf-8", "replace")
        except urllib.error.URLError as ex:
            raise HookUnavailable(f"HTTP 请求失败 {url}: {ex}") from ex
        try:
            return json.loads(raw)
        except json.JSONDecodeError:
            return {"raw": raw}


# ---------------------------------------------------------------- 回调服务

class _CallbackHandler(BaseHTTPRequestHandler):
    def do_POST(self) -> None:  # noqa: N802
        try:
            n = int(self.headers.get("Content-Length") or 0)
            body = self.rfile.read(n) if n else b""
        except Exception:  # noqa: BLE001
            body = b""
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.end_headers()
        try:
            self.wfile.write(b"ok")
        except Exception:  # noqa: BLE001
            pass
        backend = getattr(self.server, "backend", None)
        if backend is None:
            return
        try:
            ev = json.loads(body.decode("utf-8", "replace"))
        except Exception:  # noqa: BLE001
            return
        try:
            backend._on_callback(ev)  # noqa: SLF001
        except Exception as ex:  # noqa: BLE001
            logger.warning("回调处理异常: %s", ex)

    def log_message(self, *_args: Any) -> None:  # 静默访问日志
        return


class _CallbackServer(ThreadingHTTPServer):
    allow_reuse_address = True
    daemon_threads = True


# ---------------------------------------------------------------- 后端

class HookBackend:
    """mengyunqwq/wechat-hook 后端。"""

    name = "hook"
    supports_at = True  # 支持 atlist 真 @

    # 判定为“库损坏”的表暂停扫描后，每隔多久复检一次是否恢复
    _BROKEN_PROBE_SECONDS = 600

    def __init__(self, hook_config: dict[str, Any] | None = None,
                 cache_dir: str | None = None, bind_callback: bool = True,
                 **_: Any):
        # bind_callback=False：只读本地缓存会话列表（桌面端“刷新群列表”用），
        # 不监听回调端口、不连微信库，避免与正在运行的机器人争抢 18998 端口
        self.bind_callback = bool(bind_callback)
        cfg = dict(hook_config or {})
        self.base_url = str(cfg.get("base_url") or "http://127.0.0.1:30001")
        self.callback_port = int(cfg.get("callback_port") or 18998)
        self.client_dir = str(cfg.get("client_dir") or "")
        self.transport_mode = str(cfg.get("transport") or "auto")
        self.timeout = float(cfg.get("timeout_seconds") or 10)
        self.poll_seconds = float(cfg.get("poll_seconds") or 2)
        self.hires_dir = str(cfg.get("hires_dir") or "")
        # 高清图（CDN 重放）输出目录：不要求用户手填，自动从微信客户端目录推导
        self._hires_dirs = self._resolve_hires_dirs()
        self.image_root = str(cfg.get("image_root") or "")
        self.self_wxid_cfg = str(cfg.get("self_wxid") or "")
        self._self_name = str(cfg.get("self_name") or "")
        self.name_refresh_seconds = float(cfg.get("name_refresh_seconds") or 300)
        self.db_poll = bool(cfg.get("db_poll", True))
        self._room_map_cfg = dict(cfg.get("room_map") or {})
        self._contact_map_cfg = dict(cfg.get("contact_map") or {})

        base = Path(__file__).resolve().parent.parent
        self._cache_dir = Path(cache_dir) if cache_dir else (base / "cache" / "hook_media")
        self._data_dir = base / "data"
        self._decoder_script = base / "tools" / "decode_wechat_image.py"
        self._names_path = self._data_dir / "hook_names.json"
        self._cache_dir.mkdir(parents=True, exist_ok=True)
        self._data_dir.mkdir(parents=True, exist_ok=True)

        self._transport = _Transport(self.base_url, self.client_dir,
                                     self.transport_mode, self.timeout)
        self._lock = threading.Lock()
        self._queues: dict[str, deque[WeChatMessage]] = {}
        self._seen: deque[str] = deque(maxlen=8000)
        self._seen_set: set[str] = set()
        self._rooms: dict[str, str] = {}
        self._contacts: dict[str, str] = {}
        self._self_wxid = ""
        self.logged_in = False
        self._last_callback = 0.0
        self._last_name_refresh = 0.0
        self._name_refresh_failed_at = 0.0
        self._server: _CallbackServer | None = None
        self._server_thread: threading.Thread | None = None
        self._closed = False

        # ---- 数据库轮询（该构建的收消息主路径）----
        self._table_map_path = self._data_dir / "hook_table_map.json"
        self._cursors_path = self._data_dir / "hook_cursors.json"
        self._poller: threading.Thread | None = None
        self._poll_stop = threading.Event()
        self._poll_wake = threading.Event()  # Hook 写库通知：立即重扫/轮询
        self._db_lock = threading.Lock()
        # 消息库分片集合：微信 4.x 按 message_N.db 分片，新会话表会落进新分片，
        # 只盯单一分片会漏掉其他分片里的会话消息
        self._shards: set[str] = set()
        self._tables: dict[str, dict[str, Any]] = {}
        # 发送者映射按分片隔离：Name2Id 的 rowid 是分片内编号，跨分片会撞号
        self._sender_maps: dict[str, dict[str, str]] = {}
        # 写库通知触发的定向扫描目标 {(db, table)}：hook 是“通知式”推送（不抓值，
        # 只告知哪张表写库），收到通知只查对应那一张表（~300ms），
        # 不再唤醒 69 表全量扫描（全量一轮 20s+，是消息延迟的根源）
        self._priority: set[tuple[str, str]] = set()
        self._by_hash: dict[str, str] = {}
        self._cursors: dict[str, int] = {}
        self._last_db_init = 0.0
        # 最近一次见到的消息库分片列表：用于空闲期快查"库状态是否变化"
        self._known_shards: list[str] = []
        # 机器人启动定界：进程内首次成功建表索引前为 True。启动阶段各表游标
        # 一律推到当前最大 local_id，跳过停机期间已入库的积压消息（不回补不回复）
        self._startup_pending = True

        # ---- 微信进程存活监控：重启即自动重连并重算游标 ----
        self._wx_watch: threading.Thread | None = None
        self._wx_watch_stop = threading.Event()
        self._wx_last_pids: set[int] = set()
        self._restart_since = 0.0     # 最近一次检测到微信重启的时刻
        self._db_reset_pending = False  # 下次 _init_db 时按重启时刻重算游标

    # ------------------------------ 生命周期
    def connect(self) -> bool:
        self._load_names()
        if not self.bind_callback:
            # 只读缓存模式：不占回调端口、不连数据库，直接返回本地已知会话
            logger.info("Hook 后端以只读缓存模式启动（会话 %d 个，不绑定回调端口）",
                        len(self._rooms) + len(self._contacts))
            return True
        self._start_callback_server()

        if not self._transport.probe():
            self._stop_callback_server()
            raise BackendUnavailableError(
                "Hook 后端不可用：未发现 hook-queue 或 HTTP 端口。请确认微信带 "
                "`RecvType=1 CallBackURL=http://127.0.0.1:%d/recv` 启动，"
                "并在 config.hook 里填对 client_dir（微信客户端目录）。"
                % self.callback_port)

        # 自身 wxid：以“当前登录微信”自动识别为准，配置值仅作兜底。
        # 配置若与自动识别不一致，说明填错了——错值会导致把用户消息当自身回显全部丢弃，
        # 因此这里以自动识别为准，并对不一致的配置给出告警。
        auto_self = self._guess_self_wxid()
        if auto_self:
            self._self_wxid = auto_self
            if self.self_wxid_cfg and self.self_wxid_cfg != auto_self:
                logger.warning("config.hook.self_wxid=%s 与当前登录微信 %s 不一致，已改用实际登录账号",
                               self.self_wxid_cfg, auto_self)
        elif self.self_wxid_cfg:
            self._self_wxid = self.self_wxid_cfg

        logger.info("机器人自身 wxid=%s（%s）", self._self_wxid or "未识别",
                    "自动识别" if auto_self else "取自配置")
        logger.info("Hook 后端已连接（通道=%s，回调端口=%d，client_dir=%s）",
                    self._transport.active, self.callback_port, self.client_dir or "未配置")
        if not self._self_wxid:
            logger.warning("未能确定机器人自身 wxid：将暂由首条消息发送者推断，"
                           "可能把自己发出的消息当成用户消息处理")
        self._refresh_names_async()
        if self.db_poll:
            # 开启 Hook 写库通知（hook-push.on）：新会话表出现时立即重扫，不等 30 秒轮询
            if self.client_dir:
                marker = os.path.join(self.client_dir, "hook-push.on")
                try:
                    if not os.path.exists(marker):
                        open(marker, "w").close()
                        logger.info("已开启 Hook 写库通知：%s", marker)
                except OSError as ex:  # noqa: BLE001
                    logger.debug("创建 hook-push.on 失败: %s", ex)
            self._start_db_poller()
        # 微信进程存活监控与收消息方式无关：回调/轮询两种模式都需在微信重启后自愈
        self._start_wx_watch()
        return True

    def close(self) -> None:
        self._closed = True
        self._poll_stop.set()
        self._poll_wake.set()
        self._wx_watch_stop.set()
        self._save_names()
        self._stop_callback_server()

    # ------------------------------ 会话 / 消息
    def iter_sessions(self) -> Iterator[str]:
        names: list[str] = []
        seen: set[str] = set()
        for cid, name in list(self._rooms.items()) + list(self._contacts.items()):
            display = name or cid
            if display and display not in seen:
                seen.add(display)
                names.append(display)
        return iter(names)

    def iter_session_items(self) -> list[tuple[str, str]]:
        """[(会话 id, 显示名)]：监听列表存 id（群改名不受影响），界面展示用名字。"""
        items: list[tuple[str, str]] = []
        seen: set[str] = set()
        for cid, name in list(self._rooms.items()) + list(self._contacts.items()):
            if not cid or cid in seen:
                continue
            seen.add(cid)
            items.append((cid, name or cid))
        return items

    def chat_id_of(self, chat: str) -> str:
        """显示名或 id → 会话 id（群为 xxx@chatroom）。"""
        return self._chat_id(chat)

    def display_name(self, chat: str) -> str:
        """会话 id → 当前显示名；群改名后这里返回新名字。"""
        return self._display(self._chat_id(chat))

    def pending_chats(self) -> list[tuple[str, str, bool]]:
        """返回当前有待读消息的会话：[(chat_id, 显示名, 是否群)]。

        供上层处理“未加入监听列表”的私聊/管理员指令——Hook 会推送所有会话，
        但主循环只主动拉取监听群，这里把剩余队列暴露出来。
        """
        with self._lock:
            return [(cid, self._display(cid), cid.endswith(_GROUP_SUFFIX))
                    for cid, q in self._queues.items() if q]

    def get_messages(self, chat: str, limit: int | None = None,
                     assume_switched: bool = False, skip_bot: int = 0,
                     include_media: bool = False) -> list[WeChatMessage]:
        cid = self._chat_id(chat)
        with self._lock:
            q = self._queues.get(cid)
            items = list(q) if q else []
            if q:
                q.clear()
        if not include_media:
            items = [m for m in items if m.type == MessageType.TEXT]
        if limit is not None and len(items) > limit:
            items = items[-limit:]
        if self._need_refresh_names():
            self._refresh_names_async()
        return items

    def send_text(self, chat: str, text: str, at_wxids: list[str] | None = None) -> bool:
        payload: dict[str, Any] = {"wxidorgid": self._chat_id(chat), "msg": text}
        ids = [x for x in (at_wxids or []) if x]
        if ids:
            payload["atlist"] = ",".join(ids)
        try:
            r = self._transport.call("/SendTextMsg", payload)
        except Exception as ex:  # noqa: BLE001
            logger.warning("Hook 发送文本失败: %s", ex)
            return False
        ret = int((r or {}).get("ret", -1)) if isinstance(r, dict) else -1
        if ret != 0:
            logger.warning("Hook 发送文本返回 ret=%s: %s", ret, r)
        return ret == 0

    def send_file(self, chat: str, file_path: str) -> bool:
        try:
            r = self._transport.call("/SendImgMsg",
                                     {"wxidorgid": self._chat_id(chat), "path": file_path})
        except Exception as ex:  # noqa: BLE001
            logger.warning("Hook 发送文件失败: %s", ex)
            return False
        return isinstance(r, dict) and int(r.get("ret", -1)) == 0

    def mark_session_read(self) -> bool:
        """Hook 通道无需清未读，保留为 no-op 供上层兼容调用。"""
        return True

    # ------------------------------ 图片
    def fetch_image(self, msg: WeChatMessage) -> str | None:
        """返回图片本地路径（供上层 PIL 打开）。失败返回 None，不抛错。"""
        if msg.media_path and Path(msg.media_path).is_file():
            return msg.media_path
        ts = int(getattr(msg, "timestamp", 0) or 0)
        chat_id = getattr(msg, "chat_id", "") or self._chat_id(msg.chat)

        # 1) hires provider 目录（未加密 JPEG，文件名带 roomId 与秒级时间戳）
        p = self._find_hires(chat_id, ts)
        if p:
            logger.info("[%s] 图片命中 hires 目录: %s", msg.chat, p)
            return p
        # 2) 回调 XML 里的 CDN 地址（无需解密，最通用）
        p = self._fetch_cdn_image(msg.media_xml)
        if p:
            logger.info("[%s] 图片经 CDN 下载: %s", msg.chat, p)
            return p
        # 3) 本地 .dat 解密：微信常在几十秒后才把 _h/原图下完，等一会儿重试
        for attempt in range(4):
            # CDN 重放可能比消息入库晚几百毫秒落盘，每轮顺带复查一次
            p = self._find_hires(chat_id, ts)
            if p:
                logger.info("[%s] 图片命中 hires 目录: %s", msg.chat, p)
                return p
            p = self._decode_local_dat(chat_id, ts)
            if p:
                logger.info("[%s] 图片经本地解密: %s", msg.chat, p)
                return p
            if attempt < 3:
                time.sleep(10)
        logger.warning("[%s] 未能取得图片（本地只有缩略图或原图未下载）", msg.chat)
        return None

    def _resolve_hires_dirs(self) -> list[str]:
        """自动推导 CDN 重放（高清原图）的输出目录。

        探针 `StartC2CDownload` 重放会把原图写成
        `<会话id>_<unix秒>_<localId>_<seq>_hd_s<槽位>.dat`，但目录来源有好几种，
        且 `hook-cdn-replay.dir` 只在微信启动时读一次（之后再改不生效），
        所以这里把所有可能位置都列出来，查找时逐个尝试：
          1. `hook.hires_dir` 显式配置（兼容老配置）
          2. `<微信客户端目录>\\cdndl-replay`
          3. `<微信客户端目录>\\hook-cdn-replay.dir` 里写的目录
          4. `D:\\cdndl-replay`（探针硬编码默认值）
        """
        cands: list[str] = []

        def add(path: str) -> None:
            path = (path or "").strip().strip('"')
            if path and path not in cands:
                cands.append(path)

        add(self.hires_dir)
        if self.client_dir:
            add(os.path.join(self.client_dir, "cdndl-replay"))
            dir_file = os.path.join(self.client_dir, "hook-cdn-replay.dir")
            try:
                if os.path.isfile(dir_file):
                    add(Path(dir_file).read_text(encoding="utf-8-sig", errors="replace").splitlines()[0])
            except (OSError, IndexError):
                pass
        add(r"D:\cdndl-replay")
        return cands

    def _find_hires(self, chat_id: str, ts: int) -> str | None:
        if not self._hires_dirs:
            return None
        if ts > 1e12:
            ts = ts // 1000
        candidates: list[tuple[float, int, str]] = []
        for hires_dir in self._hires_dirs:
            if not os.path.isdir(hires_dir):
                continue
            try:
                names = os.listdir(hires_dir)
            except OSError:
                continue
            for name in names:
                if not name.endswith(".dat") or "hdvideo" in name:
                    continue
                m = re.match(r"^(.+)_(\d{10})_(\d+)_(\d+)_.*\.dat$", name)
                if not m or m.group(1) != chat_id:
                    continue
                if abs(int(m.group(2)) - ts) > 5:
                    continue
                path = os.path.join(hires_dir, name)
                try:
                    size = os.path.getsize(path)
                except OSError:
                    continue
                if size < 3000:
                    continue
                candidates.append((abs(int(m.group(2)) - ts), -size, path))
        if not candidates:
            return None
        candidates.sort()
        return candidates[0][2]

    def _fetch_cdn_image(self, xml: str) -> str | None:
        if not xml:
            return None
        attrs = dict(re.findall(r'(\w+)="([^"]*)"', xml))
        urls: list[str] = []
        for key in _IMAGE_KEYS:
            url = html.unescape(attrs.get(key, "") or "")
            if re.match(r"^https?://", url, re.I) and url not in urls:
                urls.append(url)
        if not urls:
            return None
        best: tuple[int, bytes, str] | None = None
        for url in urls[:3]:
            data = self._download(url)
            if not data or len(data) < 100 or not _is_image_bytes(data):
                continue
            area = _image_area(data)
            if best is None or area > best[0]:
                best = (area, data, url)
            if area >= 1200 * 1200:
                break
        if not best:
            return None
        ext = _image_ext(best[1])
        out = self._cache_dir / f"cdn-{int(time.time() * 1000)}-{uuid.uuid4().hex[:6]}.{ext}"
        out.write_bytes(best[1])
        return str(out)

    @staticmethod
    def _download(url: str) -> bytes | None:
        try:
            req = urllib.request.Request(url, headers={"User-Agent": "MicroMessenger"})
            with urllib.request.urlopen(req, timeout=25) as resp:
                if resp.status != 200:
                    return None
                return resp.read(8 * 1024 * 1024 + 1)
        except Exception as ex:  # noqa: BLE001
            logger.debug("CDN 图片下载失败 %s: %s", url[:60], ex)
            return None

    def _decode_local_dat(self, chat_id: str, ts: int) -> str | None:
        if not self.image_root or not os.path.isdir(self.image_root):
            return None
        if ts > 1e12:
            ts = ts // 1000
        attach = os.path.join(self.image_root, "msg", "attach",
                              hashlib.md5(chat_id.encode("utf-8")).hexdigest())
        if not os.path.isdir(attach):
            return None
        best: list[tuple[float, int, str]] = []
        try:
            for month in os.listdir(attach):
                img_dir = os.path.join(attach, month, "Img")
                if not os.path.isdir(img_dir):
                    continue
                for name in os.listdir(img_dir):
                    if not name.endswith(".dat"):
                        continue
                    path = os.path.join(img_dir, name)
                    try:
                        mtime = os.path.getmtime(path)
                    except OSError:
                        continue
                    delta = abs(mtime - ts) if ts else 0
                    if delta > 1800:
                        continue
                    # 原图(2) > _h(1) > _t(0)
                    rank = 0 if name.endswith("_t.dat") else (1 if name.endswith("_h.dat") else 2)
                    best.append((delta, -rank, path))
        except OSError:
            return None
        if not best:
            return None
        best.sort()
        for _delta, _rank, src in best[:4]:
            dst = self._cache_dir / f"dat-{int(time.time() * 1000)}-{uuid.uuid4().hex[:6]}.jpg"
            # 1) hook 内部解密（部分构建可用）
            try:
                r = self._transport.call("/Decode_Pic", {"src_path": src, "dst_path": str(dst)})
                if isinstance(r, dict) and int(r.get("ret", -1)) == 0 and _valid_image_file(str(dst)):
                    return str(dst)
            except Exception as ex:  # noqa: BLE001
                logger.debug("Decode_Pic 失败: %s", ex)
            try:
                if dst.exists():
                    dst.unlink()
            except OSError:
                pass
            # 2) 内存取密钥的 Python 解密（Decode_Pic 失效时）
            out = self._run_image_decoder(src, dst)
            if out:
                return out
        logger.debug("本地 .dat 解密失败（原图可能还没下载）")
        return None

    def _run_image_decoder(self, src: str, dst: Path) -> str | None:
        script = self._decoder_script
        if not script.is_file():
            return None
        env = os.environ.copy()
        if self.client_dir:
            exe = os.path.join(self.client_dir, "Weixin.exe")
            if os.path.isfile(exe):
                env["WECHAT_EXE"] = exe
        if self.image_root:
            env["WECHAT_ATTACH_DIR"] = os.path.join(self.image_root, "msg", "attach")
        try:
            proc = subprocess.run(
                [sys.executable, str(script), src, str(dst)],
                env=env, capture_output=True, text=True, timeout=120,
                encoding="utf-8", errors="replace",
            )
        except Exception as ex:  # noqa: BLE001
            logger.warning("图片解密脚本执行失败: %s", ex)
            return None
        if proc.returncode == 0 and _valid_image_file(str(dst)):
            logger.info("图片已用内存密钥解密: %s", dst)
            return str(dst)
        logger.debug("图片解密脚本返回 %s: %s", proc.returncode,
                     ((proc.stdout or "") + (proc.stderr or ""))[-300:])
        try:
            if dst.exists():
                dst.unlink()
        except OSError:
            pass
        return None

    # ------------------------------ 回调归一化
    def _on_callback(self, ev: dict[str, Any]) -> None:
        if not isinstance(ev, dict):
            return
        if ev.get("t") == "msg":
            # Hook 写库通知（通知式推送，不抓值）：{t:'msg', db, table, ts}。
            # 已知表：登记定向扫描目标，轮询线程只查这一张表（秒级捡起）；
            # 未知表（新群/新私聊建表）：触发多分片表发现（全量 init）。
            table = str(ev.get("table") or "")
            db = str(ev.get("db") or "")
            try:
                with self._db_lock:
                    info = self._tables.get(table)
                    if info is not None:
                        self._priority.add((db or str(info.get("db") or ""), table))
                        known = True
                    else:
                        known = False
            except Exception:  # noqa: BLE001
                known = False
            if not known:
                self._last_db_init = 0.0
            self._poll_wake.set()
            return
        try:
            mtype = int(ev.get("type") or 0)
        except (TypeError, ValueError):
            return
        if mtype not in _REAL_TYPES:
            return

        self.logged_in = True
        self._last_callback = time.time()
        # 回调事件里的 wxid 语义不可靠（可能是发送者而非自身），不再据此推断自身身份，
        # 否则会把用户误判为“自己”而丢弃其全部消息。自身 wxid 统一以数据库路径为准。
        if not self._self_wxid:
            recv_wxid = str(ev.get("wxid") or "")
            if recv_wxid:
                logger.debug("回调事件 wxid=%s（未采用为自身身份）", recv_wxid)

        msgid = str(ev.get("msgid") or "")
        ts = int(ev.get("timestamp") or 0)
        # 微信重启前的消息一律不回复：以重启检测时刻为界，掉线期间积压、
        # 以及重启后微信回同步的旧消息（create_time 早于重启时刻）全部丢弃。
        # 游标下压只保证重启后新消息可读，这里负责把界前的消息滤掉。
        since = int(self._restart_since or 0)
        if since and ts and ts < since:
            logger.debug("丢弃微信重启前消息（create_time=%s < 重启时刻=%s）：%s",
                         ts, since, msgid)
            return
        key = f"{msgid}:{ts}"
        if msgid:
            with self._lock:
                if key in self._seen_set:
                    return
                self._seen_set.add(key)
                self._seen.append(key)
                while len(self._seen_set) > len(self._seen):
                    self._seen_set.discard(self._seen.popleft())

        roomid = str(ev.get("roomid") or "")
        sender = str(ev.get("sender") or "")
        is_group = bool(roomid)
        chat_id = roomid if is_group else sender
        if not chat_id:
            return
        content = str(ev.get("content") or "")

        text = content
        if is_group:
            i = content.find(":\n")
            if 0 < i < 64:
                text = content[i + 2:]

        msg_type = _TYPE_MAP.get(mtype, MessageType.TEXT)
        is_self = bool(self._self_wxid and sender == self._self_wxid)
        sender_name = "self" if is_self else (self._contact_name(sender) or sender)
        if msg_type != MessageType.TEXT:
            text = _TYPE_PLACEHOLDER.get(msg_type, text)

        at_self = False
        if is_group:
            names = [n for n in (self._self_name, self._self_wxid) if n]
            at_self = any(("@" + n) in content for n in names) or ("@所有人" in content)

        # 记住见过的群/联系人（该构建的群列表接口常不可用）
        changed = False
        if is_group and roomid not in self._rooms:
            self._rooms[roomid] = self._room_name(roomid) or roomid
            changed = True
        if sender and not is_group and not is_self and sender not in self._contacts:
            self._contacts[sender] = self._contact_name(sender) or sender
            changed = True
        if changed:
            self._save_names()

        # 自己发出的消息（含机器人回复的回显）不进业务队列，避免自问自答
        if is_self:
            return

        msg = WeChatMessage(
            id=msgid or f"{chat_id}:{ts}:{uuid.uuid4().hex[:6]}",
            chat=self._display(chat_id),
            sender=sender_name,
            content=text,
            type=msg_type,
            sender_id=sender,
            chat_id=chat_id,
            media_xml=content if msg_type in _MEDIA_TYPES else "",
            at_self=at_self,
            timestamp=ts,
        )
        with self._lock:
            self._queues.setdefault(chat_id, deque()).append(msg)
            # 防御：单个会话积压无限增长（上层异常未消费）
            if len(self._queues[chat_id]) > 5000:
                self._queues[chat_id].popleft()

    # ------------------------------ 名称
    def _display(self, chat_id: str) -> str:
        if chat_id.endswith(_GROUP_SUFFIX):
            return self._rooms.get(chat_id) or chat_id
        return self._contacts.get(chat_id) or chat_id

    def _room_name(self, room_id: str) -> str:
        return self._rooms.get(room_id, "")

    def _contact_name(self, wxid: str) -> str:
        return self._contacts.get(wxid, "")

    def _chat_id(self, chat: str) -> str:
        """显示名 → 会话 id；本身像 id 或找不到时原样返回。"""
        chat = str(chat or "").strip()
        if not chat:
            return chat
        if chat.endswith(_GROUP_SUFFIX) or chat.startswith("wxid_"):
            return chat
        for cid, name in self._rooms.items():
            if name == chat:
                return cid
        for cid, name in self._contacts.items():
            if name == chat:
                return cid
        return chat

    def _load_names(self) -> None:
        try:
            data = json.loads(self._names_path.read_text(encoding="utf-8"))
            self._rooms.update({str(k): str(v) for k, v in (data.get("rooms") or {}).items()})
            self._contacts.update({str(k): str(v) for k, v in (data.get("contacts") or {}).items()})
        except Exception:  # noqa: BLE001
            pass
        for k, v in self._room_map_cfg.items():
            if k and v:
                self._rooms[str(k)] = str(v)
        for k, v in self._contact_map_cfg.items():
            if k and v:
                self._contacts[str(k)] = str(v)

    def _save_names(self) -> None:
        try:
            payload = {"rooms": self._rooms, "contacts": self._contacts,
                       "updatedAt": time.strftime("%Y-%m-%dT%H:%M:%S")}
            tmp = self._names_path.with_suffix(".tmp")
            tmp.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
            os.replace(tmp, self._names_path)
        except Exception:  # noqa: BLE001
            pass

    def _need_refresh_names(self) -> bool:
        return time.time() - self._last_name_refresh >= self.name_refresh_seconds

    def _refresh_names_async(self) -> None:
        if self._closed:
            return
        self._last_name_refresh = time.time()
        t = threading.Thread(target=self._refresh_names, daemon=True)
        t.start()

    def _refresh_names(self) -> None:
        """从 contact_fts.db 补群名/昵称；失败后 30 秒内不再重试。

        微信刚启动时 contact_fts.db 往往尚未打开（懒加载），启动即刷会失败——
        失败必须可见并快速重试，否则联系人一直缺失，@/显示名会退化为 wxid。"""
        if time.time() - self._name_refresh_failed_at < 60:
            return
        rows: list[dict[str, Any]] = []
        try:
            rows = self._query(
                "contact_fts.db",
                "SELECT n.username AS id, c.c0 AS name "
                "FROM name2id n JOIN contact_fts_v5_content c ON c.id = n.rowid",
            )
        except Exception as ex:  # noqa: BLE001
            logger.debug("contact_fts.db 昵称查询失败: %s", ex)
        if not rows:
            try:
                rows = self._query(
                    "MicroMsg.db",
                    "SELECT UserName AS id, COALESCE(NULLIF(Remark,''), NickName) AS name FROM Contact",
                )
            except Exception as ex:  # noqa: BLE001
                logger.debug("MicroMsg.db 昵称查询失败: %s", ex)
        if not rows:
            logger.warning("联系人/群名查询无数据（contact_fts.db/MicroMsg.db 均不可用，"
                           "微信可能尚未打开通讯录库），昵称暂用 wxid，30 秒后重试")
            self._name_refresh_failed_at = time.time()
            # 失败后 30 秒重试（原节流 300 秒太慢，短会话内永远拿不到昵称）
            self._last_name_refresh = time.time() - self.name_refresh_seconds + 30.0
            return
        changed = False
        for row in rows or []:
            if not isinstance(row, dict):
                continue
            cid = str(row.get("id") or row.get("username") or "")
            if not cid:
                continue
            raw = str(row.get("name") or "")
            name = next((x.strip() for x in re.split(r"[\x08]+", raw) if x.strip()), "")
            if not name:
                continue
            target = self._rooms if cid.endswith(_GROUP_SUFFIX) else self._contacts
            if cid.endswith("@openim"):
                continue
            if target.get(cid) != name:
                target[cid] = name
                changed = True
        if changed:
            self._save_names()
            logger.info("Hook 名称缓存已更新：群 %d / 联系人 %d",
                        len(self._rooms), len(self._contacts))

    def _query(self, db: str, sql: str) -> list[dict[str, Any]]:
        r = self._transport.call("/QueryDB/execute", {"optDbName": db, "SQL": sql},
                                 timeout=max(self.timeout, 15))
        if isinstance(r, dict):
            st = r.get("status")
            if st is not None and int(st) != 0:
                raise HookError(str(r.get("desc") or f"QueryDB status={st}"))
            data = r.get("data")
            if isinstance(data, list):
                return data
        return []

    # ------------------------------ 微信进程存活监控
    @staticmethod
    def _weixin_pids() -> set[int]:
        """当前 Weixin.exe 进程 PID 集合。psutil 优先，缺失或异常时退回 tasklist。"""
        try:
            import psutil
            pids = set()
            for p in psutil.process_iter(["pid", "name"]):
                try:
                    if (p.info.get("name") or "").lower() in ("weixin.exe", "wechat.exe"):
                        pids.add(int(p.info["pid"]))
                except (psutil.NoSuchProcess, psutil.AccessDenied, psutil.ZombieProcess):
                    continue
            return pids
        except Exception:  # noqa: BLE001
            pass  # 未安装或调用异常：回退 tasklist
        try:
            out = subprocess.run(
                ["tasklist", "/FI", "IMAGENAME eq Weixin.exe", "/FO", "CSV", "/NH"],
                capture_output=True, text=True, timeout=8,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            pids = set()
            for line in (out.stdout or "").splitlines():
                parts = [x.strip('"') for x in line.split('","')]
                if len(parts) >= 2 and parts[0].lower() == "weixin.exe" and parts[1].isdigit():
                    pids.add(int(parts[1]))
            return pids
        except Exception as ex:  # noqa: BLE001
            logger.debug("读取 Weixin 进程列表失败: %s", ex)
            return set()

    def _start_wx_watch(self) -> None:
        if self._wx_watch and self._wx_watch.is_alive():
            return
        self._wx_watch_stop.clear()
        self._wx_last_pids = self._weixin_pids()
        self._wx_watch = threading.Thread(target=self._wx_watch_loop, daemon=True)
        self._wx_watch.start()
        logger.info("微信进程监控已启动（当前 PID=%s）",
                    sorted(self._wx_last_pids) or "无")

    def _wx_watch_loop(self) -> None:
        """检测微信重启：PID 集合整体更换（旧 PID 全部消失）即判定重启。

        仅在“旧 PID 与新 PID 无交集且新集合非空”时触发，避免任务管理器瞬时抖动误判。
        """
        while not self._closed and not self._wx_watch_stop.is_set():
            if self._wx_watch_stop.wait(10.0):
                break
            cur = self._weixin_pids()
            prev = self._wx_last_pids
            if not cur:
                # 微信不存在（完全退出/重启间隙）：保留 prev，等待其重新出现再比较
                self._wx_last_pids = prev
                continue
            if prev and not (cur & prev):
                logger.warning("检测到微信进程重启（旧 PID=%s → 新 PID=%s），"
                               "自动重连并以重启时刻为界重算游标", sorted(prev), sorted(cur))
                self._on_wechat_restart()
            self._wx_last_pids = cur

    def _on_wechat_restart(self) -> None:
        """微信重启后的自愈：断开旧通道、强制重扫库表、按重启时刻重算游标。"""
        self._restart_since = time.time()
        self._db_reset_pending = True
        with self._db_lock:
            self._tables = {}
            self._shards = set()
            self._priority.clear()
            self._last_db_init = 0.0
        # 让 Transport 下一次调用重新探测通道（微信重启后旧通道可能已失效）
        try:
            self._transport.active = ""
        except Exception:  # noqa: BLE001
            pass
        if not self.db_poll:
            # 未启用数据库轮询时靠回调，重启后仅重置登录态即可
            self.logged_in = False
        self._poll_wake.set()

    def _prune_invalid_cursors(self) -> None:
        """微信重启后：把有效游标下压到“重启前最后一条消息”。

        重启会触发数据库修复/WAL 重放，local_id 可能回退。若沿用旧游标（可能超前）
        会把重启后的新消息当历史吞掉。以 create_time < 重启时刻 的最大 local_id 为基线，
        保证重启后新消息都能被读到。界前的旧消息（掉线期间积压、重启后微信回同步的
        create_time 早于重启时刻的消息）不在此处跳过——游标仅下压不上调，这些行仍会被
        轮询读到，由 _on_callback 的重启时间界过滤统一丢弃，不回复。"""
        since = int(self._restart_since or 0)
        if not self._shards or not since:
            return
        with self._db_lock:
            tables = list(self._tables.keys())
        adjusted = 0
        for table in tables:
            with self._db_lock:
                info = self._tables.get(table)
                shard = str(info.get("db") or "") if info else ""
            if not shard:
                continue
            try:
                rows = self._query(
                    shard,
                    f"SELECT COALESCE(MAX(local_id),0) AS m FROM {table} "
                    f"WHERE create_time < {since}")
                base = int((rows[0] or {}).get("m") or 0) if rows else 0
            except HookError:
                continue
            with self._db_lock:
                info = self._tables.get(table)
                if not info:
                    continue
                old_cur = int(info.get("lastId") or 0)
                new_cur = min(old_cur, base) if old_cur else base
                if new_cur != old_cur:
                    info["lastId"] = new_cur
                    self._cursors[table] = new_cur
                    adjusted += 1
        if adjusted:
            self._save_db_cache()
            logger.info("微信重启游标校准完成：%d 个会话表游标已下压到重启前最后一条", adjusted)

    # ------------------------------ 数据库轮询（收消息）
    def _start_db_poller(self) -> None:
        if self._poller and self._poller.is_alive():
            return
        self._poll_stop.clear()
        self._poller = threading.Thread(target=self._poll_loop, daemon=True)
        self._poller.start()

    def _poll_loop(self) -> None:
        fails = 0
        while not self._closed and not self._poll_stop.is_set():
            try:
                with self._db_lock:
                    priority = list(self._priority)
                    self._priority.clear()
                got = 0
                if priority and self._tables:
                    # 通知驱动的定向扫描：只查通知提到的表（~300ms），
                    # 不做 69 表全量扫描（一轮 20s+，会把消息延迟拖到几十秒）
                    got = self._poll_tables_once(only=priority)
                if not self._tables:
                    self._init_db()
                elif time.time() - self._last_db_init > 30:
                    # 全量重建很重（每个会话表一次 MAX(local_id) 查询，走 hook-queue
                    # 文件通道约 60ms/次，几十个表要 20s+），且期间轮询线程被占用、
                    # 新消息捡起被推迟。分片列表与会话表集合都没变就跳过重建，
                    # 仅保留每 30 秒一次的轻量快查（新群/新私聊建表时仍会触发重建）。
                    if self._db_state_unchanged():
                        self._last_db_init = time.time()
                    else:
                        self._init_db()
                if self._tables and not priority:
                    got = self._poll_tables_once()
                if got:
                    logger.info("Hook 轮询收到 %d 条新消息", got)
                fails = 0
            except Exception as ex:  # noqa: BLE001
                fails += 1
                logger.warning("Hook 数据库轮询失败（第 %d 次）：%s", fails, ex)
                # 读失败时退避，避免反复压微信数据库
                self._poll_wake.wait(min(60.0, 5.0 * fails))
                self._poll_wake.clear()
                continue
            self._poll_wake.wait(max(self.poll_seconds, 1.0))
            self._poll_wake.clear()

    def _db_state_unchanged(self) -> bool:
        """消息库状态快查：分片列表与所有分片的会话表集合均未变化返回 True。

        发送者映射无需靠全量重建保持新鲜——_sender_name 对未命中的 rid 会
        实时回查 Name2Id；新成员首次发言不会因为跳过重建而丢名字。"""
        r = self._transport.call("/QueryDB/debug", {}, timeout=max(self.timeout, 10))
        dbs = r.get("dbs") if isinstance(r, dict) else None
        shard_names = sorted(
            str(x.get("dbName") or "") for x in (dbs or [])
            if isinstance(x, dict) and re.match(r"^message_\d+\.db$", str(x.get("dbName") or "")))
        if shard_names != self._known_shards:
            return False  # 分片增减（滚动/新库）：走全量重建重新解析分片
        # 每个分片一次 sqlite_master 查询，汇总全部会话表名做对比
        current: set[str] = set()
        for shard in sorted(self._shards):
            rows = self._query(
                shard,
                "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'Msg_%'")
            current |= {str(row.get("name") or "") for row in rows or []}
        current.discard("")
        return current == set(self._tables)

    def _resolve_shards(self) -> list[str]:
        """解析消息库分片：返回所有含 Msg_ 表的 message_N.db。

        微信 4.x 会滚动出新分片（message_1.db…），新会话表落进新分片，
        因此必须跟踪全部分片，不能只挑第一个。"""
        try:
            r = self._transport.call("/QueryDB/debug", {}, timeout=max(self.timeout, 10))
            dbs = r.get("dbs") if isinstance(r, dict) else None
            names = [str(x.get("dbName") or "") for x in (dbs or []) if isinstance(x, dict)]
        except Exception:  # noqa: BLE001
            names = []
        shards = [n for n in names if re.match(r"^message_\d+\.db$", n)]
        self._known_shards = sorted(shards)  # 供 _db_state_unchanged 快查对比
        active = []
        for name in shards:
            try:
                rows = self._query(
                    name,
                    "SELECT COUNT(*) AS n FROM sqlite_master WHERE type='table' AND name LIKE 'Msg_%'")
                if rows and int(rows[0].get("n") or 0) > 0:
                    active.append(name)
            except HookError:
                continue
        return active

    def _init_db(self) -> None:
        shards = self._resolve_shards()
        if not shards:
            raise HookError("未发现 message_N.db 分片（等微信打开消息库）")

        with self._db_lock:
            self._shards = set(shards)
            self._load_db_cache()

            # hash → username（群/联系人），用于把 Msg_<md5> 还原成 roomId
            for db in ("contact.db", "session.db"):
                try:
                    sql = ("SELECT username FROM SessionTable" if db == "session.db"
                           else "SELECT username FROM contact")
                    for row in self._query(db, sql):
                        u = str(row.get("username") or "").strip()
                        if u:
                            self._by_hash[hashlib.md5(u.encode("utf-8")).hexdigest()] = u
                except Exception as ex:  # noqa: BLE001
                    logger.debug("读取会话映射 %s 失败: %s", db, ex)

            # 发送者映射按分片加载：Name2Id 的 rowid 是分片内编号，跨分片会撞号
            for shard in shards:
                try:
                    rows = self._query(shard, "SELECT rowid AS rid, user_name FROM Name2Id")
                    if rows:
                        self._sender_maps[shard] = {
                            str(r.get("rid")): str(r.get("user_name") or "")
                            for r in rows if r.get("user_name")
                        }
                except Exception as ex:  # noqa: BLE001
                    logger.debug("读取 %s Name2Id 失败: %s", shard, ex)

            # connect() 阶段 contact.db 可能还没打开：库就绪后以数据库真实路径校正自身 wxid。
            # 这是最可靠的来源——路径里的 wxid 必然对应“当前登录微信”。
            try:
                real_self = ""
                for row in self._query("contact.db", "PRAGMA database_list"):
                    m = re.search(r"xwechat_files[\\/](wxid_[0-9a-zA-Z]+)_",
                                  str(row.get("file") or ""), re.I)
                    if m:
                        real_self = m.group(1)
                        break
                if real_self and real_self != self._self_wxid:
                    if self._self_wxid:
                        logger.warning("自身 wxid 校正：%s → %s（以当前登录微信为准）",
                                       self._self_wxid, real_self)
                    else:
                        logger.info("机器人自身 wxid=%s（来自数据库路径）", real_self)
                    self._self_wxid = real_self
            except Exception as ex:  # noqa: BLE001
                logger.debug("从数据库路径推导自身 wxid 失败: %s", ex)

            # 图片数据根目录（含 msg\attach），用于本地 .dat 解密
            if not self.image_root:
                try:
                    for row in self._query("contact.db", "PRAGMA database_list"):
                        m = re.match(r"^(.*[\\/]xwechat_files[\\/][^\\/]+)[\\/]",
                                     str(row.get("file") or ""), re.I)
                        if m:
                            self.image_root = m.group(1)
                            logger.info("图片数据根目录=%s", self.image_root)
                            break
                except Exception as ex:  # noqa: BLE001
                    logger.debug("推导图片数据根目录失败: %s", ex)

            old = {k: dict(v) for k, v in self._tables.items()}
            self._tables = {}
            # 机器人启动定界（非微信重启场景）：各表游标直接推到当前最大
            # local_id，跳过停机期间已入库的积压消息，不回补不回复
            startup_skip = self._startup_pending and not self._db_reset_pending
            # 启动阶段库回退重置不回补旧消息；运行中回退回补最近 5 条（原语义）
            backfill = 0 if startup_skip else 5
            unknown = 0
            for shard in shards:
                try:
                    tabs = self._query(
                        shard,
                        "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'Msg_%'")
                except HookError:
                    continue
                for item in tabs:
                    table = str(item.get("name") or "")
                    if not table:
                        continue
                    room = self._by_hash.get(table.replace("Msg_", "", 1), "")
                    if not room:
                        unknown += 1
                    prev_info = old.get(table, {})
                    cur = prev_info.get("lastId")
                    if cur is None:
                        cur = self._cursors.get(table)
                    broken = bool(prev_info.get("broken"))
                    broken_at = float(prev_info.get("broken_at") or 0.0)
                    pending = bool(prev_info.get("pending_boundary"))
                    # 取该表当前最大 local_id，用于校验游标有效性。
                    # 查询失败≠游标超前：hook 间歇性句柄丢失（1-2 分钟自愈）时
                    # 不能把失败当成库回退，否则会误重置游标、反复回补旧消息。
                    max_id = -1
                    max_fail = int(prev_info.get("max_fail") or 0)
                    try:
                        mx = self._query(shard, f"SELECT COALESCE(MAX(local_id),0) AS m FROM {table}")
                        max_id = int((mx[0] or {}).get("m") or 0) if mx else 0
                        max_fail = 0
                    except HookError:
                        max_fail += 1
                        if max_fail >= 5:
                            logger.warning("会话表 %s 已连续 %d 次 MAX(local_id) 查询失败，"
                                           "hook 数据通道可能异常（通常 1-2 分钟内自愈）",
                                           table[:24], max_fail)
                        else:
                            logger.debug("会话表 %s 的 MAX(local_id) 查询失败，本轮跳过游标校验",
                                         table[:24])
                    if broken and max_id > 0:
                        logger.info("会话表 %s 消息库复检恢复正常（MAX(local_id)=%s），恢复扫描",
                                    table[:24], max_id)
                        broken = False
                        broken_at = 0.0
                    if cur is None:
                        if max_id < 0 and startup_skip:
                            # 启动阶段 MAX 查询失败且无游标缓存：无法定界，
                            # 登记为待定界（轮询跳过），避免以 cur=0 回放全部积压
                            cur = 0
                            pending = True
                        else:
                            cur = max(0, max_id)
                            # 运行中新出现的会话表回补最近 5 条（含刚发的管理员指令）
                            if old and table not in old:
                                cur = max(0, cur - 5)
                    elif pending or (startup_skip and max_id >= 0 and int(cur) <= max_id):
                        # 待定界表拿到有效 max，或启动阶段首次定界：
                        # 游标推到当前最大 local_id，停机期间/启动前积压一律跳过。
                        # cur > max（库修复回退/损坏）不在此拦截，交给回退/损坏分支
                        if int(cur) != max_id:
                            logger.info("会话表 %s 启动跳过停机期间积压的 %d 条消息",
                                        table[:24], max_id - int(cur))
                        cur = max_id
                        pending = False
                    elif max_id >= 0 and int(cur) > max_id:
                        # 游标大于表中最大 local_id。两种可能：
                        # 1) 库被重建/修复、local_id 回退（表被清空或变小）→ 重置游标回补
                        #    最近消息，既恢复最新消息又不刷屏；
                        # 2) 微信消息库损坏：索引/WAL 不一致导致 MAX 查不出（返回 0）但行还在。
                        #    此时重置游标会陷入「重置→重读 30 条→游标推回→再重置」死循环
                        #    （仅靠 msgid 去重兜底），必须判为库损坏：告警 + 暂停该表扫描，
                        #    等修复后 local_id 回退或恢复时自然接管。
                        if max_id == 0:
                            now = time.time()
                            if broken and now - broken_at < self._BROKEN_PROBE_SECONDS:
                                cnt = -1  # 复检期内不重复探测，维持损坏标记
                            else:
                                broken_at = now
                                try:
                                    c_rows = self._query(shard, f"SELECT COUNT(1) AS c FROM {table}")
                                    cnt = int((c_rows[0] or {}).get("c") or 0) if c_rows else 0
                                except HookError:
                                    cnt = -1
                            if cnt > 0:
                                if not broken:
                                    logger.error(
                                        "会话表 %s 检测到微信消息库异常：MAX(local_id)=0 但表内仍有 %d 行，"
                                        "疑似微信数据库损坏（微信将收不到新消息）。请在微信内完成修复："
                                        "停止机器人→完全退出微信→备份数据目录→微信自带修复工具→再依次重启；"
                                        "已暂停该表扫描，每 %d 分钟自动复检",
                                        table[:24], cnt, self._BROKEN_PROBE_SECONDS // 60)
                                broken = True
                                # 游标保持不动：修复后若 local_id 回退/恢复，由回退分支正常接管
                            elif cnt == 0:
                                # 表确实已空：真实的库重建/修复回退，重置游标回补最近消息
                                if broken:
                                    logger.warning("会话表 %s 复检：MAX=0 且表已空，"
                                                   "按库重建/修复回退处理", table[:24])
                                broken = False
                                broken_at = 0.0
                                logger.warning("会话表 %s 游标(%s)超前于实际最大 local_id(%s)，"
                                               "疑似库重建/修复导致回退，已重置为回补最近消息",
                                               table[:24], cur, max_id)
                                cur = max(0, max_id - backfill)
                            elif not broken:
                                # COUNT 查询失败且此前无损坏标记：按旧回退逻辑处理，保持原行为
                                logger.warning("会话表 %s 游标(%s)超前于实际最大 local_id(%s)，"
                                               "疑似库重建/修复导致回退，已重置为回补最近消息",
                                               table[:24], cur, max_id)
                                cur = max(0, max_id - backfill)
                            # else：复检期内探测被跳过或 COUNT 查询失败且已标记损坏——
                            # 维持损坏标记与游标不动，等待下个复检周期
                        else:
                            logger.warning("会话表 %s 游标(%s)超前于实际最大 local_id(%s)，"
                                           "疑似库重建/修复导致回退，已重置为回补最近消息",
                                           table[:24], cur, max_id)
                            cur = max(0, max_id - backfill)
                    if startup_skip and max_id < 0:
                        # 启动阶段 MAX 查询失败：无法定界（以旧游标轮询会回放积压），
                        # 登记为待定界（轮询跳过），留待拿到有效 max 后定界
                        pending = True
                    info_new: dict[str, Any] = {"roomId": room, "lastId": int(cur or 0), "db": shard}
                    if broken:
                        info_new["broken"] = True
                        info_new["broken_at"] = broken_at
                    if pending:
                        info_new["pending_boundary"] = True
                    if max_fail:
                        info_new["max_fail"] = max_fail
                    self._tables[table] = info_new
                    self._cursors[table] = int(cur or 0)
            # 启动定界完成：此后回到常规续跑语义（运行期间游标不再上调）
            self._startup_pending = False
            self._last_db_init = time.time()
            self._save_db_cache()

        # 微信重启后：以重启时刻为界重新校准游标（跳过重启前历史、确保重启后新消息可读）
        if self._db_reset_pending:
            self._db_reset_pending = False
            try:
                self._prune_invalid_cursors()
            except Exception as ex:  # noqa: BLE001
                logger.warning("重启后游标校准失败: %s", ex)

        logger.info("Hook 数据库轮询就绪：分片=%s 会话表=%d 未映射=%d 发送者=%d",
                    shards, len(self._tables), unknown,
                    sum(len(m) for m in self._sender_maps.values()))
        if not self._by_hash:
            logger.warning("会话映射为空：群消息可能被误判为私聊（contact/session 库不可用）")

    def _poll_tables_once(self, only: list[tuple[str, str]] | None = None) -> int:
        """扫描会话表捞新消息。

        only：定向扫描目标 [(db, table)]（写库通知触发），只查这几张表；
        None：全量扫描所有会话表（兜底路径，几十张表要走 20s+）。"""
        with self._db_lock:
            if only:
                tables = [(tbl, self._tables[tbl]) for _db, tbl in only if tbl in self._tables]
            else:
                tables = list(self._tables.items())
        got = 0
        for table, info in tables:
            if info.get("broken") or info.get("pending_boundary"):
                # broken：微信消息库疑似损坏，暂停扫描（重读只会空转），
                #   由 _init_db 按 _BROKEN_PROBE_SECONDS 周期复检，恢复后自动续扫；
                # pending_boundary：启动阶段未能定界（MAX 查询失败），扫描会回放
                #   积压历史，由 _init_db 定界后自动续扫
                continue
            shard = str(info.get("db") or "")
            if not shard:
                shard = sorted(self._shards)[0] if self._shards else ""
            if not shard:
                continue
            cur = int(info.get("lastId") or 0)
            rows = self._query(
                shard,
                "SELECT local_id, local_type, create_time, real_sender_id, server_id, "
                f"message_content, source FROM {table} WHERE local_id > {cur} "
                "ORDER BY local_id ASC LIMIT 30")
            if not rows:
                continue
            for row in rows:
                try:
                    self._ingest_db_row(table, str(info.get("roomId") or ""), row, shard)
                    got += 1
                except Exception as ex:  # noqa: BLE001
                    logger.warning("处理数据库消息失败（%s）：%s", table, ex)
                with self._db_lock:
                    new_id = max(int(info.get("lastId") or 0), int(row.get("local_id") or 0))
                    info["lastId"] = new_id
                    self._cursors[table] = new_id
        if got:
            self._save_db_cache()
        return got

    def _sender_name(self, rid: Any, shard: str = "") -> str:
        """real_sender_id → wxid/昵称（rowid 语义限定在所属分片内）。

        Name2Id 会随“新成员第一次发言”增长，而启动时加载的映射是快照；
        快照缺人时会导致该消息 sender 为空、整条被丢弃（表现为新人的图片/文字没反应）。
        所以未命中时刷新一次该分片的 Name2Id。
        """
        key = str(rid or "")
        if not key:
            return ""
        shard = shard or (sorted(self._shards)[0] if self._shards else "")
        if not shard:
            return ""
        smap = self._sender_maps.setdefault(shard, {})
        name = smap.get(key)
        if name:
            return name
        try:
            rows = self._query(shard, "SELECT rowid AS rid, user_name FROM Name2Id")
            fresh = {str(r.get("rid")): str(r.get("user_name") or "")
                     for r in rows if r.get("user_name")}
            if fresh:
                smap.update(fresh)
        except Exception as ex:  # noqa: BLE001
            logger.debug("刷新 Name2Id 失败: %s", ex)
        return smap.get(key, "")

    def _ingest_db_row(self, table: str, room_id: str, row: dict[str, Any],
                       shard: str = "") -> None:
        mtype = int(row.get("local_type") or 0)
        if mtype not in _REAL_TYPES:
            return
        content = _decode_content(row.get("message_content"))
        xml = _decode_content(row.get("source"))
        sender = self._sender_name(row.get("real_sender_id"), shard)
        is_group = room_id.endswith(_GROUP_SUFFIX)
        if is_group:
            m = re.match(r"^(wxid_[A-Za-z0-9_\-]+|[0-9]+@chatroom|gh_[A-Za-z0-9_\-]+):\s*\r?\n?",
                         content)
            if m:
                sender = m.group(1) or sender
                content = content[m.end():]
        # 图片/语音等 XML 在 message_content 里（source 只是 msgsource 元数据）
        payload = content or xml
        if not payload:
            return
        self._on_callback({
            "msgid": f"{table}:{row.get('local_id')}",
            "type": mtype,
            "timestamp": int(row.get("create_time") or 0),
            "wxid": self._self_wxid,
            "sender": sender,
            "roomid": room_id if is_group else "",
            "content": payload,
        })

    def _load_db_cache(self) -> None:
        try:
            data = json.loads(self._table_map_path.read_text(encoding="utf-8"))
            self._by_hash.update({str(k): str(v) for k, v in (data.get("hashes") or {}).items()})
            # senders 新格式按分片组织 {db: {rid: name}}；旧版扁平格式直接弃用重建
            senders = data.get("senders") or {}
            if isinstance(senders, dict) and senders and all(
                    isinstance(v, dict) for v in senders.values()):
                for shard, mapping in senders.items():
                    self._sender_maps.setdefault(str(shard), {}).update(
                        {str(k): str(v) for k, v in mapping.items()})
        except Exception:  # noqa: BLE001
            pass
        try:
            raw = json.loads(self._cursors_path.read_text(encoding="utf-8"))
            self._cursors.update({str(k): int(v) for k, v in raw.items()})
        except Exception:  # noqa: BLE001
            pass

    def _save_db_cache(self) -> None:
        try:
            self._table_map_path.write_text(json.dumps({
                "hashes": self._by_hash,
                "senders": self._sender_maps,
            }, ensure_ascii=False), encoding="utf-8")
            self._cursors_path.write_text(
                json.dumps(self._cursors, ensure_ascii=False), encoding="utf-8")
        except Exception:  # noqa: BLE001
            pass

    def _guess_self_wxid(self) -> str:
        """优先从 xwechat_files 目录名推导：wxid_xxx_hash。"""
        roots = []
        profile = os.environ.get("USERPROFILE") or ""
        if profile:
            roots += [os.path.join(profile, "xwechat_files"),
                      os.path.join(profile, "Documents", "xwechat_files")]
        for drive in ("C:", "D:", "E:", "F:"):
            roots.append(os.path.join(drive + "\\", "xwechat_files"))
        for root in roots:
            try:
                for name in os.listdir(root):
                    m = re.match(r"^(wxid_[0-9a-zA-Z]+)_", name)
                    if m:
                        return m.group(1)
            except OSError:
                continue
        # 从 contact.db 的真实路径反推：...\xwechat_files\wxid_xxx_hash\...
        try:
            for row in self._query("contact.db", "PRAGMA database_list"):
                m = re.search(r"xwechat_files[\\/](wxid_[0-9a-z]+)_",
                              str(row.get("file") or ""), re.I)
                if m:
                    return m.group(1)
        except Exception:  # noqa: BLE001
            pass
        try:
            p = self._transport.call("/GetSelfProfile", {}, timeout=8)
            wxid = str((p or {}).get("wxid") or "") if isinstance(p, dict) else ""
            if wxid.startswith("wxid_"):
                self._self_name = str(p.get("nickname") or "")
                return wxid
        except Exception:  # noqa: BLE001
            pass
        return ""

    # ------------------------------ 回调服务
    def _start_callback_server(self) -> None:
        if self._server is not None:
            return
        try:
            srv = _CallbackServer(("127.0.0.1", self.callback_port), _CallbackHandler)
        except OSError as ex:
            raise BackendUnavailableError(
                f"回调端口 {self.callback_port} 无法监听（可能被占用）：{ex}") from ex
        srv.backend = self  # type: ignore[attr-defined]
        self._server = srv
        t = threading.Thread(target=srv.serve_forever, daemon=True)
        t.start()
        self._server_thread = t
        logger.info("Hook 回调服务监听 127.0.0.1:%d", self.callback_port)

    def _stop_callback_server(self) -> None:
        srv, self._server = self._server, None
        if srv is not None:
            try:
                srv.shutdown()
                srv.server_close()
            except Exception:  # noqa: BLE001
                pass


# ---------------------------------------------------------------- 工具

_ZSTD_MAGIC = b"\x28\xb5\x2f\xfd"


def _decode_content(raw: Any) -> str:
    """微信 message_content/source：hex 字符串 → 原文（zstd 自动解压）。"""
    if raw is None:
        return ""
    s = str(raw)
    if not s:
        return ""
    if len(s) % 2 == 0 and re.fullmatch(r"[0-9a-fA-F]+", s):
        try:
            buf = bytes.fromhex(s)
        except ValueError:
            return s
        if buf[:4] == _ZSTD_MAGIC:
            try:
                import zstandard  # 本地依赖；缺失时只处理明文
                return zstandard.ZstdDecompressor().decompress(
                    buf, max_output_size=8 * 1024 * 1024).decode("utf-8", "replace")
            except Exception:  # noqa: BLE001
                return ""
        text = buf.decode("utf-8", "replace")
        return "" if re.search(r"[\x00-\x08\x0e-\x1f]", text) else text
    return s


def _valid_image_file(path: str) -> bool:
    """文件存在、能被 PIL 完整解码，且不是纯白/花屏图。"""
    try:
        if not path or not os.path.isfile(path) or os.path.getsize(path) < 512:
            return False
        from PIL import Image
        with Image.open(path) as im:
            im.load()
            small = im.convert("RGB").resize((64, 64))
            px = list(small.getdata())
        n = len(px) or 1
        bright = sum((r + g + b) / 3 for r, g, b in px) / n
        neon = sum(
            1 for r, g, b in px
            if (max(r, g, b) - min(r, g, b) >= 90 and max(r, g, b) >= 110)
            or (g > r + 40 and g > b + 40)
        ) / n
        return bright < 250 and neon < 0.35
    except Exception:  # noqa: BLE001
        return False


def _is_image_bytes(data: bytes) -> bool:
    if len(data) < 12:
        return False
    if data[0] == 0xFF and data[1] == 0xD8:
        return True
    if data[0] == 0x89 and data[1] == 0x50:
        return True
    if data[:3] == b"GIF":
        return True
    return data[8:12] == b"WEBP"


def _image_ext(data: bytes) -> str:
    if data[:2] == b"\xff\xd8":
        return "jpg"
    if data[:2] == b"\x89P":
        return "png"
    if data[:3] == b"GIF":
        return "gif"
    if data[8:12] == b"WEBP":
        return "webp"
    return "bin"


def _image_area(data: bytes) -> int:
    """读图片像素面积；解析失败时退回字节数（只用于挑最大）。"""
    try:
        from PIL import Image
        import io
        with Image.open(io.BytesIO(data)) as im:
            return int(im.width) * int(im.height)
    except Exception:  # noqa: BLE001
        return len(data)


def register() -> None:
    """注册到 wx_backend 注册表（priority 小者由 auto 优先尝试）。"""
    register_backend("hook", HookBackend, priority=0)
