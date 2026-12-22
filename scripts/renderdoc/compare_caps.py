# -*- coding: utf-8 -*-
"""对比多次 RenderDoc 抓帧的 summary / passes 报告。

用法：
  python compare_caps.py [目录] [label1,label2,...]
目录内需有 rdc-<label>-summary.json 与 rdc-<label>-passes.json。
默认目录 %TEMP%/coax-renderdoc，默认标签 base,noblur,noart（也可用 COAX_RDC_DIR / COAX_RDC_LABELS）。
"""
import os
import sys
import json


def _default_dir():
    base = os.environ.get("COAX_RDC_DIR")
    if base:
        return base
    t = os.environ.get("TEMP") or os.environ.get("TMP") or "."
    return os.path.join(t, "coax-renderdoc")


def main():
    base = sys.argv[1] if len(sys.argv) > 1 else _default_dir()
    env_labels = os.environ.get("COAX_RDC_LABELS", "base,noblur,noart")
    labels = (sys.argv[2].split(",") if len(sys.argv) > 2 else env_labels.split(","))
    labels = [x.strip() for x in labels if x.strip()]
    found = 0
    for label in labels:
        summary_path = os.path.join(base, "rdc-%s-summary.json" % label)
        passes_path = os.path.join(base, "rdc-%s-passes.json" % label)
        if not os.path.isfile(summary_path) or not os.path.isfile(passes_path):
            print("SKIP %s (missing report in %s)" % (label, base))
            continue
        found += 1
        s = json.load(open(summary_path, encoding="utf-8"))
        p = json.load(open(passes_path, encoding="utf-8"))
        fs = s.get("frame_stats", {})
        passes = p.get("passes", [])
        scratch = [x for x in passes if 'ResourceAllocatorRegister' in x['rt'] or 'ConvolveGaussian' in x['rt']]
        conv = [x for x in passes if 'ConvolveGaussian' in x['rt']]
        print("== %s: draws=%s tris=%s texTotalMB=%.2f passages=%d scratchRTpasses=%d convPasses=%d blendRedundant=%s shaderUnique=%s" % (
            label, s.get('draw_total'), s.get('tri_total'), s.get('texture_total_bytes', 0) / 1048576.0,
            len(passes), len(scratch), len(conv), fs.get('blend_redundant'), s.get('shader_unique')))
        for x in passes:
            r = x['rt'].replace('ANGLE_TexStorage2D', 'TX').replace('_Skia_', 'Skia.')
            print("   %4s-%-4s d=%-2s t=%-3s vp=%-9s %s" % (
                x['eid0'], x['eid1'], x['draws'], x['tris'], x['vp'], r[:58]))
    if found == 0:
        print("NO-REPORTS in %s" % base)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
