# Proof for the settings page's offline QR encoder (plugin/Configuration/configPage.html):
#  1. module-for-module identical to python-qrcode (independent reference) for all 8 masks at the chosen version/level;
#  2. the exact inline SVG the page renders, rasterised by Inkscape, decodes back to the same text with zxing-cpp.
import json, os, subprocess, sys, tempfile, qrcode, zxingcpp
from PIL import Image
# Run from the repo root (test-only tools, fetched into a throwaway environment; the plugin itself needs none):
#   uv run --no-project --with qrcode --with zxing-cpp --with pillow python -I tools/qr-check/verify.py \
#     plugin/Configuration/configPage.html http://jellyfin.local/cleanyfin https://example.com/jellyfin/cleanyfin
# Needs node and inkscape on PATH.
html, texts = sys.argv[1], sys.argv[2:]
work = tempfile.mkdtemp(prefix='cleanyfin-qr-check-')
data = json.loads(subprocess.check_output(['node', os.path.join(os.path.dirname(os.path.abspath(__file__)), 'dump.js'), html, *texts]))
LEVEL = {'M': qrcode.constants.ERROR_CORRECT_M, 'L': qrcode.constants.ERROR_CORRECT_L}
fail = 0
for i, q in enumerate(data):
    same = 0
    for mask in range(8):
        r = qrcode.QRCode(version=q['version'], error_correction=LEVEL[q['level']], border=0, mask_pattern=mask)
        r.add_data(qrcode.util.QRData(q['text'].encode(), mode=qrcode.util.MODE_8BIT_BYTE)); r.make(fit=False)
        same += [''.join('1' if v else '0' for v in row) for row in r.get_matrix()] == q['masks'][mask]
    svg, png = os.path.join(work, f'qr-{i}.svg'), os.path.join(work, f'qr-{i}.png')
    open(svg, 'w').write(q['svg'])
    subprocess.run(['inkscape', svg, '--export-type=png', f'--export-filename={png}', '-w', '400', '-h', '400'], check=True, capture_output=True)
    res = zxingcpp.read_barcodes(Image.open(png).convert('L'))
    decoded = [x.text for x in res]
    ok = decoded == [q['text']] and same == 8
    fail += not ok
    print(f"{'PASS' if ok else 'FAIL'} {q['text']!r}: v{q['version']}-{q['level']} mask {q['mask']} "
          f"({len(q['rows'])}x{len(q['rows'])}); python-qrcode identical {same}/8 masks; "
          f"SVG decoded by zxing-cpp -> {decoded} (ec {res[0].ec_level if res else None})")
sys.exit(1 if fail else 0)
