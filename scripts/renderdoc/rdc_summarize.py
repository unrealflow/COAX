# -*- coding: utf-8 -*-
"""RenderDoc 离线汇总：帧统计 / draw / pass / 纹理 / debug。

用法（qrenderdoc --python，脚本末行必须 os._exit(0)，否则 qrenderdoc 不退出）：
  $env:COAX_RDC_PATH   = "<repo-root>\artifacts\renderdoc\coax-gpu-base2.rdc"
  $env:COAX_RDC_REPORT = "$env:TEMP\coax-renderdoc\rdc-summary.json"
  & "<renderdoc-dir>\qrenderdoc.exe" --python scripts\renderdoc\rdc_summarize.py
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
out_path = os.environ.get("COAX_RDC_REPORT", os.path.join(_tmp_dir(), "rdc-summary.json"))
report = {"rdc": rdc_path}


def finish():
    out_dir = os.path.dirname(os.path.abspath(out_path))
    if out_dir and not os.path.isdir(out_dir):
        os.makedirs(out_dir)
    tmp = out_path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(report, f, ensure_ascii=False, indent=1, default=str)
    os.replace(tmp, out_path)
    os._exit(0)


BPP = {
    'R8_UNORM': 1, 'R8G8_UNORM': 2, 'R8G8B8A8_UNORM': 4, 'B8G8R8A8_UNORM': 4,
    'R8G8B8A8_UNORM_SRGB': 4, 'B8G8R8A8_UNORM_SRGB': 4,
    'D24S8_TYPELESS': 4, 'D24_UNORM_S8_UINT': 4, 'D32_FLOAT': 4,
    'R16G16B16A16_FLOAT': 8, 'R32G32B32A32_FLOAT': 16, 'R8G8B8A8_SNORM': 4,
}

try:
    cap = rd.OpenCaptureFile()
    res = cap.OpenFile(rdc_path, '', None)
    report['open'] = str(res)
    sdf = cap.GetStructuredData()
    opts = rd.ReplayOptions()
    res2, controller = cap.OpenCapture(opts, None)
    report['open_capture'] = str(res2)
    if controller is None:
        finish()
    props = controller.GetAPIProperties()
    report['api'] = str(props.pipelineType)

    info = controller.GetFrameInfo()
    stats = info.stats
    draws = stats.draws
    blends = stats.blends
    layouts = stats.layouts
    vertices = stats.vertices
    shader_sets = [{'stage': str(i), 'sets': s.sets, 'calls': s.calls} for i, s in enumerate(stats.shaders)]
    report['frame_stats'] = {
        'draws': draws.calls, 'instanced': draws.instanced, 'indirect': draws.indirect,
        'blend_sets': blends.sets, 'blend_redundant': blends.redundants, 'blend_nulls': blends.nulls,
        'layout_sets': layouts.sets,
        'vb_sets': vertices.sets, 'vb_nulls': vertices.nulls,
        'shader_sets': shader_sets,
    }

    # resources
    resources = controller.GetResources()
    res_by_id = {str(r.resourceId): r for r in resources}
    parent_map = {}
    for r in resources:
        for p in r.parentResources:
            parent_map.setdefault(str(r.resourceId), []).append(str(p))

    def resolve_tex(rid):
        seen = set()
        cur = str(rid)
        while cur in parent_map and cur not in seen:
            seen.add(cur)
            cur = parent_map[cur][0]
        return cur

    textures = controller.GetTextures()
    tex_by_id = {str(t.resourceId): t for t in textures}
    tex_rows = []
    for t in textures:
        tid = str(t.resourceId)
        fmt = str(t.format.Name())
        bpp = BPP.get(fmt, 4)
        approx = t.width * t.height * bpp * max(1, t.mips) * max(1, t.msSamp)
        tex_rows.append({
            'id': tid, 'name': res_by_id[tid].name if tid in res_by_id else '',
            'w': t.width, 'h': t.height, 'fmt': fmt, 'mips': t.mips, 'samples': t.msSamp,
            'approx_bytes': approx,
        })
    report['textures'] = sorted(tex_rows, key=lambda x: -x['approx_bytes'])
    report['texture_total_bytes'] = sum(t['approx_bytes'] for t in tex_rows)
    report['buffers'] = sorted(
        [{'id': str(b.resourceId), 'name': res_by_id[str(b.resourceId)].name if str(b.resourceId) in res_by_id else '', 'bytes': b.length}
         for b in controller.GetBuffers()], key=lambda x: -x['bytes'])
    report['buffer_total_bytes'] = sum(b['bytes'] for b in report['buffers'])

    actions = []

    def walk(a):
        actions.append(a)
        for c in a.children:
            walk(c)

    for r in controller.GetRootActions():
        walk(r)

    draw_rows = []
    for a in actions:
        try:
            if not (a.flags & rd.ActionFlags.Drawcall):
                continue
            controller.SetFrameEvent(a.eventId, True)
            ps = controller.GetPipelineState()
            outs = ps.GetOutputTargets()
            rts = []
            for o in outs:
                if str(o.view) != 'ResourceId::0':
                    t = resolve_tex(o.view)
                    td = tex_by_id.get(t)
                    rts.append({'tex': t, 'name': res_by_id[t].name if t in res_by_id else '',
                                'w': td.width if td else 0, 'h': td.height if td else 0})
            ds = ps.GetDepthTarget()
            depth_tex = resolve_tex(ds.view) if str(ds.view) != 'ResourceId::0' else ''
            vp = ps.GetViewport(0)
            vs = ps.GetShader(rd.ShaderStage.Vertex)
            ps_id = ps.GetShader(rd.ShaderStage.Pixel)
            blends_arr = ps.GetColorBlends()
            blend_on = bool(blends_arr[0].enabled) if blends_arr else False
            inst = max(1, a.numInstances)
            tris = (a.numIndices // 3) * inst
            rt_key = ','.join(r['id'] if 'id' in r else r['tex'] for r in rts) or 'none'
            draw_rows.append({
                'eid': a.eventId, 'name': a.GetName(sdf), 'indices': a.numIndices, 'instances': a.numInstances,
                'tris': tris, 'rt': rt_key, 'rts': rts, 'depth': depth_tex,
                'vp': [round(vp.width), round(vp.height)], 'vs': str(vs), 'ps': str(ps_id),
                'blend': blend_on,
            })
        except Exception as e:
            draw_rows.append({'eid': a.eventId, 'error': repr(e)})

    report['draw_total'] = len(draw_rows)
    report['tri_total'] = sum(d.get('tris', 0) for d in draw_rows)
    report['draws'] = draw_rows

    # group into passes by consecutive RT+depth
    passes = []
    for d in draw_rows:
        if 'error' in d:
            continue
        key = d['rt'] + '|' + d['depth']
        if not passes or passes[-1]['key'] != key:
            passes.append({'key': key, 'rt': d['rt'], 'depth': d['depth'], 'rts': d['rts'],
                           'eid_from': d['eid'], 'eid_to': d['eid'], 'draws': 0, 'tris': 0,
                           'vs': set(), 'ps': set(), 'blends': 0})
        p = passes[-1]
        p['eid_to'] = d['eid']
        p['draws'] += 1
        p['tris'] += d['tris']
        p['vs'].add(d['vs'])
        p['ps'].add(d['ps'])
        if d['blend']:
            p['blends'] += 1
    for p in passes:
        p['vs'] = len(p['vs'])
        p['ps'] = len(p['ps'])
    report['passes'] = passes
    report['shader_unique'] = len(set(d['vs'] for d in draw_rows if 'vs' in d)) + len(set(d['ps'] for d in draw_rows if 'ps' in d))

    report['debug_messages'] = [str(m) for m in controller.GetDebugMessages()[:20]]
    controller.Shutdown()
    cap.Shutdown()
except Exception as e:
    report['error'] = repr(e)
finish()
