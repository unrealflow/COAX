# -*- coding: utf-8 -*-
"""打印 rdc_summarize.py 生成的 summary JSON。

用法：python show_summary.py [报告.json]
默认读 COAX_RDC_REPORT，否则 %TEMP%/coax-renderdoc/rdc-summary.json。
"""
import os
import sys
import json


def _default_report():
    env = os.environ.get("COAX_RDC_REPORT")
    if env:
        return env
    t = os.environ.get("TEMP") or os.environ.get("TMP") or "."
    return os.path.join(t, "coax-renderdoc", "rdc-summary.json")


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else _default_report()
    d = json.load(open(path, encoding="utf-8"))
    print("rdc", d.get("rdc"), "error", d.get("error"))
    print("stats", d.get("frame_stats"))
    print("texTotalMB", round(d.get("texture_total_bytes", 0) / 1048576.0, 2),
          "bufKB", round(d.get("buffer_total_bytes", 0) / 1024.0, 1),
          "draws", d.get("draw_total"), "tris", d.get("tri_total"),
          "shaderUnique", d.get("shader_unique"))
    print("--- top textures ---")
    for t in d.get("textures", [])[:22]:
        print(" %16s %5sx%-5s %-22s mips=%-2s smp=%s approx=%6.2fMB %s" % (
            t['id'], t['w'], t['h'], t['fmt'], t['mips'], t['samples'],
            t['approx_bytes'] / 1048576.0, t['name']))
    print("--- passes ---")
    for i, p in enumerate(d.get("passes", [])):
        rts = ",".join("%s(%sx%s)" % (r['name'], r['w'], r['h']) for r in p.get("rts", []))
        print(" P%02d eid %4s-%-4s draws=%-2s tris=%-4s vs=%s ps=%s blend=%-2s rt=%s depth=%s" % (
            i, p['eid_from'], p['eid_to'], p['draws'], p['tris'], p['vs'], p['ps'],
            p['blends'], rts[:70], p.get('depth', '')))
    return 0


if __name__ == "__main__":
    sys.exit(main())
