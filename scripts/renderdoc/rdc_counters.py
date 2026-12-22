# -*- coding: utf-8 -*-
"""RenderDoc 离线 GPU 计数器：EventGPUDuration 耗时排行。

注意：CounterValue 取 .d（double），不要读 .u64 / .f；RenderDoc 的 GPU 耗时是双精度。
读取 COAX_RDC_PATH / COAX_RDC_REPORT。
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


out_path = os.environ.get("COAX_RDC_REPORT", os.path.join(_tmp_dir(), "rdc-counters.json"))
rdc_path = os.environ.get("COAX_RDC_PATH",
                          os.path.join(REPO_ROOT, "artifacts", "renderdoc", "coax-gpu-frame6.rdc"))
report = {'rdc': rdc_path}


def finish():
    out_dir = os.path.dirname(os.path.abspath(out_path))
    if out_dir and not os.path.isdir(out_dir):
        os.makedirs(out_dir)
    tmp_path = out_path + '.tmp'
    with open(tmp_path, 'w', encoding='utf-8') as f:
        json.dump(report, f, ensure_ascii=False, indent=1, default=str)
    os.replace(tmp_path, out_path)
    os._exit(0)


try:
    cap = rd.OpenCaptureFile()
    cap.OpenFile(rdc_path, '', None)
    sdf = cap.GetStructuredData()
    res, controller = cap.OpenCapture(rd.ReplayOptions(), None)
    counters = controller.EnumerateCounters()
    report['gpu_duration_supported'] = rd.GPUCounter.EventGPUDuration in counters
    names = {}

    def walk(a):
        names[a.eventId] = a.GetName(sdf)
        for c in a.children:
            walk(c)

    for r in controller.GetRootActions():
        walk(r)
    if report['gpu_duration_supported']:
        d = controller.DescribeCounter(rd.GPUCounter.EventGPUDuration)
        report['counter'] = {'name': d.name, 'unit': str(d.unit), 'type': str(d.resultType)}
        results = controller.FetchCounters([rd.GPUCounter.EventGPUDuration])
        timings = []
        for r in results:
            v = r.value.d
            timings.append({'eid': r.eventId, 'name': names.get(r.eventId, '?'), 'sec': v, 'ms': v * 1000.0})
        report['total_ms'] = sum(t['ms'] for t in timings)
        timings.sort(key=lambda x: -x['ms'])
        report['top'] = timings[:80]
        report['timings'] = timings
    controller.Shutdown()
    cap.Shutdown()
except Exception as e:
    report['error'] = repr(e)
finish()
