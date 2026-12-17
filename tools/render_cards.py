# -*- coding: utf-8 -*-
"""Render 1080x1920 title cards and covers with Pillow."""
import os
from PIL import Image, ImageDraw, ImageFont, ImageFilter

W, H = 1080, 1920
SAFE_BOTTOM = 1400          # nothing important below this (subtitle + platform UI)
FONT_B = r"C:\Windows\Fonts\msyhbd.ttc"
FONT_R = r"C:\Windows\Fonts\msyh.ttc"

BG_TOP, BG_BOT = (9, 14, 30), (20, 32, 64)
CYAN, YELLOW = (77, 163, 255), (255, 208, 64)
WHITE, GRAY = (238, 243, 250), (138, 150, 172)
RED, GREEN, PANEL = (255, 96, 96), (92, 222, 154), (24, 36, 68)

OUT = r"D:\MacDock\build\cards"
os.makedirs(OUT, exist_ok=True)


def font(size, bold=True):
    return ImageFont.truetype(FONT_B if bold else FONT_R, size)


def background():
    img = Image.new("RGB", (W, H), BG_TOP)
    d = ImageDraw.Draw(img)
    for y in range(H):
        t = y / (H - 1)
        d.line([(0, y), (W, y)],
               fill=tuple(int(BG_TOP[i] + (BG_BOT[i] - BG_TOP[i]) * t) for i in range(3)))
    # faint dot grid
    for gy in range(80, H, 80):
        for gx in range(60, W, 80):
            d.point((gx, gy), fill=(40, 56, 96))
    return img


def tag(d, text="JEPA · 世界模型"):
    d.text((64, 96), text, font=font(34, False), fill=GRAY)


def center_text(d, y, text, f, fill=WHITE):
    w = d.textlength(text, font=f)
    d.text(((W - w) / 2, y), text, font=f, fill=fill)
    return w


def wrap(d, text, f, max_w):
    lines, cur = [], ""
    for ch in text:
        if ch == "\n":
            lines.append(cur); cur = ""; continue
        if d.textlength(cur + ch, font=f) > max_w and cur:
            lines.append(cur); cur = ch
        else:
            cur += ch
    if cur:
        lines.append(cur)
    return lines


def panel(d, box, fill=PANEL, outline=None, r=28, width=3):
    d.rounded_rectangle(box, radius=r, fill=fill, outline=outline, width=width)


# ---------------------------------------------------------------- cards
def card_jepa_title():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 520, "JEPA", font(230), CYAN)
    center_text(d, 820, "是个啥？", font(120), WHITE)
    d.rounded_rectangle((W / 2 - 60, 1020, W / 2 + 60, 1026), radius=3, fill=YELLOW)
    return img


def card_next_token():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 380, "现在的大模型", font(88), WHITE)
    center_text(d, 500, "说白了就是猜下一个字", font(60, False), GRAY)
    tiles = ["北", "京", "的", "天", "气"]
    size, gap = 150, 26
    total = len(tiles) * size + (len(tiles) - 1) * gap
    x0 = (W - total) / 2
    y0 = 760
    for i, ch in enumerate(tiles):
        x = x0 + i * (size + gap)
        last = i == len(tiles) - 1
        panel(d, (x, y0, x + size, y0 + size),
              fill=(30, 52, 104) if last else PANEL,
              outline=YELLOW if last else (52, 70, 112), width=4)
        f = font(88)
        w = d.textlength(ch, font=f)
        d.text((x + (size - w) / 2, y0 + 22), ch, font=f, fill=YELLOW if last else WHITE)
    center_text(d, 980, "↑ 猜的是这个", font(52, False), YELLOW)
    return img


