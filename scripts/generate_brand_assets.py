#!/usr/bin/env python3
"""
Generate complete Windows WinUI 3, Win32, MSIX, Inno Setup, and WiX MSI brand assets
from either a local master logo image (--logo) or a live KoAkademy server (--server-url).

Outputs:
  <out-dir>/BrandLogo.png                                    (512x512 squircle badge for in-app UI & toasts)
  <out-dir>/AppIcon.ico                                      (16,24,32,48,64,128 32-bit DIB + 256 PNG)
  <out-dir>/StoreLogo.png                                    (50x50)
  <out-dir>/LockScreenLogo.scale-200.png                     (48x48)
  <out-dir>/Square44x44Logo.scale-200.png                    (88x88)
  <out-dir>/Square44x44Logo.targetsize-24_altform-unplated.png   (24x24)
  <out-dir>/Square44x44Logo.targetsize-48_altform-lightunplated.png (48x48)
  <out-dir>/Square150x150Logo.scale-200.png                  (300x300)
  <out-dir>/Wide310x150Logo.scale-200.png                    (620x300)
  <out-dir>/SplashScreen.scale-200.png                       (1240x600)
  <out-dir>/Installer/WizardImage.bmp                        (164x314, Inno Setup modern sidebar)
  <out-dir>/Installer/WizardSmallImage.bmp                   (55x55, Inno Setup small header icon)
  <out-dir>/Installer/WixBanner.bmp                          (493x58, WiX top banner)
  <out-dir>/Installer/WixDialog.bmp                          (493x312, WiX welcome/finish sidebar)
"""

from __future__ import annotations

import argparse
import io
import json
import struct
import sys
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Tuple

try:
    from PIL import Image, ImageChops, ImageDraw, ImageFont
except ImportError as exc:
    sys.exit(f"Pillow is required to generate brand assets: {exc}")


def parse_hex_color(value: str, fallback: Tuple[int, int, int] = (15, 23, 42)) -> Tuple[int, int, int]:
    raw = (value or "").strip().lstrip("#")
    if len(raw) == 3:
        raw = "".join(ch * 2 for ch in raw)
    if len(raw) != 6:
        return fallback
    try:
        return (int(raw[0:2], 16), int(raw[2:4], 16), int(raw[4:6], 16))
    except ValueError:
        return fallback


def fetch_url(url: str, timeout: int = 20) -> bytes:
    req = urllib.request.Request(
        url,
        headers={
            "User-Agent": "KoAkademy-BrandAssetGenerator/1.0",
            "Accept": "image/*, application/json, */*;q=0.5",
        },
    )
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp.read()


def fetch_server_logo(server_url: str) -> Image.Image:
    base = server_url.rstrip("/")
    candidates: list[str] = []

    def add_candidate(raw: str | None) -> None:
        if not raw or not raw.strip():
            return
        resolved = urllib.parse.urljoin(base + "/", raw.strip())
        if resolved not in candidates:
            candidates.append(resolved)

    for endpoint in ("/api/v1/public/mobile-config", "/api/v1/public/settings"):
        try:
            payload = json.loads(fetch_url(base + endpoint))
            node = payload.get("data", payload) if isinstance(payload, dict) else {}
            if isinstance(node, dict):
                inst = node.get("institution") if isinstance(node.get("institution"), dict) else {}
                add_candidate(inst.get("logo_url"))
                add_candidate(inst.get("icon_url"))
                add_candidate(node.get("logo_url"))
                add_candidate(node.get("school_portal_logo"))
                add_candidate(node.get("site_logo"))
                add_candidate(node.get("favicon_url"))
                add_candidate(node.get("favicon"))
        except Exception:
            pass

    for fallback in ("/logo.png", "/apple-touch-icon.png", "/favicon-96x96.png", "/favicon.ico"):
        add_candidate(fallback)

    for url in candidates:
        try:
            raw = fetch_url(url)
            if len(raw) < 16:
                continue
            head = raw[:128].lstrip()
            if head.startswith((b"<!DOCTYPE", b"<html", b"<HTML", b"<svg", b"<?xml")):
                continue
            img = Image.open(io.BytesIO(raw)).convert("RGBA")
            if img.width > 0 and img.height > 0:
                print(f"Fetched logo from {url} ({img.width}x{img.height})")
                return img
        except Exception:
            continue

    raise RuntimeError(f"Could not download a valid raster logo from {server_url}")


