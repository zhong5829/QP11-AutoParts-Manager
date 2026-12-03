# -*- coding: utf-8 -*-
"""图片车架号识别：捕获聊天图片 + 多模态大模型识别 VIN。"""
from __future__ import annotations

import base64
import io
import logging
import time
from typing import Any

import httpx

log = logging.getLogger("vinbot")

PROMPT = (
    "请识别图片中的 17 位车架号（VIN，车辆识别代号）。"
    "只输出这 17 位字符，全部大写，不要输出任何解释、标点或空格。"
    "如果图片里没有车架号，只输出 NONE。"
)


def capture_image(backend: Any, y: int, x_ratio: float = 0.55,
                  y_offset: int = 30, wait_seconds: float = 1.0):
    """在微信聊天区点击指定 y 处的图片，复制原图到剪贴板并返回 PIL.Image。

    依赖微信窗口在前台；打开查看器会遮挡界面，函数结束前会按 Esc 关闭。
    坐标是经验值，可在 config.json 的 image_vision 里微调。
    """
    try:
        import pyautogui
        from PIL import Image, ImageGrab

        from wx_backend.visual_backend import window_rect

        hwnd = getattr(backend, "_hwnd", None)
        if not hwnd:
            log.warning("图片捕获失败：后端未连接窗口")
            return None
        rect = window_rect(hwnd)  # (left, top, width, height)
        if not rect:
            log.warning("图片捕获失败：读取窗口位置失败")
            return None
        left, top, width, height = rect
        # msg.y 是「消息区裁剪图」内的坐标，不是屏幕坐标：必须先加上窗口顶
        # 和消息区上沿（比例见后端 _message_region），否则会点到聊天记录上方。
        mr = getattr(backend, "_message_region", (0.4165, 0.1288, 0.9913, 0.8337))
        region_top = top + height * float(mr[1])
        x = int(left + width * x_ratio)
        cy = int(region_top + y + y_offset)

        # 优先用后端媒体框检测：直接拿到该图片在屏幕上的矩形，点中心最稳
        try:
            boxes = backend.media_screen_boxes(min_top=max(0, int(y) - 5))
        except Exception:  # noqa: BLE001
            boxes = []
        if boxes:
            target = region_top + y
            bl, bt, br, bb = min(boxes, key=lambda b: abs(b[1] - target))
            if abs(bt - target) <= 80 and (br - bl) >= 20 and (bb - bt) >= 20:
                x = (bl + br) // 2
                cy = (bt + bb) // 2
                log.info("图片媒体框命中: (%s,%s)-(%s,%s) 点击(%s,%s) 消息y=%s",
                         bl, bt, br, bb, x, cy, y)
        log.info("图片捕获点击坐标: (%s, %s) 窗口=%s 消息区顶=%s 消息y=%s",
                 x, cy, rect, int(region_top), y)

        pyautogui.click(x, cy)
        time.sleep(wait_seconds)

        img = None
        try:
            pyautogui.hotkey("ctrl", "c")
            time.sleep(0.6)
            img = ImageGrab.grabclipboard()
        finally:
            pyautogui.press("esc")
            time.sleep(0.4)

        if isinstance(img, Image.Image):
            return img
        # 部分版本复制的是文件路径列表而不是位图
        if isinstance(img, list) and img:
            try:
                return Image.open(img[0])
            except Exception as ex:  # noqa: BLE001
                log.warning("图片捕获失败：剪贴板文件无法打开: %s", ex)
                return None
        log.warning("图片捕获失败：剪贴板没有图片（可能没点中图片或查看器未打开）")
        return None
    except Exception as ex:  # noqa: BLE001
        log.warning("图片捕获异常: %s", ex)
        return None


def image_to_png_b64(img: Any) -> str:
    buf = io.BytesIO()
    img.convert("RGB").save(buf, format="PNG")
    return base64.b64encode(buf.getvalue()).decode("ascii")


async def recognize_vin(llm: dict[str, Any], img_b64: str,
                        timeout: float = 60.0) -> str | None:
    """调用 OpenAI 兼容多模态接口，返回模型输出的文本（可能为 NONE）。"""
    base = str(llm.get("baseUrl") or "").rstrip("/")
    model = str(llm.get("model") or "")
    api_key = str(llm.get("apiKey") or "")
    if not base or not model:
        log.warning("未配置图片识别模型（桌面端 系统设置 → 微信机器人 → 图片识别 LLM）")
        return None

    url = base if base.endswith("/chat/completions") else f"{base}/chat/completions"
    payload = {
        "model": model,
        "messages": [{
            "role": "user",
            "content": [
                {"type": "text", "text": PROMPT},
                {"type": "image_url", "image_url": {"url": f"data:image/png;base64,{img_b64}"}},
            ],
        }],
        "temperature": 0,
        "max_tokens": 64,
    }
    headers = {"Authorization": f"Bearer {api_key}", "Content-Type": "application/json"}
    try:
        async with httpx.AsyncClient(timeout=timeout) as client:
            r = await client.post(url, json=payload, headers=headers)
        if r.status_code != 200:
            log.warning("图片识别接口 HTTP %s: %s", r.status_code, r.text[:200])
            return None
        data = r.json()
        return str(data["choices"][0]["message"]["content"] or "").strip()
    except Exception as ex:  # noqa: BLE001
        log.warning("图片识别调用异常: %s", ex)
        return None