def card_latent_predict():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 330, "JEPA 不猜字", font(92), WHITE)

    src = r"D:\MacDock\jepa-video-assets\frames\v2-09.5s.jpg"
    if os.path.exists(src):
        th = Image.open(src).convert("RGB").resize((620, 349))
        img.paste(th, ((W - 620) // 2, 520))
        d.rectangle(((W - 620) // 2, 520, (W + 620) // 2, 869), outline=CYAN, width=4)
    center_text(d, 880, "画面", font(48, False), GRAY)

    for y, label, color in ((980, "压成一串数字", CYAN), (1210, "再猜这串数字怎么变", YELLOW)):
        panel(d, (110, y, W - 110, y + 130), fill=PANEL, outline=color, width=3)
        center_text(d, y + 34, label, font(52), color)
    for y in (930, 1150):
        d.polygon([(W / 2 - 26, y), (W / 2 + 26, y), (W / 2, y + 36)], fill=GRAY)
    return img


def card_consequence():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 520, "差在哪？", font(130), WHITE)
    center_text(d, 760, "差在会不会", font(100), GRAY)
    center_text(d, 900, "算后果", font(170), YELLOW)
    return img


def card_cup_llm():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 300, "你问大模型", font(76, False), GRAY)
    center_text(d, 410, "杯子掉地上会怎样？", font(84), WHITE)
    panel(d, (90, 600, W - 90, 1090), fill=PANEL, outline=(52, 70, 112))
    f = font(46, False)
    for i, ln in enumerate(["杯子会向下落，", "撞击地面，", "可能碎裂，", "也可能只是磕一下……"]):
        d.text((150, 650 + i * 96), ln, font=f, fill=WHITE)
    panel(d, (150, 1010, W - 150, 1070), fill=(60, 32, 40), outline=RED, r=18, width=2)
    center_text(d, 1018, "其实是照着文字规律猜的", font(42), RED)
    return img


def card_cup_jepa():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 300, "JEPA 的做法", font(76, False), GRAY)
    center_text(d, 410, "先在脑子里过一遍", font(88), WHITE)
    panel(d, (90, 620, W - 90, 1010), fill=PANEL, outline=CYAN)
    f = font(56)
    steps = ["杯子下落", "撞击地面", "会碎"]
    for i, s in enumerate(steps):
        y = 670 + i * 105
        d.text((170, y), "%d. %s" % (i + 1, s), font=f, fill=CYAN if i < 2 else YELLOW)
    center_text(d, 1070, "再决定动不动手", font(92), YELLOW)
    return img


def _three_issues(checked):
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 300, "过去几年，JEPA 卡在", font(70, False), GRAY)
    center_text(d, 400, "三件事上", font(120), WHITE)
    rows = ["表征坍塌", "规模上不去", "图像语音文字捏不到一起"]
    for i, r in enumerate(rows):
        y = 640 + i * 210
        ok = checked and i > 0
        panel(d, (80, y, W - 80, y + 170), fill=PANEL,
              outline=GREEN if ok else (52, 70, 112), width=4)
        d.text((130, y + 50), r, font=font(56), fill=WHITE)
        mark = "√" if ok else "×"
        d.text((W - 196, y + 40), mark, font=font(76), fill=GREEN if ok else RED)
    if checked:
        panel(d, (W / 2 - 260, 1290, W / 2 + 260, 1370), fill=(60, 50, 20), outline=YELLOW, r=20, width=2)
        center_text(d, 1300, "作者自称 · 尚无第三方验证", font(40), YELLOW)
    return img


def card_three_issues():
    return _three_issues(False)


def card_three_issues_checked():
    return _three_issues(True)


def card_params():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 300, "据他自己说", font(64, False), YELLOW)
    center_text(d, 420, "18M", font(250), CYAN)
    center_text(d, 700, "参数", font(70, False), GRAY)

    bars = [("这次", 18, CYAN), ("YOLO 中等模型", 20, GRAY)]
    y = 900
    for name, val, col in bars:
        d.text((110, y), name, font=font(52, False), fill=WHITE)
        d.text((W - 260, y - 6), "%dM" % val, font=font(64), fill=col)
        d.rounded_rectangle((110, y + 78, W - 110, y + 126), radius=24, fill=(30, 44, 80))
        d.rounded_rectangle((110, y + 78, 110 + int((W - 220) * val / 22), y + 126), radius=24, fill=col)
        y += 220
    return img


def card_comments():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 300, "评论区两种声音", font(96), WHITE)
    quotes = [
        ("如果是真的，那对物理 AI\n可以说是重大革新了", CYAN),
        ("不是模型幻觉，\n就是人幻觉", RED),
    ]
    y = 520
    for text, col in quotes:
        panel(d, (80, y, W - 80, y + 330), fill=PANEL, outline=col, width=4)
        d.text((130, y + 30), "“", font=font(110), fill=col)
        for i, ln in enumerate(text.split("\n")):
            d.text((150, y + 120 + i * 82), ln, font=font(56), fill=WHITE)
        y += 380
    center_text(d, 1300, "网友说法 · 截图待补", font(40, False), GRAY)
    return img


def card_nothing_yet():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 300, "不过到现在", font(90, False), GRAY)
    rows = ["论文", "代码", "权重"]
    for i, r in enumerate(rows):
        y = 520 + i * 240
        panel(d, (80, y, W - 80, y + 190), fill=PANEL, outline=(52, 70, 112))
        d.text((150, y + 50), r, font=font(76), fill=WHITE)
        d.text((W - 330, y + 50), "没有", font=font(76), fill=RED)
    return img


def card_evidence():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 430, "最准确的说法是", font(70, False), GRAY)
    center_text(d, 590, "有人说他解决了", font(110), WHITE)
    center_text(d, 780, "证据还在路上", font(130), YELLOW)
    return img


