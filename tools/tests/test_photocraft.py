"""Live integration check for the optional PhotoCraft MCP. Requires an open RPF Walker window."""
import argparse
from contextlib import contextmanager
import json
from pathlib import Path
import subprocess


@contextmanager
def connect(command, args):
    proc = subprocess.Popen([command, *args], stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8")
    number = 0

    def request(method, **params):
        nonlocal number
        number += 1
        message = dict(jsonrpc="2.0", method=method, params=params)
        if not method.startswith("notifications/"):
            message["id"] = number
        proc.stdin.write(json.dumps(message) + "\n")
        proc.stdin.flush()
        if "id" not in message:
            return
        for line in proc.stdout:
            if not line.strip():
                continue
            reply = json.loads(line)
            if reply.get("id") != number:
                continue
            if "error" in reply:
                raise RuntimeError(reply["error"])
            return reply["result"]
        raise RuntimeError(f"MCP disconnected: {command}")

    def call(name, **args):
        reply = request("tools/call", name=name, arguments=args)
        if reply.get("isError"):
            raise RuntimeError(reply["content"][0]["text"])
        return reply.get("structuredContent", reply["content"])

    try:
        info = request("initialize", protocolVersion="2024-11-05", capabilities={},
                       clientInfo={"name": "texture-test", "version": "1"})["serverInfo"]
        print(info["name"], info["version"])
        request("notifications/initialized")
        yield call
    finally:
        proc.stdin.close()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()
        proc.stdout.close()


def run(rpf, photo, ytd, name):
    original = ytd.read_bytes()
    source = dict(local_file_path=str(ytd), texture_name=name)
    edit = rpf("texture_export_photocraft", **source)
    photo("doc_open", path=edit["input_png"])
    photo("command_run", id="layer.newAdjustmentLayer.hueSaturation", params={"hue": 120})
    preview = photo("doc_render_preview", max_side=256)
    assert any(item["type"] == "image" for item in preview)
    photo("doc_export", path=edit["edited_png"], format="png")
    result = rpf("texture_import_photocraft", edit_id=edit["edit_id"])
    output = Path(result["output_ytd"])
    assert output != ytd and output.is_file() and not result["archive_modified"]
    assert original == ytd.read_bytes()
    assert all(result[key] == edit[key] for key in ("texture_name", "format", "width", "height", "mip_levels"))
    check = rpf("texture_export_photocraft", local_file_path=str(output), texture_name=name)
    print("PNG до правки", edit["input_png"])
    print("PNG из нового YTD", check["input_png"])
    print("Максимальная погрешность альфы", result["max_alpha_error"])
    print("PASS — копия YTD", output)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("ytd", type=Path)
    parser.add_argument("texture")
    parser.add_argument("--exe", type=Path, default=Path("BUILD-WPF/RPF Walker.exe"))
    parser.add_argument("--probe", action="store_true", help="Check connections only")
    opt = parser.parse_args()
    exe = opt.exe.resolve(strict=True)
    config = subprocess.check_output([exe, "--print-photocraft-config"], timeout=15)
    servers = json.loads(config)["mcpServers"]
    with connect(**servers["rpfwalker"]) as rpf, connect(**servers["photocraft"]) as photo:
        photo("session_list")
        status = rpf("texture_photocraft_status")
        print("Папка обмена", status["exchange_root"])
        if opt.probe:
            print("PASS — оба сервера подключены")
            return
        if status["read_only"]:
            input("В RPF Walker нажмите Ctrl+Shift+A, снимите READ-ONLY и нажмите Enter здесь. ")
        run(rpf, photo, opt.ytd.resolve(strict=True), opt.texture)
        print("Включите READ-ONLY снова или закройте тестовое окно.")


if __name__ == "__main__":
    main()
