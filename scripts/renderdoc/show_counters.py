# -*- coding: utf-8 -*-
"""打印 rdc_counters.py 生成的 GPU 计数器 JSON。

用法：python show_counters.py [报告.json] [topN]
默认读 COAX_RDC_REPORT，否则 %TEMP%/coax-renderdoc/rdc-counters.json。
"""
import os
import sys
import json


def _default_report():
    env = os.environ.get("COAX_RDC_REPORT")
    if env:
        return env
    t = os.environ.get("TEMP") or os.environ.get("TMP") or "."
    return os.path.join(t, "coax-renderdoc", "rdc-counters.json")


def main():
    path = sys.argv[1] if len(sys.argv) > 1 else _default_report()
    top_n = int(sys.argv[2]) if len(sys.argv) > 2 else 14
    d = json.load(open(path, encoding="utf-8"))
    print("err", d.get("error"), "supported", d.get("gpu_duration_supported"),
          "totalMs", round(d.get("total_ms", 0), 4))
    for t in d.get("top", [])[:top_n]:
        print(" %.4fms eid=%s %s" % (t['ms'], t['eid'], t['name']))
    return 0


if __name__ == "__main__":
    sys.exit(main())
