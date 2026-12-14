"""Read real local setup evidence without launching any setup or trusting a stale install receipt."""
import json
import subprocess
import sys
import tempfile
from pathlib import Path

cli = str(Path(sys.argv[1]).resolve())
with tempfile.TemporaryDirectory(prefix="agentenv-deps-") as work:
    root = Path(work)
    def put(path, obj):
        p = root / path
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(obj if isinstance(obj, str) else json.dumps(obj), encoding="utf-8")
        return p

    def preview():
        r = subprocess.run([cli,"plan","--root",work,"--role","test","--client","codex","--json"],
                           capture_output=True, encoding="utf-8", timeout=30)
        assert r.returncode == 0, r.stdout + r.stderr
        return json.loads(r.stdout)["preview"]

    def versions(p):
        return {d["name"]:d.get("currentVersion") for i in p["inventory"] for d in i["dependencies"]}

    for d in ("common", "test"):
        put(f"agentenv/env-{d}/env.json", dict(schema=1,id=d,label=d,version="1.0.0"))
    src = "agentenv/env-common/tools/example"
    dst = "agentenv/tools/example"
    pointer = f"{dst}/runtime/active.path"
    manifest = "Client/Packages/manifest.json"
    put(f"{src}/setup.ps1", "throw 'preview must not execute setup'")
    put(f"{src}/tool.json", dict(payloadDirectories=["vendor/bin","vendor/dist"],
        setup=dict(kind="powershell", script="setup.ps1", arguments=[],writes=[f"{dst}/runtime"]),
        dependencies=[
            dict(name="npm",detector="npm-lock",action="install-if-missing",version="2.3.0",
                 installedVersionFile=f"{dst}/vendor/package-lock.json"),
            dict(name="python package",detector="python-metadata",action="install-if-missing",version="0.3.3",
                 installedPathPointer=pointer, installedVersionFile="demo_cli"),
            dict(name="bridge",detector="json",action="install-if-missing",version="0.3.3",
                 installedPathPointer=pointer, installedVersionFile="bridge/package.json",
                 registrationFile=manifest, registrationKey="demo.bridge")]))
    bin_path = "vendor/bin/entry.js"
    dist_path = "vendor/dist/cli/index.js"
    for file in (bin_path,dist_path,"other/bin/artifact.js","vendor/node_modules/foo/package.json"):
        put(f"{src}/{file}", "unused fixture")
    p = preview()
    assert all(v is None for v in versions(p).values()), p
    changes = {c["path"] for c in p["changes"]}
    assert {f"{dst}/{bin_path}", f"{dst}/{dist_path}"} <= changes
    assert {f"{dst}/other/bin/artifact.js",f"{dst}/vendor/node_modules/foo/package.json"}.isdisjoint(changes)
    put(pointer, "local-good\n")
    active = f"{dst}/runtime/local-good"
    put(f"{active}/demo_cli-0.3.3.dist-info/METADATA", "Name: demo-cli\nVersion: 0.3.3\n\n")
    put(f"{active}/bridge/package.json", {"version":"0.3.3"})
    registered = f"file:../../{active}/bridge"
    put(manifest, {"dependencies":{"demo.bridge":registered}})
    put(f"{dst}/vendor/package.json", {"version":"2.3.0"})
    put(f"{dst}/vendor/package-lock.json", {"packages":{"":{"version":"2.3.0","dependencies":{"foo":"^1.0.0"}},
        "node_modules/foo":{"version":"1.1.0"}, "node_modules/ignored":{"version":"2.2.2","dev":True}}})
    missing_npm = versions(preview())
    assert missing_npm == {"npm":None,"python package":"0.3.3","bridge":"0.3.3"}, missing_npm
    put(f"{dst}/vendor/node_modules/foo/package.json", {"version":"1.1.0"})
    assert versions(preview()) == {"npm":"2.3.0","python package":"0.3.3","bridge":"0.3.3"}
    put(manifest, {"dependencies":{"demo.bridge":registered+"-stale"}})
    assert versions(preview())["bridge"] is None
    put(pointer,"../local-good")
    assert versions(preview())["python package"] is None
    put(f"{dst}/vendor/node_modules/foo/package.json", {"version":"1.0.0"})
    assert versions(preview())["npm"] is None
print("dependency detection and payload regression: PASS")
