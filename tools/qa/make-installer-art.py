# 生成安装器向导配图，使用应用调色板：奶白底加一点蓝。
from PIL import Image, ImageDraw, ImageFilter
import os

OUT = r'D:\FTranslation\assets\installer'
ICON = r'D:\FTranslation\assets\icon\icon-256.png'
os.makedirs(OUT, exist_ok=True)

TOP = (253, 254, 255)
BOT = (226, 237, 252)
GLOW = (37, 98, 255)
HAIR = (214, 221, 232)


def lerp(a, b, t):
    return tuple(round(a[i] + (b[i] - a[i]) * t) for i in range(3))


def gradient(w, h):
    img = Image.new('RGB', (w, h), TOP)
    d = ImageDraw.Draw(img)
    for y in range(h):
        d.line([(0, y), (w, y)], fill=lerp(TOP, BOT, (y / (h - 1)) ** 1.05))
    return img


def wizard_strip(w, h):
    img = gradient(w, h)
    glow = Image.new('L', (w, h), 0)
    gd = ImageDraw.Draw(glow)
    r = int(w * 1.15)
    cx, cy = int(w * 0.5), int(h * 0.92)
    gd.ellipse([cx - r, cy - r, cx + r, cy + r], fill=255)
    glow = glow.filter(ImageFilter.GaussianBlur(w * 0.45))
    glow = glow.point(lambda v: int(v * 0.34))
    img = Image.composite(Image.new('RGB', (w, h), GLOW), img, glow)

    # 应用标记（水滴）作为浅水印压在条带靠下的位置
    mark = Image.open(ICON).convert('RGBA')
    side = int(w * 0.86)
    mark = mark.resize((side, side), Image.LANCZOS)
    alpha = mark.getchannel('A').point(lambda v: int(v * 0.16))
    mark.putalpha(alpha)
    layer = Image.new('RGBA', (w, h), (255, 255, 255, 0))
    layer.alpha_composite(mark, (int((w - side) / 2), int(h * 0.60)))
    img = Image.alpha_composite(img.convert('RGBA'), layer).convert('RGB')
    return img


def badge(size):
    # P5 是透明底飘带标，直接超采样缩放，不再外框套圆角方框。
    s = size * 4
    art = Image.open(ICON).convert('RGBA').resize((s, s), Image.LANCZOS)
    return art.resize((size, size), Image.LANCZOS)


for w, h in [(240, 459), (336, 643), (403, 772)]:
    wizard_strip(w, h).save(os.path.join(OUT, 'wizard-%dx%d.png' % (w, h)))
    print('wizard-%dx%d.png' % (w, h))

for size in (116, 147, 159):
    badge(size).save(os.path.join(OUT, 'small-%d.png' % size))
    print('small-%d.png' % size)
