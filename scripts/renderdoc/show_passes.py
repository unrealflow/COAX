# -*- coding: utf-8 -*-
"""打印 rdc_passes.py 生成的 pass JSON。

用法：python show_passes.py [报告.json]
默认读 COAX_RDC_REPORT，否则 %TEMP%/coax-renderdoc/rdc-passes.json。
"""
import os
import sys
import json


def _default_report():
    env = os.environ.get("COAX_RDC_REPORT")
    if env:
        return env
    t = os.environ.get("TEMP") or os.environ.get("TMP") or "."
    return os.path.join(t, "coax-renderdoc", "rdc-passes.json")


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else _default_report()
    d = json.load(open(path, encoding="utf-8"))
    print("err", d.get("error"))
    for i, p in enumerate(d.get("passes", [])):
        sr = ", ".join(s.replace('ANGLE_TexStorage2D', 'TX').replace('_Skia_', 'Skia.')[:40] for s in p['srvs'])
        print("P%02d %4s-%-4s d=%-2s t=%-3s b=%-2s vp=%-9s sh=%s rt=%s | srv: %s" % (
            i, p['eid0'], p['eid1'], p['draws'], p['tris'], p['blend'], p['vp'],
            p['shaders'], p['rt'][:55], sr[:80]))
    return 0


if __name__ == "__main__":
    sys.exit(main())
