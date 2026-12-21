# 从微信二维码原图裁出二维码本体（去掉白边和说明文字），输出 600x600 PNG。
#
# 定位要点：二维码是密集小方块，模块之间有白缝，所以某些行/列的码像素会突然变少 ——
# 不能用"最长连续段"，否则会被白缝切断。这里用满足密度条件的行/列的 min..max 包络，
# 再用宽高比 ≈1 做校验（二维码本身是正方形，比例不对说明阈值选错了）。
import os

import numpy as np
from PIL import Image

SRC = [
    ("personal", r"D:\MacDock\.mini-code\uploads\20261210-124647275-1.jpg"),
    ("group", r"C:\Users\23764\.mini-code\assistant\.mini-code\uploads\20261219-164305895-1.jpg"),
]
OUT_DIR = r"D:\MacDock\.probe-qr"
os.makedirs(OUT_DIR, exist_ok=True)


def envelope(idx):
    return (int(idx.min()), int(idx.max())) if len(idx) else (0, 0)


for name, path in SRC:
    im = Image.open(path).convert("RGB")
    a = np.asarray(im).astype(np.int16)
    h, w, _ = a.shape
    r, g, b = a[:, :, 0], a[:, :, 1], a[:, :, 2]

    # 两种码用同一套思路：找出"与白底差异明显"的像素
    dark = a.max(axis=2) < 150          # 黑码
    green = (g > 100) & (g - r > 35) & (g - b > 25)   # 微信群码绿
    mask = np.where(green.sum() > dark.sum(), green, dark)
    kind = "green" if green.sum() > dark.sum() else "dark"
    # 绿码整片都是绿的，阈值可以低；黑码顶部还有头像和标题文字，阈值必须抬高，
    # 否则那些稀疏黑像素会把包络拉到图片顶部（实测 ratio 会掉到 0.66）。
    ratio = 0.06 if kind == "green" else 0.25

    rows = mask.sum(axis=1) / w
    cols = mask.sum(axis=0) / h
    y0, y1 = envelope(np.where(rows > ratio)[0])
    x0, x1 = envelope(np.where(cols > ratio)[0])
    rw, rh = x1 - x0, y1 - y0
    print("%s[%s]: src=%dx%d  env x=%d..%d y=%d..%d  %dx%d ratio=%.2f" %
          (name, kind, w, h, x0, x1, y0, y1, rw, rh, rw / max(1, rh)))

    # 正方形取长边，向外留 5% 静区
    cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
    side = max(rw, rh)
    half = side / 2 * 1.05
    bx0, by0 = int(round(cx - half)), int(round(cy - half))
    bx1, by1 = int(round(cx + half)), int(round(cy + half))
    bx0, by0 = max(0, bx0), max(0, by0)
    bx1, by1 = min(w, bx1), min(h, by1)
    print("   crop=(%d,%d)-(%d,%d)  %dx%d" % (bx0, by0, bx1, by1, bx1 - bx0, by1 - by0))

    crop = im.crop((bx0, by0, bx1, by1)).resize((600, 600), Image.LANCZOS)
    out = os.path.join(OUT_DIR, "wechat-%s.png" % name)
    crop.save(out, "PNG", optimize=True)
    print("   saved %s  %d bytes" % (out, os.path.getsize(out)))