def trim_logo_whitespace(img: Image.Image) -> Image.Image:
    """
    If the source logo has opaque uniform white/near-white margins around the mark
    (like Koamishin's 512x512 logo.png), convert that uniform outer backdrop to
    transparency and crop tightly to the visible emblem so it scales crisply at
    16px through 512px. Logos that already have alpha transparency are only cropped
    to their non-transparent bounding box.
    """
    rgba = img.convert("RGBA")
    w, h = rgba.size
    corners = [
        rgba.getpixel((0, 0)),
        rgba.getpixel((w - 1, 0)),
        rgba.getpixel((0, h - 1)),
        rgba.getpixel((w - 1, h - 1)),
    ]

    has_transparent_corners = all(c[3] < 16 for c in corners)
    has_white_corners = all(c[3] > 240 and c[0] >= 244 and c[1] >= 244 and c[2] >= 244 for c in corners)

    if has_transparent_corners:
        bbox = rgba.getbbox()
        return rgba.crop(bbox) if bbox else rgba

    if has_white_corners:
        # Remove white / off-white / compression-noise background cleanly while
        # preserving colored logos (sat > 20) and smooth anti-aliased dark edges.
        px = rgba.load()
        for y in range(h):
            for x in range(w):
                r, g, b, a = px[x, y]
                if a == 0:
                    continue
                max_c = max(r, g, b)
                min_c = min(r, g, b)
                sat = max_c - min_c
                luma = (r * 299 + g * 587 + b * 114) / 1000.0
                if sat <= 20 and luma >= 215.0:
                    px[x, y] = (0, 0, 0, 0)
                elif sat <= 20 and luma >= 145.0:
                    # Smooth anti-aliased feathering for edge pixels
                    t = (215.0 - luma) / 70.0
                    new_a = max(0, min(255, int(round(t * 255.0))))
                    px[x, y] = (17, 20, 24, min(a, new_a))

        bbox = rgba.getbbox()
        return rgba.crop(bbox) if bbox else rgba

    # Opaque colored/full-bleed crest (e.g. a square institution logo on solid color)
    bg = Image.new("RGBA", rgba.size, corners[0])
    diff = ImageChops.difference(rgba, bg)
    bbox = diff.getbbox()
    return rgba.crop(bbox) if bbox else rgba


def is_full_bleed_square(img: Image.Image) -> bool:
    """Detect if the original logo already has an opaque colored square background."""
    rgba = img.convert("RGBA")
    w, h = rgba.size
    corners = [
        rgba.getpixel((0, 0)),
        rgba.getpixel((w - 1, 0)),
        rgba.getpixel((0, h - 1)),
        rgba.getpixel((w - 1, h - 1)),
    ]
    all_opaque = all(c[3] > 240 for c in corners)
    all_white = all(c[0] >= 244 and c[1] >= 244 and c[2] >= 244 for c in corners)
    return all_opaque and not all_white


