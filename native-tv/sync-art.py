"""Refresh Android assets from the web client with fontTools and Brotli."""
import re
import shutil
from pathlib import Path
from xml.etree import ElementTree

from fontTools.ttLib import TTFont

root = Path(__file__).resolve().parent
client = root.parent / "client/src"
main = root / "src/main"
drawable = main / "res/drawable"
fonts = client / "assets/fonts"

# Use the original TV app's padded launcher art. The in-app ribbon stays transparent.
launcher = main / "res/drawable-nodpi"
launcher.mkdir(exist_ok=True)
shutil.copy(client.parent / "public/lumen-icon-192.png", launcher / "lumen.png")
shutil.copy(root.parent / "tv/res/drawable/banner.xml", drawable / "banner.xml")

for weight in (400, 500, 600):
    font = TTFont(fonts / f"inter-{weight}.woff2", recalcTimestamp=False)
    font.flavor = None
    font.save(main / f"res/font/inter_{weight}.ttf")
shutil.copy(fonts / "LICENSE-Inter.txt", main / "assets")
shutil.copy(root.parent / "LICENSES/lucide.txt", main / "assets")

# Lumen's mark uses linear gradients in a 64-unit viewport.
svg = ElementTree.parse(client / "assets/lumen-j.svg")
lines = ['''<vector xmlns:android="http://schemas.android.com/apk/res/android"
    xmlns:aapt="http://schemas.android.com/aapt" android:width="36dp" android:height="36dp"
    android:viewportWidth="64" android:viewportHeight="64">''']
for path in svg.findall("{*}path"):
    key = path.attrib["fill"][5:-1]
    gradient = svg.find(f".//*[@id='{key}']")
    attrs = gradient.attrib
    lines += [f'''    <path android:pathData="{path.attrib['d']}">
        <aapt:attr name="android:fillColor">
            <gradient android:startX="{attrs['x1']}" android:startY="{attrs['y1']}"
                android:endX="{attrs['x2']}" android:endY="{attrs['y2']}">''']
    for stop in gradient:
        color = stop.attrib["stop-color"]
        if color == "#000":
            color = f"#{round(255 * float(stop.attrib['stop-opacity'])):02x}000000"
        lines.append(f'''                <item android:offset="{stop.get('offset', '0')}" android:color="{color}"/>''')
    lines.extend(["            </gradient>", "        </aapt:attr>", "    </path>"])
(drawable / "mark.xml").write_text("\n".join(lines + ["</vector>", ""]))

icons = (client / "components/icons.tsx").read_text()
icons += (client / "views/player/playerIcons.ts").read_text()
for name in ("arrowLeft", "settings", "skipNext", "pause", "home", "film", "tv", "HEART", "replay", "check", "eye", "plus", "search", "user", "play", "info", "chevronRight", "CHEVRON_LEFT"):
    path = re.search(rf"\b{name}\s*[:=]\s*'([^']+)'", icons)[1]
    fill = "#ffffff" if path.startswith("*") else "#00000000"
    filename = re.sub(r"([a-z])([A-Z])", r"\1_\2", name).lower()
    (drawable / f"ic_{filename}.xml").write_text(f'''<vector xmlns:android="http://schemas.android.com/apk/res/android"
    android:width="20dp" android:height="20dp" android:viewportWidth="24" android:viewportHeight="24">
    <path android:fillColor="{fill}" android:strokeColor="#ffffff" android:strokeWidth="2"
        android:strokeLineCap="round" android:strokeLineJoin="round"
        android:pathData="{path.lstrip('*')}"/>
</vector>
''')
