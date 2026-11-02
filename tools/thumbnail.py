"""Draws release/CustomLootPool-thumbnail.png (1024x1024), same look as the other zezinho thumbnails.

Usage: python -I tools/thumbnail.py
"""
import pathlib

from PIL import Image, ImageChops, ImageDraw, ImageFont

ROOT = pathlib.Path(__file__).resolve().parent.parent
S = 4  # supersampling
W = 1024 * S
BG = (17, 17, 17)
ORANGE = (242, 170, 60)
CREAM = (239, 235, 224)
FONT_BOLD = "C:/Windows/Fonts/segoeuib.ttf"
FONT_SEMI = "C:/Windows/Fonts/seguisb.ttf"


def p(v):
    return v * S


# Shared layout for every zezinho thumbnail: same icon height, title size and gaps, so the set looks alike
ICON_H, TITLE_CAP, SUB_CAP, GAP, MAX_TEXT_W = 470, 112, 54, 46, 860


def _cap_size(path, cap):
    """Font size whose capital letters are `cap` px tall at 1x."""
    box = ImageFont.truetype(path, 200).getbbox("H")
    return 200 * cap / (box[3] - box[1])


def _text_ink(parts, spacing):
    """The text on its own transparent layer, cropped to its visible ink so it centres exactly."""
    probe = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    width = sum(probe.textlength(ch, font=f) for ch, f, _ in parts) + spacing * (len(parts) - 1)
    layer = Image.new("RGBA", (int(width) + p(40), p(300)), (0, 0, 0, 0))
    ld = ImageDraw.Draw(layer)
    x = p(20)
    for ch, font, colour in parts:
        ld.text((x, p(150)), ch, font=font, fill=colour, anchor="lm")
        x += ld.textlength(ch, font=font) + spacing
    return layer.crop(layer.getbbox())


def finish(img, out, title, sub, sub_initials=()):
    """`img` holds only the icon (supersampled). Scales it, sets the title and subtitle under it and saves."""
    box = ImageChops.difference(img, Image.new("RGB", img.size, BG)).getbbox()  # the background is not black
    icon = img.crop(box)
    k = p(ICON_H) / icon.height
    icon = icon.resize((round(icon.width * k), round(icon.height * k)), Image.LANCZOS)
    # keep the icon where it was drawn horizontally, so shapes with a side part (a crown, a button) stay balanced
    icon_x = round(W / 2 + (box[0] - W / 2) * k)

    size = p(_cap_size(FONT_BOLD, TITLE_CAP))
    while True:
        font = ImageFont.truetype(FONT_BOLD, round(size))
        title_img = _text_ink([(ch, font, CREAM) for ch in title], 0)
        if title_img.width <= p(MAX_TEXT_W):
            break
        size *= 0.97

    # the subtitle keeps its wide spacing when it fits; long ones tighten the spacing first, then shrink
    size = p(_cap_size(FONT_SEMI, SUB_CAP))
    while True:
        # the subtitle is bold too: thinner strokes smear when the Forge shrinks the image to a 192px card
        regular, bold = ImageFont.truetype(FONT_BOLD, round(size)), ImageFont.truetype(FONT_BOLD, round(size))
        base = CREAM if sub_initials else ORANGE
        parts = [(ch, bold if i in sub_initials else regular, ORANGE if i in sub_initials else base) for i, ch in enumerate(sub)]
        sub_img = None
        for factor in (0.9, 0.8, 0.7, 0.6, 0.5, 0.4, 0.3, 0.2):
            sub_img = _text_ink(parts, size * factor)
            if sub_img.width <= p(MAX_TEXT_W):
                break
        if sub_img.width <= p(MAX_TEXT_W):
            break
        size *= 0.97

    total = icon.height + title_img.height + sub_img.height + 2 * p(GAP)
    top = (W - total) / 2
    canvas = Image.new("RGB", (W, W), BG)
    canvas.paste(icon, (icon_x, int(top)))
    y = top + icon.height + p(GAP)
    canvas.paste(title_img, (int(W / 2 - title_img.width / 2), int(y)), title_img)
    y += title_img.height + p(GAP)
    canvas.paste(sub_img, (int(W / 2 - sub_img.width / 2), int(y)), sub_img)
    out.parent.mkdir(parents=True, exist_ok=True)
    result = canvas.resize((1024, 1024), Image.LANCZOS)
    result.save(out, optimize=True)
    return result


def main():
    img = Image.new("RGB", (W, W), BG)
    d = ImageDraw.Draw(img)
    line = p(26)

    # loot crate: lid, body, latch and two slats, with an orange "add" badge on the corner
    d.rounded_rectangle([p(300), p(330), p(724), p(600)], radius=p(34), outline=CREAM, width=line, corners=(False, False, True, True))
    d.rounded_rectangle([p(276), p(250), p(748), p(356)], radius=p(30), fill=BG, outline=CREAM, width=line)
    d.rounded_rectangle([p(466), p(318), p(558), p(402)], radius=p(16), fill=BG, outline=CREAM, width=line)
    for x in (p(392), p(632)):
        d.line([x, p(452), x, p(536)], fill=CREAM, width=line)
        for y in (p(452), p(536)):
            d.ellipse([x - line // 2, y - line // 2, x + line // 2, y + line // 2], fill=CREAM)

    cx, cy, r = p(732), p(246), p(92)
    d.ellipse([cx - r - p(22), cy - r - p(22), cx + r + p(22), cy + r + p(22)], fill=BG)  # gap between badge and crate
    d.ellipse([cx - r, cy - r, cx + r, cy + r], fill=ORANGE)
    arm, thick = p(50), p(26)
    d.rounded_rectangle([cx - arm, cy - thick // 2, cx + arm, cy + thick // 2], radius=thick // 2, fill=BG)
    d.rounded_rectangle([cx - thick // 2, cy - arm, cx + thick // 2, cy + arm], radius=thick // 2, fill=BG)

    out = ROOT / "release" / "CustomLootPool-thumbnail.png"
    finish(img, out, "CUSTOM", "LOOT POOL")
    print(out)


if __name__ == "__main__":
    main()