def render_squircle_badge(
    emblem: Image.Image,
    size: int,
    full_bleed_source: Image.Image | None = None,
    badge_bg: Tuple[int, int, int, int] = (255, 255, 255, 255),
    border_color: Tuple[int, int, int, int] = (226, 232, 240, 255),
    padding_ratio: float = 0.16,
    outer_margin_ratio: float = 0.03,
) -> Image.Image:
    """
    Render a crisp Windows 11 squircle icon tile at supersampled 4x resolution
    so small sizes (16px, 24px, 32px, 48px) have razor-sharp edges and high contrast
    on both Dark and Light Windows 11 taskbars, Start Menu, and TitleBars.
    """
    ss = 4 if size <= 128 else 2
    hi = size * ss
    margin = max(0, int(round(hi * outer_margin_ratio)))
    inner_box = hi - (margin * 2)
    radius = max(ss * 2, int(round(inner_box * 0.22)))

    canvas = Image.new("RGBA", (hi, hi), (0, 0, 0, 0))
    mask = Image.new("L", (hi, hi), 0)
    mask_draw = ImageDraw.Draw(mask)
    mask_draw.rounded_rectangle(
        [margin, margin, hi - margin - 1, hi - margin - 1],
        radius=radius,
        fill=255,
    )

    if full_bleed_source is not None:
        resized = full_bleed_source.convert("RGBA").resize((inner_box, inner_box), Image.LANCZOS)
        tile = Image.new("RGBA", (hi, hi), (0, 0, 0, 0))
        tile.paste(resized, (margin, margin))
        canvas.paste(tile, (0, 0), mask)
    else:
        # Clean light surface tile with subtle vertical highlight & crisp border
        tile = Image.new("RGBA", (hi, hi), badge_bg)
        tile_draw = ImageDraw.Draw(tile)
        # Subtle bottom shading gradient (barely perceptible depth, Windows 11 Fluent style)
        for y in range(margin, hi - margin):
            t = (y - margin) / max(1, inner_box - 1)
            delta = int(round(t * 7))
            r = max(0, badge_bg[0] - delta)
            g = max(0, badge_bg[1] - delta)
            b = max(0, badge_bg[2] - delta)
            tile_draw.line([(margin, y), (hi - margin - 1, y)], fill=(r, g, b, badge_bg[3]))

        canvas.paste(tile, (0, 0), mask)

        # Fit emblem nicely inside tile (scale up or down preserving aspect ratio)
        avail = max(1, int(round(inner_box * (1.0 - padding_ratio * 2))))
        scale = min(avail / max(1, emblem.width), avail / max(1, emblem.height))
        new_w = max(1, int(round(emblem.width * scale)))
        new_h = max(1, int(round(emblem.height * scale)))
        emb = emblem.resize((new_w, new_h), Image.LANCZOS)
        ox = (hi - emb.width) // 2
        oy = (hi - emb.height) // 2
        canvas.alpha_composite(emb, (ox, oy))

        # Crisp subtle 1px border (helps white badge stand out clearly on pure-white light surfaces)
        stroke_w = max(ss, int(round(hi * 0.018)))
        border_layer = Image.new("RGBA", (hi, hi), (0, 0, 0, 0))
        b_draw = ImageDraw.Draw(border_layer)
        b_draw.rounded_rectangle(
            [margin, margin, hi - margin - 1, hi - margin - 1],
            radius=radius,
            outline=border_color,
            width=stroke_w,
        )
        canvas.alpha_composite(border_layer)

    return canvas.resize((size, size), Image.LANCZOS)