def card_outro():
    img = background(); d = ImageDraw.Draw(img); tag(d)
    center_text(d, 480, "等真开源了", font(120), WHITE)
    center_text(d, 690, "我第一时间测", font(140), YELLOW)
    panel(d, (W / 2 - 230, 980, W / 2 + 230, 1090), fill=PANEL, outline=CYAN, r=40, width=4)
    center_text(d, 1000, "点个关注", font(60), CYAN)
    return img


CARDS = {
    "jepa_title": card_jepa_title,
    "next_token": card_next_token,
    "latent_predict": card_latent_predict,
    "consequence": card_consequence,
    "cup_llm": card_cup_llm,
    "cup_jepa": card_cup_jepa,
    "three_issues": card_three_issues,
    "three_issues_checked": card_three_issues_checked,
    "params": card_params,
    "comments": card_comments,
    "nothing_yet": card_nothing_yet,
    "evidence": card_evidence,
    "outro": card_outro,
}


def render_all():
    for name, fn in CARDS.items():
        p = os.path.join(OUT, name + ".png")
        fn().save(p)
        print("card", name)


# ---------------------------------------------------------------- covers
def _fit_font(d, lines, start, min_size, max_w):
    size = start
    while size > min_size:
        f = font(size)
        if max(d.textlength(ln, font=f) for ln in lines) <= max_w:
            return f
        size -= 4
    return font(min_size)


def _cover(size, title_lines, sub, badge):
    cw, ch = size
    src = r"D:\MacDock\jepa-video-assets\frames\v2-09.5s.jpg"
    bg = Image.open(src).convert("RGB")
    sc = max(cw / bg.width, ch / bg.height)
    bg = bg.resize((int(bg.width * sc), int(bg.height * sc)), Image.LANCZOS)
    bg = bg.crop(((bg.width - cw) // 2, (bg.height - ch) // 2,
                  (bg.width - cw) // 2 + cw, (bg.height - ch) // 2 + ch))
    bg = bg.filter(ImageFilter.GaussianBlur(6))
    dark = Image.new("RGB", (cw, ch), (6, 10, 22))
    bg = Image.blend(bg, dark, 0.62)
    d = ImageDraw.Draw(bg)

    margin = int(cw * 0.06)
    f_title = _fit_font(d, title_lines, int(ch * 0.105), 40, cw - margin * 2)
    line_h = int(f_title.size * 1.18)
    y = int(ch * 0.07)
    for ln in title_lines:
        w = d.textlength(ln, font=f_title)
        d.text(((cw - w) / 2, y), ln, font=f_title, fill=WHITE)
        y += line_h

    f_sub = _fit_font(d, [sub], int(ch * 0.058), 30, cw - margin * 2)
    w = d.textlength(sub, font=f_sub)
    d.text(((cw - w) / 2, y + int(ch * 0.012)), sub, font=f_sub, fill=YELLOW)
    y_sub_bottom = y + int(ch * 0.012) + int(f_sub.size * 1.3)

    # badge anchored to the bottom edge
    f_badge = font(int(ch * 0.038), False)
    badge_h = int(ch * 0.065)
    by = ch - int(ch * 0.05) - badge_h
    bw = d.textlength(badge, font=f_badge) + 60
    bx = (cw - bw) / 2

    # sharp footage strip sits between the subtitle and the badge
    strip_h = min(int(ch * 0.32), by - int(ch * 0.03) - y_sub_bottom)
    strip_h = max(strip_h, int(ch * 0.18))
    y_strip = by - int(ch * 0.03) - strip_h
    strip = Image.open(src).convert("RGB")
    sc2 = cw / strip.width
    strip = strip.resize((cw, int(strip.height * sc2)), Image.LANCZOS)
    strip = strip.crop((0, (strip.height - strip_h) // 2, cw, (strip.height - strip_h) // 2 + strip_h))
    bg.paste(strip, (0, y_strip))
    d.rectangle((0, y_strip, cw - 1, y_strip + strip_h), outline=CYAN, width=6)

    d.rounded_rectangle((bx, by, bx + bw, by + badge_h), radius=16,
                        fill=(40, 34, 16), outline=YELLOW, width=3)
    d.text((bx + 30, by + (badge_h - int(f_badge.size * 1.3)) // 2), badge, font=f_badge, fill=YELLOW)
    return bg


def render_covers():
    out = r"D:\MacDock\build\cover"
    os.makedirs(out, exist_ok=True)
    v = _cover((1080, 1440),
               ["浙大博一学生", "自称彻底解决 JEPA"],
               "18M 参数 · 真机零样本",
               "论文未开源 · 证据还在路上")
    v.save(os.path.join(out, "cover-vertical-3x4.png"))
    h = _cover((1440, 1080),
               ["浙大博一学生自称彻底解决 JEPA"],
               "18M 参数 · 真机零样本",
               "论文未开源 · 证据还在路上")
    h.save(os.path.join(out, "cover-horizontal-4x3.png"))
    print("covers done")


if __name__ == "__main__":
    render_all()
    render_covers()
