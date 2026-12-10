#!/usr/bin/env python3
"""生成前端 app 图标、maskable 图标与 favicon（浏览器"安装应用"入口用）。

为什么需要这个：Chromium 桌面端的地址栏安装入口（"应用程序可用。安装 xxx"）要求
manifest 里至少声明一个 ``purpose=any``、尺寸 >=144px 的图标，官方建议 192 与 512 各一份；
仓库此前 frontend/public 不存在、也没有任何图标资源，装出来只能拿到浏览器默认图标。

产物全部写在 ``frontend/public/``（vite 原样拷进 dist，``scripts/publish-runtime.*``
再把 dist 拷进 wwwroot）：

- ``icon-192.png`` / ``icon-512.png``：常规图标，圆角外透明，桌面任务栏/开始菜单使用；
- ``icon-maskable-512.png``：Android 自适应图标，满幅背景（由系统裁切成圆形/方形），
  主体收在中心安全区内，否则裁切会切掉角标；
- ``favicon.ico``：16/32/48 多尺寸，老浏览器与标签页回退；
- ``icon.svg``：矢量 favicon，现代浏览器首选，缩放不糊。

改配色只改下面的常量后重跑：``python scripts/generate-app-icons.py``。

依赖 Pillow。几何一律按画布比例计算，换尺寸不用改坐标。
"""
from __future__ import annotations

import pathlib

from PIL import Image, ImageDraw, ImageOps

OUT = pathlib.Path(__file__).resolve().parent.parent / "frontend" / "public"

# 主色阶取 antd 主色 #1677FF 的亮/暗端，与 manifest 的 theme_color 保持一致。
GRADIENT_TOP = "#2E8BFF"
GRADIENT_BOTTOM = "#0A45C4"
MARK = "#FFFFFF"

# 相对画布的比例：角标内缩、臂长、笔画宽度、圆环半径、中心点半径。
# 大尺寸（192/512）用常规版；favicon 用加粗版——16~32px 下 0.062 的细笔画会糊成一团，
# 实测必须是它的 1.5 倍粗、且去掉中心点，才能在标签页里还认得出取景框 + 镜头环。
NORMAL = {"inset": 0.235, "arm": 0.145, "stroke": 0.062, "ring": 0.155, "dot": 0.045}
BOLD = {"inset": 0.205, "arm": 0.150, "stroke": 0.095, "ring": 0.185, "dot": 0.0}
# maskable 版本要留出裁切余量：主体整体缩到 62%，角点落在安全圆（半径 40%）以内。
MASKABLE_SCALE = 0.62

SUPERSAMPLE = 4  # 先按 4 倍画再降采样，靠重采样得到抗锯齿，不用手写 AA。


def gradient_square(size: int) -> Image.Image:
    """竖直线性渐变（Image.linear_gradient 是 256x256 的现成竖向梯度）。"""
    ramp = Image.linear_gradient("L").resize((size, size), Image.Resampling.BILINEAR)
    return ImageOps.colorize(ramp, black=GRADIENT_TOP, white=GRADIENT_BOTTOM).convert("RGBA")


def stroke_path(draw: ImageDraw.ImageDraw, points: list[tuple[float, float]], width: int) -> None:
    """折线描边 + 两端补圆点，等价于 SVG 的 stroke-linecap="round"。"""
    draw.line(points, fill=MARK, width=width, joint="curve")
    radius = width / 2
    for x, y in (points[0], points[-1]):
        draw.ellipse((x - radius, y - radius, x + radius, y + radius), fill=MARK)


