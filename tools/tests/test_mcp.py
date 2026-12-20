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


def catalog_fixture():
    # A small OPEN RPF7. Searches only need the directory, all entries share one dummy byte.
    names = b"\0"
    entries = b""
    files = [
        "mp_f_freemode_01_demo^jbib_012_u.ydd", "mp_f_freemode_01_demo^jbib_diff_012_a_uni.ytd",
        "mp_f_freemode_01_demo^p_eyes_012.ydd", "mp_f_freemode_01_demo^jbib_112_u.ydd",
        "mp_m_freemode_01_demo^jbib_012_u.ydd", "prop_bench_01a.yft", "prop_bench_01b.ydr",
        "custom.ydr", "unrelated_012.ytd",
    ]
    for name in files:
        entries += struct.pack("<4I", len(names), 0x100, 1, 0)
        names += name.encode("ascii") + b"\0"
    names = names.ljust((len(names) + 15) // 16 * 16, b"\0")
    header = struct.pack("<8I", 0x52504637, len(files) + 1, len(names), 0x4E45504F,
                         0, 0x7FFFFF00, 1, len(files))
    index = header + entries + names
    assert len(index) <= 512
    return index.ljust(1024, b"\0")


def check_catalogs(rpc, allowed):
    archive = allowed / "catalog.rpf"
    original = catalog_fixture()
    archive.write_bytes(original)

    def invoke(tool, **args):
        reply = rpc(call(20, tool, **args))
        assert not reply["isError"], reply
        return reply["structuredContent"]

    def find(domain, **args):
        return invoke("gta_find_assets", domain=domain, archive_path=str(archive), **args)

    domains = invoke("gta_catalog")["domains"]
    index = rpc(request(21, "resources/read", uri="rpfwalker://catalog/modding"))
    assert json.loads(index["contents"][0]["text"]) == domains
    assert len({d["domain"] for d in domains}) >= 13
    for d in domains:
        domain = d["domain"]
        guide = rpc(request(22, "resources/read", uri=d["guide"]))["contents"][0]["text"]
        assert f"gta-{domain}-catalog" in guide and "(references/" not in guide
        prompt = rpc(request(23, "prompts/get", name="inspect_gtav_" + domain, arguments={"query": "пример 42"}))
        assert "пример 42" in prompt["messages"][0]["content"]["text"]
        page = invoke("gta_catalog", domain=domain, limit=100)
        assert page["total"] == d["hints"] > 0
        while True:
            for hint in page["hints"]:
                assert hint["Example"].split(".")[-1] in d["extensions"], hint
                assert hint["Pattern"] and hint["Aliases"] and hint["ArchiveHint"], hint
            if not page["hasMore"]:
                break
            page = invoke("gta_catalog", domain=domain, limit=100, offset=page["offset"] + 100)

    assert invoke("gta_catalog", query="вертолет", domain="vehicles")["total"] >= 2
    assert invoke("gta_catalog", query="prop_bench_01a.yft", domain="props")["hints"][0]["Pattern"] == "prop_bench_*"
    assert invoke("gta_catalog", query="WEAPON_TECPISTOL")["hints"][0]["Pattern"] == "w_pi_pistolsmg_m31"
    options = dict(query="ХУДИ", drawable=12, path_filter="mp_f_freemode_01")
    pair = find("clothing", **options)
    assert pair["total"] == 2 and pair["patterns"] == ["jbib_*"]
    assert all(f["slot"] == "jbib" and f["drawable"] == 12 for f in pair["results"])
    assert find("clothing", **options, extension=".YTD")["total"] == 1
    assert find("clothing", query="glasses")["results"][0]["slot"] == "p_eyes"
    assert find("clothing", drawable=12)["total"] == 4
    first = find("props", query="скамейка", limit=1)
    last = find("props", query="bench", limit=1, offset=1)
    assert first["total"] == 2 and first["hasMore"] and not last["hasMore"]
    assert {f["name"] for f in first["results"] + last["results"]} == {"prop_bench_01a.yft", "prop_bench_01b.ydr"}
    assert find("props", query="cust?m.*")["results"][0]["entry_path"] == "custom.ydr"
    for args in [dict(domain="clothing", drawable=-1), dict(domain="props", drawable=0),
                 dict(domain="props", limit=101), dict(domain="maps", extension="ydd")]:
        assert rpc(call(24, "gta_find_assets", archive_path=str(archive), **args))["isError"]
    outside = allowed.parent / "outside.rpf"
    outside.write_bytes(original)
    denied = rpc(call(25, "gta_find_assets", archive_path=str(outside), domain="props"))
    assert denied["isError"] and "outside the allowed" in str(denied)
    assert archive.read_bytes() == original
    print("PASS modding guides, prompts, catalog and read-only search")


def check_windows(rpc, allowed):
    def invoke(name, **args):
        reply = rpc(call(31, name, **args))
        assert not reply["isError"], reply
        return reply["structuredContent"]

    access = invoke("app_get_tool_access")
    assert access["read_only"] and "viewer_render_presets" in access["tools"]["WriteFiles"]
    for tool in ["app_export_asset", "app_new_file", "texture_lab", "texture_edit_ytd", "weather_generate",
                 "sprite_sheet_convert", "texture_export_image", "viewer_render_presets"]:
        blocked = rpc(call(30, tool))
        assert blocked["isError"] and "READ-ONLY" in str(blocked), blocked
    inventory = invoke("app_list_windows")
    main = next(w for w in inventory["windows"] if w["kind"] == "MainWindow")
    assert "hash" in inventory["utilities"]
    window = invoke("app_open_tool", tool="hash")
    wid = window["window_id"]
    invoke("app_control_window", window_id=wid, control="InputBox", value="adder")
    controls = invoke("app_inspect_window", window_id=wid)["controls"]
    values = {c["control"]: c["state"] for c in controls}
    assert values["UnsignedText"]["text"] == "3078201489", values
    invoke("app_control_window", window_id=wid, control="AsciiRadio", value="true")
    for win, field in [(main, "ReadOnlyModeCheckBox"), (window, "UnsignedText")]:
        blocked = rpc(call(32, "app_control_window", window_id=win["window_id"], control=field, value="false"))
        assert blocked["isError"], blocked
    assert rpc(call(33, "app_open_tool", tool="settings"))["isError"]
    assert rpc(call(34, "app_preview_asset", path=str(allowed.parent / "outside.rpf"), entry_path="custom.ydr"))["isError"]
    sample = allowed / "sample.txt"
    sample.write_text("test viewer", encoding="utf-8")
    assert invoke("app_binary_search", path=str(sample), pattern="74 65 73 74", hex=True)["Count"] == 1
    assert invoke("app_search_files", root=str(allowed), query="sample.txt")["count"] == 1
    assert rpc(call(36, "app_binary_search", path=str(allowed.parent / "outside.rpf"), pattern="test"))["isError"]
    opened = invoke("app_preview_asset", path=str(sample))["opened"]
    assert opened[0]["kind"] == "PreviewWindow" and opened[0]["inspectable"], opened
    text = invoke("app_inspect_window", window_id=opened[0]["window_id"], control="ContentBox", offset=5)
    assert text["controls"][0]["state"]["text"] == "viewer", text
    invoke("app_navigate", path=str(allowed / "catalog.rpf"), entry_path="custom.ydr")
    page = invoke("app_list_rows")
    assert any(r["Name"] == "custom.ydr" and r["selected"] for r in page["rows"]), page
    assert invoke("app_list_rows", limit=1)["hasMore"]
    assert rpc(call(35, "app_navigate", path=str(allowed / "catalog.rpf"), entry_path="../test"))["isError"]
    print("PASS Explorer navigation, window controls, JOAAT, preview and isolation")


def run_mcp(exe, root):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    profile = root / "profile"
    profile.mkdir()
    env = dict(os.environ, RPF_EXPLORER_SETTINGS_DIR=str(profile),
               RPFWALKER_MCP_PORT=str(port), TEMP=str(root), TMP=str(root))
    allowed = root / "assets"
    allowed.mkdir()
    (profile / "settings.json").write_text(json.dumps({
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
    assert "photocraft" not in json.loads(config)["mcpServers"]
    assert subprocess.run([exe, "--mcp", "--allow-write"], env=env, timeout=10).returncode == 2

    gui = subprocess.Popen([exe], env=env)
    try:
        token_path = profile / "McpHttp" / "mcp-auth.token"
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
        pc = http(call(26, "texture_photocraft_status"), token)["structuredContent"]
        exchange = profile / "PhotoCraft"
        assert pc["read_only"] and Path(pc["exchange_root"]) == exchange
        for name, args in [("texture_export_photocraft", {"texture_name": "diffuse"}),
                           ("texture_import_photocraft", {"edit_id": "missing"})]:
            refused = http(call(27, name, **args), token)
            assert refused["isError"] and "READ-ONLY" in str(refused)
        assert not exchange.exists()
        prompt = http(request(28, "prompts/get", name="edit_gtav_texture_photocraft",
                              arguments={"request": "Перекрась полосы"}), token)
        assert "Перекрась полосы" in prompt["messages"][0]["content"]["text"]
        config = subprocess.run([exe, "--print-photocraft-config"], env=env, capture_output=True, timeout=15)
        if pc["installed"]:
            servers = json.loads(config.stdout)["mcpServers"]
            assert servers["rpfwalker"] == server
            assert servers["photocraft"] == {
                "command": pc["command"],
                "args": ["mcp", "--automation-read-root", str(exchange / "Input"),
                         "--automation-read-root", str(exchange / "Edited"),
                         "--automation-write-root", str(exchange / "Edited")]}
        else:
            assert config.returncode == 2 and b"photocraft-cli.exe" in config.stderr
        print("PASS PhotoCraft setup and read-only restrictions")
        check_catalogs(lambda msg: http(msg, token), allowed)
        check_windows(lambda msg: http(msg, token), allowed)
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