def encode_ico_dib_frame(img: Image.Image) -> bytes:
    """
    Encode an RGBA PIL Image as a standard 32-bit BGRA Windows ICO DIB frame
    (BITMAPINFOHEADER + bottom-up BGRA XOR bitmap + 1bpp AND mask).
    Universally compatible with Win32, Explorer, Start Menu, Inno Setup, WiX MSI,
    Add/Remove Programs, and System.Drawing.Icon.
    """
    rgba = img.convert("RGBA")
    w, h = rgba.size

    # BITMAPINFOHEADER (40 bytes); biHeight is doubled for XOR + AND masks
    header = struct.pack(
        "<IIIHHIIIIII",
        40,          # biSize
        w,           # biWidth
        h * 2,       # biHeight (XOR + AND)
        1,           # biPlanes
        32,          # biBitCount
        0,           # biCompression = BI_RGB
        w * h * 4,   # biSizeImage
        0,           # biXPelsPerMeter
        0,           # biYPelsPerMeter
        0,           # biClrUsed
        0,           # biClrImportant
    )

    px = rgba.load()
    xor_rows = bytearray()
    and_stride = ((w + 31) // 32) * 4
    and_rows = bytearray()

    # Bottom-up row order
    for y in range(h - 1, -1, -1):
        and_row = bytearray(and_stride)
        for x in range(w):
            r, g, b, a = px[x, y]
            xor_rows.extend((b, g, r, a))
            if a == 0:
                and_row[x // 8] |= 1 << (7 - (x % 8))
        and_rows.extend(and_row)

    return header + bytes(xor_rows) + bytes(and_rows)


def encode_png_bytes(img: Image.Image) -> bytes:
    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return buf.getvalue()


def write_windows_ico(path: Path, frames: list[Tuple[int, Image.Image]]) -> None:
    """
    Write a standards-compliant Windows ICO file:
      - Frames <= 128px encoded as 32-bit BGRA DIB (maximum Windows compatibility)
      - 256px frame encoded as PNG (standard Windows Vista/10/11 large icon format)
    """
    encoded_frames: list[Tuple[int, bytes]] = []
    for size, im in frames:
        if size >= 256:
            encoded_frames.append((size, encode_png_bytes(im)))
        else:
            encoded_frames.append((size, encode_ico_dib_frame(im)))

    out = bytearray()
    # ICONDIR header
    out.extend(struct.pack("<HHH", 0, 1, len(encoded_frames)))

    offset = 6 + (16 * len(encoded_frames))
    for size, data in encoded_frames:
        dim = 0 if size >= 256 else size
        out.extend(struct.pack("<BBBBHHII", dim, dim, 0, 0, 1, 32, len(data), offset))
        offset += len(data)

    for _, data in encoded_frames:
        out.extend(data)

    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(bytes(out))


def load_font(size: int, bold: bool = False) -> ImageFont.FreeTypeFont | ImageFont.ImageFont:
    candidates = (
        [
            r"C:\Windows\Fonts\segoeuib.ttf",
            r"C:\Windows\Fonts\seguisb.ttf",
            r"C:\Windows\Fonts\arialbd.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf",
        ]
        if bold
        else [
            r"C:\Windows\Fonts\segoeui.ttf",
            r"C:\Windows\Fonts\arial.ttf",
            "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        ]
    )
    for fp in candidates:
        if Path(fp).is_file():
            try:
                return ImageFont.truetype(fp, size)
            except Exception:
                pass
    return ImageFont.load_default()


def render_wide_tile(
    badge_256: Image.Image,
    app_name: str,
    publisher: str,
    primary_rgb: Tuple[int, int, int],
) -> Image.Image:
    """Render Wide310x150Logo.scale-200.png (620x300) with high-contrast branded plate."""
    w, h = 620, 300
    dark_top = blend(primary_rgb, (10, 15, 28), 0.35)
    dark_bottom = blend(primary_rgb, (3, 7, 18), 0.72)
    accent_glow = blend(primary_rgb, (255, 255, 255), 0.22)

    canvas = render_vertical_gradient(w, h, dark_top, dark_bottom).convert("RGBA")
    ring_layer = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    ring_draw = ImageDraw.Draw(ring_layer)
    ring_draw.ellipse([485, -135, 835, 215], outline=(*accent_glow, 38), width=2)
    ring_draw.ellipse([525, -95, 795, 175], outline=(*accent_glow, 22), width=1)
    canvas.alpha_composite(ring_layer)
    draw = ImageDraw.Draw(canvas)

    icon_size = 132
    icon = badge_256.resize((icon_size, icon_size), Image.LANCZOS)

    font = load_font(44, bold=True)
    pub_font = load_font(20, bold=False)
    bbox = draw.textbbox((0, 0), app_name, font=font)
    text_w = bbox[2] - bbox[0]
    text_h = bbox[3] - bbox[1]

    gap = 28
    max_text_w = w - 64 - icon_size - gap
    if text_w > max_text_w:
        scale = max_text_w / max(1, text_w)
        font = load_font(max(22, int(44 * scale)), bold=True)
        bbox = draw.textbbox((0, 0), app_name, font=font)
        text_w = bbox[2] - bbox[0]
        text_h = bbox[3] - bbox[1]

    pub_text = f"by {publisher}" if publisher else ""
    pub_w = 0
    pub_h = 0
    pub_bbox = (0, 0, 0, 0)
    if pub_text:
        pub_bbox = draw.textbbox((0, 0), pub_text, font=pub_font)
        pub_w = pub_bbox[2] - pub_bbox[0]
        pub_h = pub_bbox[3] - pub_bbox[1]

    block_w = max(text_w, pub_w)
    total_w = icon_size + gap + block_w
    start_x = max(28, (w - total_w) // 2)
    icon_y = (h - icon_size) // 2
    canvas.alpha_composite(icon, (start_x, icon_y))

    text_x = start_x + icon_size + gap
    if pub_text:
        stack_h = text_h + 10 + pub_h
        text_y = (h - stack_h) // 2 - bbox[1]
        pub_y = text_y + text_h + 10 + bbox[1] - pub_bbox[1]
        draw.text((text_x, text_y), app_name, font=font, fill=(248, 250, 252, 255))
        draw.text((text_x, pub_y), pub_text, font=pub_font, fill=(148, 163, 184, 255))
    else:
        text_y = (h - text_h) // 2 - bbox[1]
        draw.text((text_x, text_y), app_name, font=font, fill=(248, 250, 252, 255))

    return canvas


def render_splash(badge_256: Image.Image) -> Image.Image:
    """Render SplashScreen.scale-200.png (1240x600)."""
    canvas = Image.new("RGBA", (1240, 600), (0, 0, 0, 0))
    icon = badge_256.resize((224, 224), Image.LANCZOS)
    canvas.alpha_composite(icon, ((1240 - 224) // 2, (600 - 224) // 2))
    return canvas


def render_vertical_gradient(w: int, h: int, top: Tuple[int, int, int], bottom: Tuple[int, int, int]) -> Image.Image:
    img = Image.new("RGB", (w, h))
    draw = ImageDraw.Draw(img)
    for y in range(h):
        t = y / max(1, h - 1)
        r = int(round(top[0] + (bottom[0] - top[0]) * t))
        g = int(round(top[1] + (bottom[1] - top[1]) * t))
        b = int(round(top[2] + (bottom[2] - top[2]) * t))
        draw.line([(0, y), (w - 1, y)], fill=(r, g, b))
    return img


def blend(c1: Tuple[int, int, int], c2: Tuple[int, int, int], t: float) -> Tuple[int, int, int]:
    return (
        int(round(c1[0] + (c2[0] - c1[0]) * t)),
        int(round(c1[1] + (c2[1] - c1[1]) * t)),
        int(round(c1[2] + (c2[2] - c1[2]) * t)),
    )


def render_installer_bitmaps(
    out_dir: Path,
    badge_256: Image.Image,
    app_name: str,
    publisher: str,
    primary_rgb: Tuple[int, int, int],
) -> None:
    inst_dir = out_dir / "Installer"
    inst_dir.mkdir(parents=True, exist_ok=True)

    dark_top = blend(primary_rgb, (10, 15, 28), 0.35)
    dark_bottom = blend(primary_rgb, (3, 7, 18), 0.72)
    accent_glow = blend(primary_rgb, (255, 255, 255), 0.22)

    # 1. Inno Setup WizardImage.bmp (164x314)
    inno_side = render_vertical_gradient(164, 314, dark_top, dark_bottom).convert("RGBA")
    arc_layer = Image.new("RGBA", (164, 314), (0, 0, 0, 0))
    arc_draw = ImageDraw.Draw(arc_layer)
    arc_draw.ellipse([-45, 215, 195, 420], outline=(*accent_glow, 44), width=2)
    arc_draw.ellipse([-20, 245, 170, 415], outline=(*accent_glow, 26), width=1)
    inno_side.alpha_composite(arc_layer)
    draw = ImageDraw.Draw(inno_side)
    # Brand badge
    logo_84 = badge_256.resize((84, 84), Image.LANCZOS)
    inno_side.alpha_composite(logo_84, ((164 - 84) // 2, 54))
    # App name + publisher footer
    name_font = load_font(15, bold=True)
    pub_font = load_font(10, bold=False)
    name_display = app_name if len(app_name) <= 18 else app_name[:17] + "…"
    nb = draw.textbbox((0, 0), name_display, font=name_font)
    draw.text(((164 - (nb[2] - nb[0])) // 2, 154), name_display, font=name_font, fill=(248, 250, 252, 255))
    pub_label = f"by {publisher}" if publisher else ""
    if pub_label:
        pb = draw.textbbox((0, 0), pub_label, font=pub_font)
        draw.text(((164 - (pb[2] - pb[0])) // 2, 178), pub_label, font=pub_font, fill=(148, 163, 184, 255))
    inno_side.convert("RGB").save(inst_dir / "WizardImage.bmp", format="BMP")

    # 2. Inno Setup WizardSmallImage.bmp (55x55, white background for modern top-right header)
    inno_small = Image.new("RGBA", (55, 55), (255, 255, 255, 255))
    logo_45 = badge_256.resize((45, 45), Image.LANCZOS)
    inno_small.alpha_composite(logo_45, (5, 5))
    inno_small.convert("RGB").save(inst_dir / "WizardSmallImage.bmp", format="BMP")

    # 3. WiX Top Banner (493x58, clean white banner with subtle bottom hairline and right-aligned brand badge)
    wix_banner = Image.new("RGBA", (493, 58), (255, 255, 255, 255))
    b_draw = ImageDraw.Draw(wix_banner)
    b_draw.rectangle([0, 56, 493, 58], fill=(226, 232, 240, 255))
    b_draw.rectangle([0, 0, 4, 58], fill=(*primary_rgb, 255))
    logo_42 = badge_256.resize((42, 42), Image.LANCZOS)
    wix_banner.alpha_composite(logo_42, (493 - 42 - 12, 8))
    wix_banner.convert("RGB").save(inst_dir / "WixBanner.bmp", format="BMP")

    # 4. WiX Welcome/Exit Dialog Background (493x312: 164px dark branded sidebar + crisp white content area)
    wix_dialog = Image.new("RGBA", (493, 312), (255, 255, 255, 255))
    sidebar = inno_side.resize((164, 312), Image.LANCZOS)
    wix_dialog.paste(sidebar, (0, 0))
    d_draw = ImageDraw.Draw(wix_dialog)
    d_draw.rectangle([164, 0, 165, 312], fill=(226, 232, 240, 255))
    wix_dialog.convert("RGB").save(inst_dir / "WixDialog.bmp", format="BMP")


def main() -> None:
    parser = argparse.ArgumentParser(description="Generate Windows brand icons & installer visuals.")
    source_group = parser.add_mutually_exclusive_group(required=True)
    source_group.add_argument("--logo", type=Path, help="Path to master raster logo (PNG/JPG/WebP/ICO)")
    source_group.add_argument("--server-url", type=str, help="KoAkademy server URL to auto-fetch institution logo")
    parser.add_argument("--out-dir", type=Path, default=Path("Assets"), help="Output Assets directory")
    parser.add_argument("--app-name", type=str, default="KoAkademy", help="Brand display name")
    parser.add_argument("--publisher", type=str, default="Koamishin", help="Brand publisher name")
    parser.add_argument("--primary-color", type=str, default="#0F172A", help="Hex primary brand color for installer banners")
    args = parser.parse_args()

    if args.logo is not None:
        if not args.logo.is_file():
            sys.exit(f"Logo file not found: {args.logo}")
        source_img = Image.open(args.logo).convert("RGBA")
        print(f"Loaded local logo: {args.logo} ({source_img.width}x{source_img.height})")
    else:
        source_img = fetch_server_logo(args.server_url)

    full_bleed = source_img if is_full_bleed_square(source_img) else None
    emblem = trim_logo_whitespace(source_img)
    primary_rgb = parse_hex_color(args.primary_color)
    out_dir: Path = args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    # Master high-res squircle badge for in-app chrome & Win11 notifications
    badge_512 = render_squircle_badge(emblem, 512, full_bleed_source=full_bleed)
    badge_256 = render_squircle_badge(emblem, 256, full_bleed_source=full_bleed)
    badge_512.save(out_dir / "BrandLogo.png", format="PNG", optimize=True)

    # Multi-resolution Windows AppIcon.ico (16, 24, 32, 48, 64, 128 as 32bpp DIB + 256 as PNG)
    ico_sizes = [16, 24, 32, 48, 64, 128, 256]
    ico_frames: list[Tuple[int, Image.Image]] = []
    for sz in ico_sizes:
        # Tighter padding at 16/24px so the emblem remains crisp and bold on small taskbar/tray slots
        pad = 0.12 if sz <= 24 else 0.15 if sz <= 48 else 0.16
        margin = 0.0 if sz <= 24 else 0.03
        ico_frames.append((sz, render_squircle_badge(emblem, sz, full_bleed_source=full_bleed, padding_ratio=pad, outer_margin_ratio=margin)))
    write_windows_ico(out_dir / "AppIcon.ico", ico_frames)

    # WinUI / MSIX visual assets
    render_squircle_badge(emblem, 50, full_bleed_source=full_bleed).save(out_dir / "StoreLogo.png", format="PNG", optimize=True)
    render_squircle_badge(emblem, 48, full_bleed_source=full_bleed).save(out_dir / "LockScreenLogo.scale-200.png", format="PNG", optimize=True)
    render_squircle_badge(emblem, 88, full_bleed_source=full_bleed).save(out_dir / "Square44x44Logo.scale-200.png", format="PNG", optimize=True)
    render_squircle_badge(emblem, 24, full_bleed_source=full_bleed, padding_ratio=0.12, outer_margin_ratio=0.0).save(
        out_dir / "Square44x44Logo.targetsize-24_altform-unplated.png", format="PNG", optimize=True
    )
    render_squircle_badge(emblem, 48, full_bleed_source=full_bleed, padding_ratio=0.14).save(
        out_dir / "Square44x44Logo.targetsize-48_altform-lightunplated.png", format="PNG", optimize=True
    )

    sq150 = Image.new("RGBA", (300, 300), (0, 0, 0, 0))
    sq150_icon = render_squircle_badge(emblem, 176, full_bleed_source=full_bleed)
    sq150.alpha_composite(sq150_icon, ((300 - 176) // 2, (300 - 176) // 2))
    sq150.save(out_dir / "Square150x150Logo.scale-200.png", format="PNG", optimize=True)

    render_wide_tile(badge_256, args.app_name, args.publisher, primary_rgb).save(
        out_dir / "Wide310x150Logo.scale-200.png", format="PNG", optimize=True
    )
    render_splash(badge_256).save(out_dir / "SplashScreen.scale-200.png", format="PNG", optimize=True)

    # Branded Inno Setup & WiX MSI installer bitmaps
    render_installer_bitmaps(out_dir, badge_256, args.app_name, args.publisher, primary_rgb)

    print(f"Generated complete brand asset suite in {out_dir.resolve()} for '{args.app_name}' ({args.publisher}).")


if __name__ == "__main__":
    main()
