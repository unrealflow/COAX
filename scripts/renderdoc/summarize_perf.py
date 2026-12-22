# -*- coding: utf-8 -*-
"""跨目录汇总 PerfProbe 的 72-perf-scenes.txt 场景表。

用法：
  python summarize_perf.py --root <perf 输出根目录> [--dirs a,b,c] [--scenes s1,s2]
扫描 root 下含 72-perf-scenes.txt 的子目录；--dirs 可显式指定顺序。
"""
import argparse
import os
import re
import sys


DEFAULT_SCENES = "session-switch,stream-append,settings-scroll,overlay-open,splitter,image-attach,font-switch,code-block,multi-session"


def parse_scene_file(path):
    out = {}
    if not os.path.isfile(path):
        return out
    with open(path, encoding="utf-8") as f:
        for line in f:
            if line.startswith("scene="):
                m = re.match(r"scene=(\S+) (.*)", line.strip())
                if not m:
                    continue
                kv = dict(re.findall(r"(\w+)=([^\s]+)", m.group(2)))
                out[m.group(1)] = kv
    return out


def main():
    ap = argparse.ArgumentParser(description="汇总多个 PerfProbe 场景表")
    ap.add_argument("--root", required=True, help="含 perf 子目录的根目录")
    ap.add_argument("--dirs", default="", help="逗号分隔子目录顺序；缺省按目录名排序")
    ap.add_argument("--scenes", default=DEFAULT_SCENES, help="逗号分隔场景名")
    args = ap.parse_args()
    root = os.path.abspath(args.root)
    if not os.path.isdir(root):
        print("NO-ROOT", root)
        return 1
    if args.dirs:
        names = [x.strip() for x in args.dirs.split(",") if x.strip()]
    else:
        names = sorted(d for d in os.listdir(root)
                       if os.path.isfile(os.path.join(root, d, "72-perf-scenes.txt")))
    if not names:
        print("NO-PERF-DIRS under", root)
        return 1
    rows = {d: parse_scene_file(os.path.join(root, d, "72-perf-scenes.txt")) for d in names}
    scenes = [x.strip() for x in args.scenes.split(",") if x.strip()]
    for sc in scenes:
        print("==", sc)
        for d in names:
            kv = rows[d].get(sc)
            if not kv:
                continue
            print("  %-16s act=%7s paint=%5s f50=%5s f95=%5s fmax=%6s gt40=%2s gt100=%2s gc2=%s alloc=%5s gcpause=%5s" % (
                d[:16], kv.get('actMs'), kv.get('paintMs'), kv.get('f50'), kv.get('f95'), kv.get('fmax'),
                kv.get('gt40'), kv.get('gt100'), kv.get('gc2'), kv.get('allocMB'), kv.get('gcpauseMs')))
    return 0


if __name__ == "__main__":
    sys.exit(main())
