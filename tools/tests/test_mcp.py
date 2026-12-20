"""Windows integration test. Run with Python 3 and a built RPF Walker.exe."""
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request


def request(number, method, **params):
    return {"jsonrpc": "2.0", "id": number, "method": method, "params": params}


def call(number, name, **args):
    return request(number, "tools/call", name=name, arguments=args)


def run_mcp(exe, root):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    env = dict(os.environ, RPF_EXPLORER_SETTINGS_DIR=str(root),
               RPFWALKER_MCP_PORT=str(port), TEMP=str(root), TMP=str(root))
    allowed = root / "assets"
    allowed.mkdir()
    (root / "settings.json").write_text(json.dumps({
        "McpHttpEnabled": True, "McpAllowedRoots": [str(allowed)]
    }), encoding="utf-8")
    # Minimal unencrypted RPF7 with one empty root directory.
    archive = allowed / "тест.rpf"
    original = struct.pack("<8I", 0x52504637, 1, 16, 0x4E45504F,
                           0, 0x7FFFFF00, 1, 0).ljust(512, b"\0")
    archive.write_bytes(original)
    config = subprocess.check_output([exe, "--print-mcp-config"], env=env, timeout=15)
    server = json.loads(config)["mcpServers"]["rpfwalker"]
    assert Path(server["command"]) == exe and server["args"] == ["--mcp"]
    assert subprocess.run([exe, "--mcp", "--allow-write"], env=env, timeout=10).returncode == 2

    gui = subprocess.Popen([exe], env=env)
    try:
        token_path = root / "McpHttp" / "mcp-auth.token"
        deadline = time.monotonic() + 20
        while not token_path.exists() and time.monotonic() < deadline:
            assert gui.poll() is None, "WPF exited during startup"
            time.sleep(.1)
        assert token_path.exists(), "GUI failed to initialize MCP"
        token = token_path.read_text(encoding="utf-8")
        batch = [
            request(1, "initialize", protocolVersion="2024-11-05", capabilities={},
                    clientInfo={"name": "integration", "version": "1"}),
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            request(2, "tools/list"), request(3, "resources/list"), request(4, "prompts/list"),
            call(5, "app_get_status"),
            call(6, "rpf_open_archive", archive_path=str(archive), open_in_gui=False),
            call(7, "archive_create_change_plan", archive_path=str(archive),
                 changes=[{"action": "mkdir", "new_name": "demo"}]),
            call(8, "archive_apply_plan", plan_id="invalid"),
            call(9, "rpf_open_archive", archive_path=str(root / "outside.rpf")),
            call(10, "model_generate_blender_script"),
            request(11, "resources/read", uri="rpfwalker://application/status"),
            call(12, "viewer_get_state"),
            request(17, "prompts/get", name="analyze_gtav_archive", arguments={"archive_path": str(archive)}),
            call(18, "rpf_list_directory", archive_path=str(archive)),
        ]
        data = "".join(json.dumps(item, ensure_ascii=False) + "\n" for item in batch).encode()
        raw = subprocess.check_output([exe, "--mcp"], env=env, input=data, timeout=45)
        replies = [json.loads(line) for line in raw.splitlines()]
        assert len(replies) == len(batch) - 1, raw[:400]
        results = {r["id"]: r["result"] for r in replies if "result" in r}
        assert len(results) == len(replies), [r for r in replies if "error" in r]
        assert results[1]["serverInfo"]["name"] == "rpfwalker-mcp"
        names = [tool["name"] for tool in results[2]["tools"]]
        assert len(names) == len(set(names)) and "rpf_search_files" in names
        print("STDIO:", len(names), "tools,", len(results[3]["resources"]), "resources,",
              len(results[4]["prompts"]), "prompts")
        for i in [5, 6, 7, 12, 18]:
            assert not results[i]["isError"], results[i]
        assert json.loads(results[11]["contents"][0]["text"])["GuiConnected"]
        for i in [8, 10]:
            assert results[i]["isError"] and "READ-ONLY" in str(results[i]), results[i]
        assert "outside the allowed" in str(results[9]), results[9]
        assert archive.name in results[17]["messages"][0]["content"]["text"]
        plan = results[7]["structuredContent"]["plan"]["PlanId"]

        def http(rpc, auth=None, origin=None):
            headers = {"Content-Type": "application/json"}
            if auth:
                headers["Authorization"] = "Bearer " + auth
            if origin:
                headers["Origin"] = origin
            req = urllib.request.Request(f"http://127.0.0.1:{port}/mcp", json.dumps(rpc).encode(), headers)
            with urllib.request.urlopen(req, timeout=10) as response:
                return json.load(response)["result"]

        for auth, origin, expected in [(None, None, 401), ("bad", None, 401),
                                       (token, "https://example.com", 403)]:
            try:
                http(request(13, "ping"), auth, origin)
                raise AssertionError("Unexpected HTTP access")
            except urllib.error.HTTPError as error:
                assert error.code == expected, error.code
        assert http(request(14, "ping"), token)["readOnly"]
        pending = http(call(15, "archive_list_pending_plans"), token)["structuredContent"]["plans"]
        assert [p["PlanId"] for p in pending] == [plan]
        denied = http(call(16, "archive_confirm_plan", plan_id=plan, approve=True), token)
        assert denied["isError"] and "READ-ONLY" in str(denied)
        assert archive.read_bytes() == original
        print("PASS GUI, RPF, shared plans, read-only, allowed paths and HTTP authentication")
    finally:
        if gui.poll() is None:
            gui.terminate()
        gui.wait(timeout=10)


if __name__ == "__main__":
    path = Path(sys.argv[1] if len(sys.argv) > 1 else "BUILD-WPF/RPF Walker.exe").resolve(strict=True)
    with tempfile.TemporaryDirectory(prefix="rpf-mcp-") as directory:
        run_mcp(path, Path(directory))
