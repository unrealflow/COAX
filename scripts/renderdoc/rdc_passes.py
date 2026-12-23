# -*- coding: utf-8 -*-
"""RenderDoc 离线 pass 聚合（RT / depth / SRV / 视口 / 三角形）。

按 RT 资源 ID + depth 资源 ID 做连续段分组；同名离屏目标（如多张
Skia_ResourceAllocatorRegister）按资源 ID 区分，rt / depth 字段仍为显示名。
读取 COAX_RDC_PATH / COAX_RDC_REPORT；输出 JSON 到 COAX_RDC_REPORT。
"""
import os
import json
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
out_path = os.environ.get("COAX_RDC_REPORT", os.path.join(_tmp_dir(), "rdc-passes.json"))
report = {'rdc': rdc_path}


def finish():
    out_dir = os.path.dirname(os.path.abspath(out_path))
    if out_dir and not os.path.isdir(out_dir):
        os.makedirs(out_dir)
    tmp = out_path + '.tmp'
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(report, f, ensure_ascii=False, indent=1, default=str)
    os.replace(tmp, out_path)
    os._exit(0)


try:
    cap = rd.OpenCaptureFile()
    cap.OpenFile(rdc_path, '', None)
    sdf = cap.GetStructuredData()
    res, ctl = cap.OpenCapture(rd.ReplayOptions(), None)
    resources = ctl.GetResources()
    res_by_id = {str(r.resourceId): r for r in resources}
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
        cur = resolve(rid)
        r = res_by_id.get(cur)
        return r.name if r else cur

    def walk(a, out):
        out.append(a)
        for c in a.children:
            walk(c, out)

    actions = []
    for r in ctl.GetRootActions():
        walk(r, actions)
    rows = []
    for a in actions:
        if not (a.flags & rd.ActionFlags.Drawcall):
            continue
        try:
            ctl.SetFrameEvent(a.eventId, True)
            ps = ctl.GetPipelineState()
            outs = [o for o in ps.GetOutputTargets() if str(o.view) != 'ResourceId::0']
            draw_rts = [str(resolve(o.view)) for o in outs]
            rt = ','.join(rname(o.view) for o in outs) or 'none'
            ds = ps.GetDepthTarget()
            depth_id = str(resolve(ds.view)) if str(ds.view) != 'ResourceId::0' else ''
            depth = rname(ds.view) if depth_id else ''
            srvs = []
            for u in ps.GetReadOnlyResources(rd.ShaderStage.Pixel, True):
                d = u.descriptor
                r = str(d.resource if hasattr(d, 'resource') else d.view)
                if r and r != 'ResourceId::0':
                    srvs.append(rname(d.view))
            blends = ps.GetColorBlends()
            blend = bool(blends[0].enabled) if blends else False
            vp = ps.GetViewport(0)
            rows.append({
                'eid': a.eventId, 'rt': rt, 'depth': depth, 'draw_rts': draw_rts, 'depth_id': depth_id,
                'srvs': sorted(set(srvs)), 'blend': blend,
                'vp': "%dx%d" % (round(vp.width), round(vp.height)),
                'tris': (a.numIndices // 3) * max(1, a.numInstances),
                'vs': str(ps.GetShader(rd.ShaderStage.Vertex)),
                'ps': str(ps.GetShader(rd.ShaderStage.Pixel)),
            })
        except Exception as e:
            rows.append({'eid': a.eventId, 'error': repr(e)})
    passes = []
    for d in rows:
        if 'error' in d:
            continue
        key = ','.join(d['draw_rts']) + '|' + d['depth_id']
        if not passes or passes[-1]['key'] != key:
            passes.append({'key': key, 'rt': d['rt'], 'depth': d['depth'],
                           'rt_ids': d['draw_rts'], 'depth_id': d['depth_id'],
                           'eid0': d['eid'], 'eid1': d['eid'],
                           'draws': 0, 'tris': 0, 'blend': 0, 'vp': d['vp'], 'srvs': set(), 'shaders': set(),
                           'drawids': []})
        p = passes[-1]
        p['eid1'] = d['eid']
        p['draws'] += 1
        p['tris'] += d['tris']
        p['blend'] += 1 if d['blend'] else 0
        p['srvs'].update(d['srvs'])
        p['shaders'].add(d['vs'] + ',' + d['ps'])
        p['drawids'].append(d['eid'])
    for p in passes:
        p['srvs'] = sorted(p['srvs'])
        p['shaders'] = len(p['shaders'])
        del p['key']
    report['passes'] = passes
    report['draws'] = rows
    ctl.Shutdown()
    cap.Shutdown()
except Exception as e:
    report['error'] = repr(e)
finish()
