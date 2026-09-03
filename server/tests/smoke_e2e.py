#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
smoke_e2e.py — ChatACP.WorkerServer v3 独立模式端到端冒烟（10 步）。

覆盖（设计文档 §14 验收矩阵 + §10 注入通道）：
  1. GET /health（免鉴权）
  2. workspaces.register（无 bridge）→ workspaceId
  3. workers.create → pid + duty + canWrite
  4. 面板 send（async）+ 轮询 state 验证 echo 文本
  5. duty 门闩：designer 写拒绝（WRITE_FORBIDDEN）、developer 允许写
  6. /tool：primary list + worker 派生 token + 伪造 worker 拒绝 + run_workflow FORBIDDEN_MODE
  7. 权限流（__permission + approvalMode auto → allowAll 自动批准）
  8. workflow default-chain 运行 → state 轮询到 done
  9. v3 注入通道：/tool send notify=primary → notifications.wait 收到 [worker_complete]
 10. 崩溃隔离（__crash）→ server 存活 + worker status=error

用法：
  python tests/smoke_e2e.py            # 自动 spawn server（默认 8901）
  python tests/smoke_e2e.py --port 8902
  python tests/smoke_e2e.py --connect  # 连接已运行的 server（读 runtime.json）
"""
import argparse
import hashlib
import hmac as hmac_mod
import json
import os
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent  # server/
DLL = REPO_ROOT / "ChatACP.WorkerServer" / "bin" / "Debug" / "net9.0" / "ChatACP.WorkerServer.dll"
ECHO = (REPO_ROOT / "tests" / "TestAgent" / "echo-agent.mjs").as_posix()
RUNTIME_JSON = Path.home() / ".chatacp" / "worker-server" / "runtime.json"

PASS, FAIL = 0, 0


def ok(name, detail=""):
    global PASS
    PASS += 1
    print(f"  PASS  {name}" + (f"  ({detail})" if detail else ""))


def fail(name, detail=""):
    global FAIL
    FAIL += 1
    print(f"  FAIL  {name}" + (f"  ({detail})" if detail else ""))


class Client:
    def __init__(self, url, token):
        self.url = url.rstrip("/")
        self.token = token

    def _headers(self, token=None, extra=None):
        h = {"Content-Type": "application/json"}
        t = token or self.token
        if t:
            h["Authorization"] = f"Bearer {t}"
        if extra:
            h.update(extra)
        return h

    def rpc(self, method, body=None, token=None, timeout=120):
        data = json.dumps(body or {}).encode()
        req = urllib.request.Request(f"{self.url}/api/{method}", data=data, headers=self._headers(token), method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return json.loads(r.read().decode())
        except urllib.error.HTTPError as e:
            try:
                return json.loads(e.read().decode())
            except Exception:
                return {"ok": False, "error": {"code": "HTTP", "message": str(e)}}

    def tool(self, body, token=None, workspace=None, caller="primary", worker_id=None, timeout=120):
        extra = {"X-ChatACP-Caller": caller}
        if workspace:
            extra["X-ChatACP-Workspace"] = workspace
        if worker_id:
            extra["X-ChatACP-Worker-Id"] = worker_id
        data = json.dumps(body).encode()
        req = urllib.request.Request(f"{self.url}/tool", data=data, headers=self._headers(token, extra), method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return json.loads(r.read().decode())
        except urllib.error.HTTPError as e:
            try:
                return json.loads(e.read().decode())
            except Exception:
                return {"ok": False, "error": {"code": "HTTP", "message": str(e)}}

    def health(self):
        try:
            with urllib.request.urlopen(f"{self.url}/health", timeout=10) as r:
                return json.loads(r.read().decode())
        except Exception as e:
            return {"ok": False, "error": str(e)}


def wait_until(fn, timeout=30, interval=0.3, what=""):
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        last = fn()
        if last:
            return last
        time.sleep(interval)
    return last


def step_state_worker(c: Client, ws, wid):
    res = c.rpc("state", {"selectedWorkerId": wid})
    for w in res.get("result", {}).get("workers", []):
        if w.get("workerId") == wid:
            return w
    return None


def wait_worker_idle(c: Client, ws, wid, timeout=40):
    """等待 worker 空闲（busy=False 且 status 不是 running）。"""
    def _idle():
        w = step_state_worker(c, ws, wid)
        if w is None:
            return False
        return not w.get("busy") and w.get("status") not in ("running",)
    return wait_until(_idle, timeout=timeout, interval=0.2, what=f"worker {wid} idle")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--port", type=int, default=8901)
    parser.add_argument("--connect", action="store_true", help="connect to a running server instead of spawning")
    args = parser.parse_args()

    url = f"http://127.0.0.1:{args.port}"
    token = os.environ.get("CHATACP_SERVER_TOKEN", "")
    spawned = None

    if not args.connect:
        # 临时 agents.json + workspace
        tmp = Path(tempfile.mkdtemp(prefix="chatacp-smoke-"))
        agents_json = tmp / "agents.json"
        agents_json.write_text(json.dumps({
            "defaultAgent": "echo",
            "agents": {"echo": {"command": "node", "args": [ECHO], "approvalMode": "auto"}},
            "workers": {"enabled": True, "dirtyFilePolicy": "git"},
        }), encoding="utf-8")
        env = dict(os.environ, CHATACP_AGENTS_CONFIG=str(agents_json))
        print(f"[spawn] {DLL} --port {args.port}")
        spawned = subprocess.Popen(
            ["dotnet", str(DLL), "--port", str(args.port)],
            cwd=str(REPO_ROOT), env=env,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
        )

        def health_ok():
            try:
                return Client(url, "").health().get("ok") is True
            except Exception:
                return False

        if not wait_until(health_ok, timeout=40, what="server health"):
            out = spawned.stdout.read().decode(errors="replace") if spawned.stdout else ""
            print("server failed to start:\n" + out[-2000:])
            return 1
        time.sleep(1)

    if not token and RUNTIME_JSON.exists():
        token = json.loads(RUNTIME_JSON.read_text()).get("token", "")
    if not token:
        print("no token (set CHATACP_SERVER_TOKEN or runtime.json)")
        return 1
    c = Client(url, token)

    try:
        # 1 ── health
        h = c.health()
        if h.get("ok"):
            ok("health", f"version={h.get('version')}")
        else:
            fail("health", str(h))

        # 2 ── workspace register（无 bridge）
        ws_path = str(Path(tempfile.mkdtemp(prefix="chatacp-smoke-ws-")))
        res = c.rpc("workspaces.register", {"workspacePath": ws_path, "name": "smoke"})
        ws = res.get("result", {}).get("workspaceId")
        if ws:
            ok("workspaces.register", ws)
        else:
            fail("workspaces.register", str(res))
            return 1

        # 3 ── create worker
        res = c.rpc("workers.create", {"workspaceId": ws, "agentName": "echo", "duty": "designer"})
        w = res.get("result", {})
        wid = w.get("workerId")
        if wid:
            ok("workers.create", f"{wid} duty={w.get('duty')} canWrite={w.get('canWrite')}")
        else:
            fail("workers.create", str(res))
            return 1

        # 4 ── 面板 send（async）+ 轮询 state 验证 echo
        res = c.rpc("workers.send", {"workspaceId": ws, "workerId": wid, "text": "hello smoke", "wait": False})
        if res.get("ok"):
            ok("panel send async", f"delivered={res.get('result', {}).get('delivered')}")
        else:
            fail("panel send async", str(res))

        def got_echo():
            w = step_state_worker(c, ws, wid)
            if w is None:
                return False
            return any(m.get("role") == "assistant" and "echo:" in (m.get("text") or "")
                       for m in w.get("messages", []))

        ok("echo reply received") if wait_until(got_echo, timeout=40, what="echo reply") else fail("echo reply received", "no assistant echo in state")
        # hello 是 wait:False 异步 send；等 worker 空闲再进入下一回合（避免 WORKER_BUSY）
        if not wait_worker_idle(c, ws, wid, timeout=40):
            fail("echo reply received", "worker did not return to idle after hello")
            return 1

        # 5 ── duty 门闩：designer 写拒绝，developer 允许写
        test_file = str(Path(ws_path) / "smoke_write.txt")
        res = c.rpc("workers.send", {"workspaceId": ws, "workerId": wid, "text": f"__write {test_file}", "wait": True, "timeoutMs": 60000})
        if not res.get("ok"):
            fail("designer write blocked", f"send failed: {res.get('error', {}).get('code')}")
        else:
            wstate = step_state_worker(c, ws, wid)
            msgs = " ".join(m.get("text", "") for m in (wstate or {}).get("messages", []))
            # 断言用 WRITE_FORBIDDEN 错误码，而非 "forbidden" 单词（duty prompt 本身含该词，防假阳性）
            if "WRITE_FORBIDDEN" in msgs:
                ok("designer write blocked")
            else:
                fail("designer write blocked", msgs[-200:])

        res = c.rpc("workers.create", {"workspaceId": ws, "agentName": "echo", "duty": "developer"})
        dev_id = res.get("result", {}).get("workerId")
        c.rpc("workers.send", {"workspaceId": ws, "workerId": dev_id, "text": f"__write {test_file}", "wait": True, "timeoutMs": 60000})
        if os.path.exists(test_file):
            ok("developer write allowed")
        else:
            dev_state = step_state_worker(c, ws, dev_id)
            dev_msgs = " ".join(m.get("text", "") for m in (dev_state or {}).get("messages", []))
            fail("developer write allowed", dev_msgs[-200:])

        # 6 ── /tool：primary list / worker 派生 token / 伪造 worker 拒绝 / run_workflow FORBIDDEN_MODE
        res = c.tool({"mode": "list", "includeCatalog": True}, workspace=ws)
        if res.get("ok"):
            ok("tool primary list", f"workers={len(res.get('data', {}).get('workers', []))}")
        else:
            fail("tool primary list", str(res))

        secret = json.loads(RUNTIME_JSON.read_text()).get("secret", "")
        derived = hmac_mod.new(secret.encode(), wid.encode(), hashlib.sha256).hexdigest()
        res = c.tool({"mode": "list"}, token=derived, caller="worker", worker_id=wid)
        if res.get("ok"):
            ok("tool worker derived token")
        else:
            fail("tool worker derived token", str(res))

        res = c.tool({"mode": "list"}, token=derived, caller="worker", worker_id="w_forged0001")
        ok("tool forged worker rejected") if not res.get("ok") else fail("tool forged worker rejected", str(res))

        res = c.tool({"mode": "run_workflow", "presetId": "default-chain"}, token=derived, caller="worker", worker_id=wid)
        err_code = res.get("error", {}).get("code") if not res.get("ok") else None
        ok("tool run_workflow worker forbidden") if err_code == "FORBIDDEN_MODE" else fail("tool run_workflow worker forbidden", str(res))

        # 7 ── 权限流（echo __permission + approvalMode auto → allowAll）
        if not wait_worker_idle(c, ws, wid, timeout=40):
            fail("permission auto-allow", "designer not idle before __permission")
        else:
            perm_res = c.rpc("workers.send", {"workspaceId": ws, "workerId": wid, "text": "__permission", "wait": True, "timeoutMs": 60000})
            if not perm_res.get("ok"):
                print(f"    [debug] __permission send failed: {json.dumps(perm_res, ensure_ascii=False)[:300]}")
            pstate = step_state_worker(c, ws, wid)
            pmsgs = " ".join(m.get("text", "") for m in (pstate or {}).get("messages", []))
            if "permission outcome" in pmsgs or "allow_once" in pmsgs or "allow" in pmsgs.lower():
                ok("permission auto-allow")
            else:
                fail("permission auto-allow", pmsgs[-200:])

        # 8 ── workflow default-chain 运行 → 轮询到 done
        res = c.rpc("workflow.run", {"workspaceId": ws, "workflowId": "builtin:default-chain", "input": "smoke input"})
        if not res.get("ok"):
            fail("workflow.run", str(res))
        else:
            ok("workflow.run started")

            def wf_done():
                s = c.rpc("state", {})
                for wf in s.get("result", {}).get("workflows", []):
                    if wf.get("workflowId") == "builtin:default-chain" and wf.get("runStatus") in ("done", "error"):
                        return wf
                return None

            wf = wait_until(wf_done, timeout=60, what="workflow done")
            st = wf.get("runStatus") if wf else None
            if st == "done":
                ok("workflow done", st)
            else:
                detail = ""
                if wf:
                    detail = f"status={st} lastError={wf.get('lastError', '')}"
                fail("workflow done", detail)

        # 9 ── v3 注入通道：/tool send notify=primary → notifications.wait
        if not wait_worker_idle(c, ws, wid, timeout=60):
            fail("tool send notify primary", "designer not idle after workflow")
        else:
            res = c.tool({"mode": "send", "workerId": wid, "text": "inject me", "notifyMode": "primary", "wait": False}, workspace=ws)
            ok("tool send notify primary") if res.get("ok") else fail("tool send notify primary", str(res))
            ntfy = c.rpc("notifications.wait", {"workspaceId": ws, "timeoutMs": 30000}, timeout=45)
            notices = ntfy.get("result", {}).get("notices", [])
            if notices:
                txt = notices[0].get("text", "")
                if txt.startswith("[worker_complete]"):
                    ok("notifications.wait inject", f"export={notices[0].get('exportPath') is not None}")
                else:
                    fail("notifications.wait inject", txt[:200])
            else:
                fail("notifications.wait inject", f"timedOut={ntfy.get('result', {}).get('timedOut')}")

        # 10 ── 崩溃隔离：__crash → server 存活 + worker status=error
        res = c.rpc("workers.create", {"workspaceId": ws, "agentName": "echo", "duty": "reviewer"})
        crash_id = res.get("result", {}).get("workerId")
        c.rpc("workers.send", {"workspaceId": ws, "workerId": crash_id, "text": "__crash", "wait": False})
        crashed = wait_until(lambda: (step_state_worker(c, ws, crash_id) or {}).get("status") == "error", timeout=40, what="worker error")
        alive = c.health().get("ok") is True
        if crashed and alive:
            ok("crash isolation", f"worker=error server_alive={alive}")
        else:
            fail("crash isolation", f"worker_err={bool(crashed)} server_alive={alive}")

        # 清理：force stop 全部
        for w in c.rpc("state", {}).get("result", {}).get("workers", []):
            c.rpc("workers.stop", {"workerId": w["workerId"], "force": True})
    finally:
        if spawned is not None:
            spawned.terminate()
            try:
                spawned.wait(timeout=10)
            except Exception:
                spawned.kill()

    print(f"\n=== smoke: {PASS} passed, {FAIL} failed ===")
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
