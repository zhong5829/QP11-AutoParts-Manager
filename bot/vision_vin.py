# -*- coding: utf-8 -*-
"""图片车架号识别：把图片交给多模态大模型识别 VIN。"""
from __future__ import annotations

import base64
import io
import logging
from typing import Any

import httpx

log = logging.getLogger("vinbot")

PROMPT = (
    "请识别图片中的 17 位车架号（VIN，车辆识别代号）。"
    "只输出这 17 位字符，全部大写，不要输出任何解释、标点或空格。"
    "如果图片里没有车架号，只输出 NONE。"
)


def image_to_png_b64(img: Any) -> str:
    buf = io.BytesIO()
    img.convert("RGB").save(buf, format="PNG")
    return base64.b64encode(buf.getvalue()).decode("ascii")


# 模块级复用的 HTTP 客户端：避免每次识别重建连接池/TLS 握手。
# 超时按请求单独传参，因此客户端本身不限时。
_client: httpx.AsyncClient | None = None


def _get_client() -> httpx.AsyncClient:
    global _client
    if _client is None or _client.is_closed:
        _client = httpx.AsyncClient(timeout=None)
    return _client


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
        client = _get_client()
        r = await client.post(url, json=payload, headers=headers, timeout=timeout)
        if r.status_code != 200:
            log.warning("图片识别接口 HTTP %s: %s", r.status_code, r.text[:200])
            return None
        data = r.json()
        return str(data["choices"][0]["message"]["content"] or "").strip()
    except Exception as ex:  # noqa: BLE001
        log.warning("图片识别调用异常: %s", ex)
        return None
