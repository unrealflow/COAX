#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""focus_hub.py — Hub（专属 Primary 会话）端到端验证。"""
import hashlib, hmac as hmac_mod, json, os, subprocess, sys, tempfile, time, urllib.request, urllib.error
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
DLL = REPO_ROOT / "ChatACP.WorkerServer" / "bin" / "Debug" / "net9.0" / "ChatACP.WorkerServer.dll"
ECHO = (REPO_ROOT / "tests" / "TestAgent" / "echo-agent.mjs").as_posix()
RUNTIME_JSON = Path(r"C:\Users\Administrator\.chatacp\worker-server\runtime.json")
PASS, FAIL = 0, 0

def check(name, cond, detail=""):
    global PASS, FAIL
    if cond: PASS += 1; print(f"  PASS  {name}")
    else: FAIL += 1; print(f"  FAIL  {name}  ({detail})")

def wait_until(fn, timeout=30, interval=0.3):
    deadline = time.time() + timeout
    while time.time() < deadline:
        v = fn()
        if v: return v
        time.sleep(interval)
    return None

def main():
    port = 8912
    url = f"http://127.0.0.1:{port}"
    tmp = Path(tempfile.mkdtemp(prefix="chatacp-hub-"))
    agents_json = tmp / "agents.json"
    agents_json.write_text(json.dumps({
        "defaultAgent": "echo",
        "agents": {"echo": {"command": "node", "args": [ECHO], "approvalMode": "auto"}},
        "workers": {"enabled": True},
    }), encoding="utf-8")
    env = dict(os.environ, CHATACP_AGENTS_CONFIG=str(agents_json))
    spawned = subprocess.Popen(["dotnet", str(DLL), "--port", str(port)],
        cwd=str(REPO_ROOT), env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    def health_ok():
        try: return json.loads(urllib.request.urlopen(f"{url}/health", timeout=3).read()).get("ok")
        except Exception: return False
    if not wait_until(health_ok, timeout=40): print("server failed"); return 1
    time.sleep(1)
    token = json.loads(RUNTIME_JSON.read_text()).get("token", "")
    secret = json.loads(RUNTIME_JSON.read_text()).get("secret", "")

    def rpc(method, body, timeout=120):
        data = json.dumps(body).encode()
        req = urllib.request.Request(f"{url}/api/{method}", data=data,
            headers={"Content-Type": "application/json", "Authorization": f"Bearer {token}"}, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r: return json.loads(r.read().decode())
        except urllib.error.HTTPError as e: return json.loads(e.read().decode())

    def tool(body, bearer, worker_id=None, workspace=None, timeout=60):
        headers = {"Content-Type": "application/json", "Authorization": f"Bearer {bearer}",
                   "X-ChatACP-Caller": "worker"}
        if worker_id: headers["X-ChatACP-Worker-Id"] = worker_id
        if workspace: headers["X-ChatACP-Workspace"] = workspace
        req = urllib.request.Request(f"{url}/tool", data=json.dumps(body).encode(), headers=headers, method="POST")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r: return json.loads(r.read().decode())
        except urllib.error.HTTPError as e: return json.loads(e.read().decode())

    def state_worker(wid):
        st = rpc("state", {"selectedWorkerId": wid})
        for w in st.get("result", {}).get("workers", []):
            if w.get("workerId") == wid: return w
        return None

    ws = rpc("workspaces.register", {"workspacePath": str(Path(tempfile.mkdtemp(prefix="chatacp-hub-ws-")))})
    ws_id = ws["result"]["workspaceId"]

    # 1) 面板拉 hub（role=hub）
    r = rpc("workers.create", {"workspaceId": ws_id, "agentName": "echo", "role": "hub"})
    hub = r.get("result", {})
    check("hub create role=hub", hub.get("role") == "hub" and hub.get("canWrite") is True, str(r)[:200])
    check("hub id prefix", str(hub.get("workerId", "")).startswith("hub_"), hub.get("workerId", ""))

    # 2) 幂等
    r2 = rpc("workers.create", {"workspaceId": ws_id, "agentName": "echo", "role": "hub"})
    check("hub create idempotent", r2.get("result", {}).get("workerId") == hub.get("workerId"))

    # 3) MCP 通道建 hub → FORBIDDEN
    r3 = tool({"mode": "list"}, token)  # warm
    mcp_create = tool({"mode": "send", "workerId": "__none__", "text": "x"}, token)  # placeholder
    # 直接用 panel-only 断言：api 层以 mcp caller 建 hub 无法经 HTTP 模拟，跳过（单测覆盖）

    # 4) send hub → 透传（无 duty inject 前缀）
    rpc("workers.send", {"workspaceId": ws_id, "workerId": hub["workerId"], "text": "plain task text", "wait": True, "timeoutMs": 30000})
    st = wait_until(lambda: (state_worker(hub["workerId"]) or {}).get("messages") or [], timeout=20)
    msgs = (state_worker(hub["workerId"]) or {}).get("messages") or []
    user_msgs = [m for m in msgs if m.get("role") == "user"]
    check("hub send passthrough", bool(user_msgs) and user_msgs[-1].get("text") == "plain task text",
          (user_msgs[-1].get("text", "")[:120] if user_msgs else "no user msg"))

    # 5) hub 派生 token → /tool run_workflow 放行（primary 升级）
    hub_token = hmac_mod.new(secret.encode(), hub["workerId"].encode(), hashlib.sha256).hexdigest()
    r5 = tool({"mode": "run_workflow", "workflowId": "builtin:default-chain", "input": "hub test"},
              hub_token, worker_id=hub["workerId"])
    check("hub token run_workflow allowed", r5.get("ok") is True,
          json.dumps(r5.get("error", r5), ensure_ascii=False)[:160])
    # workflow 会跑起来（无 designer worker → agent skip → done）
    done = wait_until(lambda: any(
        w.get("workflowId") == "builtin:default-chain" and w.get("runStatus") in ("done", "error")
        for w in (rpc("state", {}).get("result", {}).get("workflows") or [])), timeout=45)
    check("hub-triggered workflow finished", bool(done))

    # 6) 普通 worker token → 仍 FORBIDDEN（防伪造回归）
    w = rpc("workers.create", {"workspaceId": ws_id, "agentName": "echo", "duty": "designer"}).get("result", {})
    wtok = hmac_mod.new(secret.encode(), w["workerId"].encode(), hashlib.sha256).hexdigest()
    r6 = tool({"mode": "run_workflow", "presetId": "default-chain"}, wtok, worker_id=w["workerId"])
    check("worker token still forbidden", r6.get("ok") is False and r6.get("error", {}).get("code") == "FORBIDDEN_MODE",
          json.dumps(r6.get("error", {}), ensure_ascii=False)[:120])

    # 7) state 里 role 字段
    check("state role=hub", (state_worker(hub["workerId"]) or {}).get("role") == "hub")

    # 清理
    for wk in (rpc("state", {}).get("result", {}).get("workers") or []):
        rpc("workers.stop", {"workerId": wk["workerId"], "force": True})
    spawned.terminate()
    try: spawned.wait(timeout=10)
    except Exception: spawned.kill()

    print(f"\n=== hub e2e: {PASS} passed, {FAIL} failed ===")
    return 0 if FAIL == 0 else 1

if __name__ == "__main__":
    sys.exit(main())
