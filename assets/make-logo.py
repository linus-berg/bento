#!/usr/bin/env python3
"""Writes assets/logo.svg: a lacquered bento box on a blue tile, its
compartments full of stacked layers, and chopsticks lifting one layer out.

    python3 assets/make-logo.py
"""

import os

# (top colour, bottom colour) of the layer slabs.
SALMON = ("#FFAB91", "#F4511E")
EGG = ("#FFE58A", "#FFB300")
NORI = ("#9CD69F", "#3E9A46")
RICE = ("#FFFFFF", "#DCE3EA")
PLUM = ("#F48FB1", "#C2185B")

GRADIENTS = {
    "salmon": SALMON, "egg": EGG, "nori": NORI, "rice": RICE, "plum": PLUM,
}


def gradient(name, top, bottom):
    return (f'    <linearGradient id="{name}" x1="0" y1="0" x2="0" y2="1">\n'
            f'      <stop offset="0" stop-color="{top}"/>\n'
            f'      <stop offset="1" stop-color="{bottom}"/>\n'
            '    </linearGradient>\n')


def slab(x, y, width, kind, height=14, side=5):
    """A layer: a rounded block with a darker front edge and a highlight."""
    top, bottom = GRADIENTS[kind]
    return (f'  <rect x="{x}" y="{y + side}" width="{width}" height="{height}" rx="5" '
            f'fill="{bottom}"/>\n'
            f'  <rect x="{x}" y="{y}" width="{width}" height="{height}" rx="5" '
            f'fill="url(#{kind})"/>\n'
            f'  <rect x="{x + 5}" y="{y + 2.5}" width="{width * 0.45:.1f}" height="3" '
            f'rx="1.5" fill="#FFFFFF" fill-opacity="0.55"/>\n')


def stack(x, bottom_y, width, kinds, step=11):
    """Layers stacked from the bottom up, each a little narrower."""
    parts = []
    for i, kind in enumerate(kinds):
        inset = i * 3
        parts.append(slab(x + inset, bottom_y - i * step, width - 2 * inset, kind))
    return "".join(parts)


def chopstick(x1, y1, x2, y2):
    return (f'  <line x1="{x1}" y1="{y1}" x2="{x2}" y2="{y2}" stroke="#6E4220" '
            'stroke-width="8" stroke-linecap="round"/>\n'
            f'  <line x1="{x1}" y1="{y1}" x2="{x2}" y2="{y2}" stroke="url(#wood)" '
            'stroke-width="6" stroke-linecap="round"/>\n'
            f'  <line x1="{x1 - 1}" y1="{y1 - 1.5}" x2="{x2 + 2}" y2="{y2 - 1.5}" '
            'stroke="#FFFFFF" stroke-opacity="0.35" stroke-width="1.2" '
            'stroke-linecap="round"/>\n')


