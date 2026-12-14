"""Exercise the explicit probe trust boundary through the shipped CLI."""
import json
import subprocess
import sys
import tempfile
from pathlib import Path

cli = Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory(prefix="agentenv-probes-") as tmp:
    root = Path(tmp)
    def put(relative, data):
        p = root / relative
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(json.dumps(data) if isinstance(data, dict) else data, encoding="utf-8")
        return p

    def run(*args, code=0):
        proc = subprocess.run([str(cli), *args, "--root", tmp, "--json"],
                              capture_output=True, encoding="utf-8", timeout=35)
        assert proc.returncode == code, (proc.returncode, proc.stdout, proc.stderr)
        return json.loads(proc.stdout)

    for role in ("common", "test"):
        put(f"agentenv/env-{role}/env.json", dict(schema=1,id=role,label=role,version="1.0.0"))
    tool = "agentenv/env-common/tools/example"
    allowed = put(f"{tool}/checks/installed.cjs", "require('fs').writeFileSync('executed', 'yes');" +
                 "console.log(JSON.stringify({status:'installed',version:'1.2.0'}));")
    put(f"{tool}/checks/missing.cjs", "console.log(JSON.stringify({status:'missing'}));")
    put(f"{tool}/checks/bad.cjs", "console.log('not JSON');")
    put(f"{tool}/checks/slow.cjs", "setInterval(() => {}, 1000);")
    manifest = {"dependencies": [
        dict(name=name, action="require", version=req,
             probe=dict(runner="node", entry=f"checks/{name}.cjs",timeoutMs=timeout))
        for name, req, timeout in (("installed",">=1.2",5000),("missing","1.2.0",5000),
                                  ("bad","1.2.0",5000),("slow","1.2.0",1000))]}
    put(f"{tool}/tool.json", manifest)
    args = ("check-tool","--role","test","--tool","example")
    first = run(*args)["probes"]
    preview = run("plan","--role","test","--client","codex")["preview"]
    assert len(first["entries"]) == 4 and not (root/"executed").exists()
    assert any(entry["id"] == "example" and entry["dependencies"][0]["probe"]["runner"] == "node"
               for entry in preview["inventory"])
    run(*args, "--source", tmp, "--probe-id",first["probeId"], code=1)
    assert not (root/"executed").exists()
    with allowed.open("a",encoding="utf-8") as f:
        f.write("\n// change after approval")
    run(*args, "--probe-id", first["probeId"],code=1)
    assert not (root/"executed").exists()
    second = run(*args)["probes"]
    rows = {r["name"]:r for r in run(*args, "--probe-id", second["probeId"])["results"]}
    assert (root/"executed").exists(), rows
    assert rows["installed"]["version"] == "1.2.0" and rows["installed"]["satisfies"] is True, rows
    assert rows["missing"]["status"] == "missing" and rows["missing"]["satisfies"] is False, rows
    assert rows["bad"]["status"] == "unknown" and rows["bad"]["satisfies"] is None, rows
    assert rows["slow"]["status"] == "unknown" and "超时" in rows["slow"]["detail"], rows
    assert not (root/"agentenv"/".deployment-state").exists(), "must not deploy or store approval"
    manifest["dependencies"][0]["probe"]["entry"] = "checks/../outside.cjs"
    put(f"{tool}/tool.json",manifest)
    run(*args,code=1)
print("PASS: probe description/no autorun, approval binding, source isolation, outcomes, timeout and sandbox path rejection")