def draw_mark(draw: ImageDraw.ImageDraw, size: int, ratios: dict[str, float], scale: float) -> None:
    """四角取景框 + 中心镜头环：取景框读作"视觉"，环读作"检测"。

    scale 以中心为原点等比收缩，用来把主体收进 maskable 的安全区。
    """
    def at(ratio: float) -> float:
        return size * ratio

    center = size / 2
    inner = at(ratios["inset"])
    width = max(2, round(at(ratios["stroke"]) * scale))
    arm = at(ratios["arm"]) * scale

    def shrink(value: float) -> float:
        return center + (value - center) * scale

    far = size - inner
    left, top = shrink(inner), shrink(inner)
    right, bottom = shrink(far), shrink(far)

    stroke_path(draw, [(left, top + arm), (left, top), (left + arm, top)], width)
    stroke_path(draw, [(right - arm, top), (right, top), (right, top + arm)], width)
    stroke_path(draw, [(left, bottom - arm), (left, bottom), (left + arm, bottom)], width)
    stroke_path(draw, [(right - arm, bottom), (right, bottom), (right, bottom - arm)], width)

    ring = at(ratios["ring"]) * scale
    draw.ellipse((center - ring, center - ring, center + ring, center + ring), outline=MARK, width=width)
    if ratios["dot"] > 0:
        dot = at(ratios["dot"]) * scale
        draw.ellipse((center - dot, center - dot, center + dot, center + dot), fill=MARK)


def render(size: int, *, rounded: bool, maskable: bool = False, ratios: dict[str, float] = NORMAL) -> Image.Image:
    canvas = size * SUPERSAMPLE
    image = gradient_square(canvas)

    if rounded:
        radius = round(canvas * 0.225)
        mask = Image.new("L", (canvas, canvas), 0)
        ImageDraw.Draw(mask).rounded_rectangle((0, 0, canvas - 1, canvas - 1), radius=radius, fill=255)
        image.putalpha(mask)

    draw = ImageDraw.Draw(image)
    draw_mark(draw, canvas, ratios, MASKABLE_SCALE if maskable else 1.0)

    return image.resize((size, size), Image.Resampling.LANCZOS)


ICON_SVG = """<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512" width="512" height="512">
  <title>VisionStudio 视觉工作流平台</title>
  <defs>
    <linearGradient id="bg" x1="0" y1="0" x2="0" y2="1">
      <stop offset="0" stop-color="{top}"/>
      <stop offset="1" stop-color="{bottom}"/>
    </linearGradient>
  </defs>
  <rect width="512" height="512" rx="115" fill="url(#bg)"/>
  <g fill="none" stroke="{mark}" stroke-width="32" stroke-linecap="round" stroke-linejoin="round">
    <path d="M120 194 V120 H194"/>
    <path d="M318 120 H392 V194"/>
    <path d="M120 318 V392 H194"/>
    <path d="M318 392 H392 V318"/>
    <circle cx="256" cy="256" r="79"/>
  </g>
  <circle cx="256" cy="256" r="23" fill="{mark}"/>
</svg>
"""


def main() -> int:
    OUT.mkdir(parents=True, exist_ok=True)

    icon_512 = render(512, rounded=True)
    icon_512.save(OUT / "icon-512.png", optimize=True)
    render(192, rounded=True).save(OUT / "icon-192.png", optimize=True)
    render(512, rounded=False, maskable=True).save(OUT / "icon-maskable-512.png", optimize=True)

    # favicon 每个尺寸单独渲染（加粗版），再由 ICO 容器打包；不要拿 512 缩，14x 降采样会糊。
    favicon_sizes = (48, 32, 16)
    frames = [render(size, rounded=True, ratios=BOLD) for size in favicon_sizes]
    frames[0].save(
        OUT / "favicon.ico",
        format="ICO",
        sizes=[(size, size) for size in favicon_sizes],
        append_images=frames[1:],
    )

    (OUT / "icon.svg").write_text(
        ICON_SVG.format(top=GRADIENT_TOP, bottom=GRADIENT_BOTTOM, mark=MARK),
        encoding="utf-8",
    )

    for name in ("icon-192.png", "icon-512.png", "icon-maskable-512.png", "favicon.ico", "icon.svg"):
        path = OUT / name
        print(f"{name:24} {path.stat().st_size / 1024:7.1f} kB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