def main():
    parts = ['<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256" '
             'width="256" height="256" role="img" aria-labelledby="title">\n',
             '  <title id="title">Bento: chopsticks lifting one layer out of a '
             'bento box full of stacked layers</title>\n',
             '  <defs>\n',
             '    <linearGradient id="tile" x1="0" y1="0" x2="1" y2="1">\n'
             '      <stop offset="0" stop-color="#5CB2FF"/>\n'
             '      <stop offset="0.55" stop-color="#2479E0"/>\n'
             '      <stop offset="1" stop-color="#103F92"/>\n'
             '    </linearGradient>\n',
             '    <radialGradient id="gloss" cx="0.3" cy="0.12" r="0.75">\n'
             '      <stop offset="0" stop-color="#FFFFFF" stop-opacity="0.38"/>\n'
             '      <stop offset="0.6" stop-color="#FFFFFF" stop-opacity="0.05"/>\n'
             '      <stop offset="1" stop-color="#FFFFFF" stop-opacity="0"/>\n'
             '    </radialGradient>\n',
             gradient("lacquer", "#E5483B", "#9E1F16"),
             gradient("lacquer-side", "#A8231A", "#5E0F0A"),
             gradient("floor", "#3A3442", "#211C27"),
             gradient("divider", "#D93A2E", "#8F1A12"),
             '    <linearGradient id="wood" x1="0" y1="0" x2="1" y2="0">\n'
             '      <stop offset="0" stop-color="#F0C48C"/>\n'
             '      <stop offset="0.5" stop-color="#CF9050"/>\n'
             '      <stop offset="1" stop-color="#9A6031"/>\n'
             '    </linearGradient>\n']
    for name, (top, bottom) in GRADIENTS.items():
        parts.append(gradient(name, top, bottom))
    parts.append('    <filter id="soft" x="-30%" y="-100%" width="160%" height="300%">\n'
                 '      <feGaussianBlur stdDeviation="5"/>\n'
                 '    </filter>\n'
                 '    <filter id="blur" x="-50%" y="-50%" width="200%" height="200%">\n'
                 '      <feGaussianBlur stdDeviation="2"/>\n'
                 '    </filter>\n'
                 '  </defs>\n')

    # Tile, gloss and a few sparkles.
    parts.append('  <rect width="256" height="256" rx="52" fill="url(#tile)"/>\n'
                 '  <rect width="256" height="256" rx="52" fill="url(#gloss)"/>\n')
    for cx, cy, r in ((38, 50, 1.6), (216, 92, 1.3), (28, 150, 1.1), (228, 176, 1.6),
                      (60, 222, 1.2), (196, 230, 1.0), (120, 26, 1.2)):
        parts.append(f'  <circle cx="{cx}" cy="{cy}" r="{r}" fill="#FFFFFF" '
                     'fill-opacity="0.6"/>\n')

    # Shadow, then the box: front face, rim, floor, dividers.
    parts.append('  <ellipse cx="128" cy="226" rx="98" ry="12" fill="#06204D" '
                 'fill-opacity="0.45" filter="url(#soft)"/>\n'
                 '  <rect x="28" y="108" width="196" height="112" rx="18" '
                 'fill="url(#lacquer-side)"/>\n'
                 '  <rect x="28" y="94" width="196" height="114" rx="18" '
                 'fill="url(#lacquer)"/>\n'
                 '  <rect x="32" y="96" width="188" height="20" rx="14" fill="#FFFFFF" '
                 'fill-opacity="0.14"/>\n'
                 '  <rect x="39" y="104" width="174" height="95" rx="11" fill="url(#floor)"/>\n'
                 '  <rect x="118" y="104" width="7" height="95" fill="url(#divider)"/>\n'
                 '  <rect x="125" y="148" width="88" height="7" fill="url(#divider)"/>\n')

    # The compartments' layers.
    parts.append(stack(48, 176, 62, ["rice", "nori", "salmon", "egg"]))
    parts.append(stack(134, 127, 70, ["plum", "rice"]))
    parts.append(stack(134, 176, 34, ["egg", "salmon"], step=10))
    # Where the lifted layer was: an empty, slightly darker spot.
    parts.append('  <rect x="173" y="165" width="33" height="22" rx="5" fill="#000000" '
                 'fill-opacity="0.25"/>\n')

    # The lifted layer's shadow; chopsticks holding it, one behind, one in
    # front; the layer itself, with a little face.
    parts.append('  <ellipse cx="183" cy="178" rx="22" ry="5" fill="#000000" '
                 'fill-opacity="0.35" filter="url(#blur)"/>\n')
    sticks = [(250, 40, 186, 82), (238, 10, 176, 52)]
    parts.append(chopstick(*sticks[0]))
    parts.append(slab(152, 50, 56, "nori", height=20, side=7))
    parts.append('  <circle cx="171" cy="61" r="2.6" fill="#173A1D"/>\n'
                 '  <circle cx="189" cy="61" r="2.6" fill="#173A1D"/>\n'
                 '  <circle cx="171.8" cy="60.2" r="0.8" fill="#FFFFFF"/>\n'
                 '  <circle cx="189.8" cy="60.2" r="0.8" fill="#FFFFFF"/>\n'
                 '  <path d="M175.5 65.5 Q180 69.5 184.5 65.5" fill="none" stroke="#173A1D" '
                 'stroke-width="1.8" stroke-linecap="round"/>\n'
                 '  <ellipse cx="164.5" cy="65" rx="3" ry="2" fill="#F48FB1" fill-opacity="0.85"/>\n'
                 '  <ellipse cx="195.5" cy="65" rx="3" ry="2" fill="#F48FB1" fill-opacity="0.85"/>\n')
    parts.append(chopstick(*sticks[1]))
    parts.append('</svg>\n')

    path = os.path.join(os.path.dirname(os.path.abspath(__file__)), "logo.svg")
    with open(path, "w", encoding="utf-8") as output:
        output.write("".join(parts))
    print(f"wrote {path}")


if __name__ == "__main__":
    main()
