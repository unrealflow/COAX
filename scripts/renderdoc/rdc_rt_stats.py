# -*- coding: utf-8 -*-
"""RenderDoc 离线 RT 使用统计：读取离屏阴影层 / ConvolveGaussian 目标像素。

读取 COAX_RDC_PATH / COAX_RDC_REPORT；输出 JSON 到 COAX_RDC_REPORT。
"""
import os
import json
import collections
import renderdoc as rd

try:
    HERE = os.path.dirname(os.path.abspath(__file__))
except NameError:
    HERE = os.getcwd()
REPO_ROOT = os.path.abspath(os.path.join(HERE, "..", ".."))


def _tmp_dir():
    base = os.environ.get("COAX_RDC_OUT_DIR")
    if not base:
        base = os.path.join(os.environ.get("TEMP") or os.environ.get("TMP") or ".", "coax-renderdoc")
    if not os.path.isdir(base):
        os.makedirs(base)
    return base


rdc_path = os.environ.get("COAX_RDC_PATH",
                          os.path.join(REPO_ROOT, "artifacts", "renderdoc", "coax-gpu-newchat.rdc"))
out_path = os.environ.get("COAX_RDC_REPORT", os.path.join(_tmp_dir(), "rdc-rt-stats.json"))
report = {'rdc': rdc_path}


def finish():
    out_dir = os.path.dirname(os.path.abspath(out_path))
    if out_dir and not os.path.isdir(out_dir):
        os.makedirs(out_dir)
    tmp = out_path + '.tmp'
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(report, f, indent=1, default=str)
    os.replace(tmp, out_path)
    os._exit(0)


try:
    cap = rd.OpenCaptureFile()
    cap.OpenFile(rdc_path, '', None)
    cap.GetStructuredData()
    res, ctl = cap.OpenCapture(rd.ReplayOptions(), None)
    resources = ctl.GetResources()
    res_by_id = {str(r.resourceId): r for r in resources}
    res_obj = {str(r.resourceId): r.resourceId for r in resources}
    parent = {}
    for r in resources:
        for p in r.parentResources:
            parent.setdefault(str(r.resourceId), []).append(str(p))

    def resolve(rid):
        seen = set()
        cur = str(rid)
        while cur in parent and cur not in seen:
            seen.add(cur)
            cur = parent[cur][0]
        return cur

    def rname(rid):
        return res_by_id.get(resolve(rid)).name if resolve(rid) in res_by_id else resolve(rid)

    def walk(a, out):
        out.append(a)
        for c in a.children:
            walk(c, out)

    actions = []
    for r in ctl.GetRootActions():
        walk(r, actions)
    rtex = {str(t.resourceId): t for t in ctl.GetTextures()}
    last_eid_for = {}
    for a in actions:
        if not (a.flags & rd.ActionFlags.Drawcall):
            continue
        ctl.SetFrameEvent(a.eventId, True)
        ps = ctl.GetPipelineState()
        rt0 = ps.GetOutputTargets()[0]
        if str(rt0.view) == 'ResourceId::0':
            continue
        tid = resolve(rt0.view)
        last_eid_for[tid] = a.eventId
    rows = []
    for tid, eid in last_eid_for.items():
        name = rname(tid)
        t = rtex.get(tid)
        if not t:
            continue
        if not ('ResourceAllocatorRegister' in name or 'ConvolveGaussian' in name):
            continue
        ctl.SetFrameEvent(eid, True)
        try:
            data = ctl.GetTextureData(res_obj[tid], rd.Subresource(0, 0, 0))
        except Exception as e:
            rows.append({'tid': tid, 'name': name, 'eid': eid, 'error': repr(e)})
            continue
        w, h = t.width, t.height
        nz = 0
        amax = 0
        asum = 0
        rgbnz = 0
        colors = collections.Counter()
        for i in range(0, len(data) - 3, 4):
            r, g, b, a = data[i], data[i + 1], data[i + 2], data[i + 3]
            if a > 0:
                nz += 1
                asum += a
                amax = max(amax, a)
            if r or g or b:
                rgbnz += 1
            if (i // 4) % 53 == 0:
                colors[(r, g, b, a)] += 1
        rows.append({
            'tid': tid, 'name': name, 'eid': eid, 'w': w, 'h': h, 'bytes': len(data),
            'nz_a': nz, 'rgb_nz': rgbnz, 'pixels': w * h,
            'mean_a': round(asum / max(1, nz), 1), 'max_a': amax,
            'topcolors': [(list(k), v) for k, v in colors.most_common(3)],
        })
    report['rows'] = rows
    ctl.Shutdown()
    cap.Shutdown()
except Exception as e:
    report['error'] = repr(e)
finish()
