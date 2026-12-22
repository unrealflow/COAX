# -*- coding: utf-8 -*-
"""提取最后一帧 draw 的输出 RT 原始像素与元数据。

环境变量：
  COAX_RDC_PATH  输入 .rdc（默认 artifacts/renderdoc/coax-gpu-newchat.rdc）
  COAX_RDC_OUT   输出前缀（生成 <out>.raw 与 <out>.json；默认 %TEMP%/coax-renderdoc/last-rt）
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
out = os.environ.get("COAX_RDC_OUT", os.path.join(_tmp_dir(), "last-rt"))
out_dir = os.path.dirname(os.path.abspath(out))
if out_dir and not os.path.isdir(out_dir):
    os.makedirs(out_dir)

try:
    cap = rd.OpenCaptureFile()
    cap.OpenFile(rdc_path, '', None)
    res, ctl = cap.OpenCapture(rd.ReplayOptions(), None)
    acts = ctl.GetRootActions()
    last = None

    def walk(a):
        global last
        if a.flags & rd.ActionFlags.Drawcall:
            last = a
        for c in a.children:
            walk(c)

    for a in acts:
        walk(a)
    if last is None:
        raise RuntimeError("no drawcall in capture: " + rdc_path)
    ctl.SetFrameEvent(last.eventId, True)
    ps = ctl.GetPipelineState()
    rt = ps.GetOutputTargets()[0].resource
    tex = [t for t in ctl.GetTextures() if t.resourceId == rt][0]
    data = ctl.GetTextureData(rt, rd.Subresource(0, 0, 0))
    with open(out + '.raw', 'wb') as f:
        f.write(bytes(data))
    with open(out + '.json', 'w', encoding='utf-8') as f:
        json.dump({
            'w': tex.width, 'h': tex.height, 'fmt': str(tex.format),
            'eid': last.eventId, 'rdc': rdc_path, 'bytes': len(data),
        }, f, ensure_ascii=False, indent=1)
    ctl.Shutdown()
    cap.Shutdown()
except Exception as e:
    try:
        with open(out + '.json', 'w', encoding='utf-8') as f:
            json.dump({'error': repr(e), 'rdc': rdc_path}, f, indent=1)
    except Exception:
        pass
# qrenderdoc --python 要求脚本末行显式退出，否则进程常驻。
os._exit(0)
