#!/usr/bin/env python3
"""MCP 工具调用辅助：发一次 tools/call 并打印结果，供人工测试使用。

用法:
  python scripts/mcp_call.py <tool_name> [json参数]
  python scripts/mcp_call.py --list
可选: --url http://localhost:19877 （默认 19877）

会话 ID 缓存在 %TEMP%/rimworld_mcp_test_session.txt，失效自动重建。
"""
import json, os, sys, time, urllib.request

URL = "http://localhost:19877/mcp"
SESSION_FILE = os.path.join(os.environ.get("TEMP", "/tmp"), "rimworld_mcp_test_session.txt")


def post(payload, sid=None, timeout=60):
    req = urllib.request.Request(URL, data=json.dumps(payload).encode("utf-8"),
                                 headers={"Content-Type": "application/json"}, method="POST")
    if sid:
        req.add_header("Mcp-Session-Id", sid)
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return resp, resp.read().decode("utf-8")


def parse_sse(raw):
    for line in raw.splitlines():
        if line.startswith("data: "):
            return json.loads(line[6:])
    return json.loads(raw)  # 非 SSE 包装的响应


def get_session():
    sid = ""
    if os.path.exists(SESSION_FILE):
        sid = open(SESSION_FILE).read().strip()
        if sid:
            try:
                _, raw = post({"jsonrpc": "2.0", "id": 0, "method": "ping"}, sid, timeout=10)
                if "error" not in parse_sse(raw):
                    return sid
            except Exception:
                pass
    resp, raw = post({"jsonrpc": "2.0", "id": 0, "method": "initialize",
                      "params": {"protocolVersion": "2025-03-26", "capabilities": {},
                                 "clientInfo": {"name": "mcp-call", "version": "1.0"}}}, timeout=10)
    sid = resp.headers.get("Mcp-Session-Id", "")
    if sid:
        open(SESSION_FILE, "w").write(sid)
    return sid


def main():
    global URL
    args = sys.argv[1:]
    if "--url" in args:
        i = args.index("--url")
        URL = args[i + 1]
        args = args[:i] + args[i + 2:]
    sid = get_session()
    if not sid:
        print("ERROR: 无法建立 MCP 会话"); sys.exit(1)

    if args and args[0] == "--list":
        payload = {"jsonrpc": "2.0", "id": 1, "method": "tools/list"}
    else:
        if not args:
            print(__doc__); sys.exit(2)
        tool_args = json.loads(args[1]) if len(args) > 1 else {}
        payload = {"jsonrpc": "2.0", "id": 1, "method": "tools/call",
                   "params": {"name": args[0], "arguments": tool_args}}

    t0 = time.time()
    _, raw = post(payload, sid)
    dt = (time.time() - t0) * 1000
    result = parse_sse(raw).get("result", {})
    status = "ERROR" if result.get("isError") else "OK"
    text = result.get("content", [{}])[0].get("text", "")
    print(f"[{status} {dt:.0f}ms] {text}")


if __name__ == "__main__":
    main()
