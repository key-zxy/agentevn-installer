"""Exercise setup exports using a synthetic project, with no external services."""
import json
import subprocess
import sys
import tempfile
from pathlib import Path

cli = Path(sys.argv[1]).resolve()
with tempfile.TemporaryDirectory(prefix="agentenv-export-") as tmp:
    root = Path(tmp)

    def put(path, text):
        dest = root / path
        dest.parent.mkdir(parents=True, exist_ok=True)
        dest.write_text(text, encoding="utf-8")

    def run(*args, ok=True):
        proc = subprocess.run([cli, *args, "--root", root, "--json"], capture_output=True, timeout=50)
        data = json.loads(proc.stdout)
        assert (proc.returncode == 0) == ok, data
        return data

    def deploy(*clients):
        args = ["--role", "test"]
        for client in clients:
            args.extend(["--client", client])
        plan = run("plan", *args)["preview"]
        run("apply", *args, "--plan-id", plan["planId"])
        return plan["toolSetups"][0]

    for ident in ("common", "test"):
        put(f"agentenv/env-{ident}/env.json", json.dumps(dict(schema=1, id=ident, label=ident, version="1.0.0")))
    src = "agentenv/env-common/tools/demo"
    put(f"{src}/tool.json", json.dumps(dict(setup=dict(kind="python", script="setup.py",
        arguments=[], writes=["agentenv/tools/demo/bin"], exportsSkills=True))))
    put(f"{src}/setup.py", """
import os
from pathlib import Path
out = Path(os.environ["AGENTENV_SKILLS_OUTPUT"]) / "export-demo"
(out / "references").mkdir(parents=True)
(out / "SKILL.md").write_text("demo")
(out / "references/note.md").write_text("hello")
if Path("fail").exists(): raise SystemExit(3)
""")
    old = deploy("claude")
    setup = deploy("workbuddy", "codex", "cursor")
    assert setup["skillTargets"] == [".agents/skills", ".workbuddy/skills"], setup
    args = ["setup-tool", "--tool", "demo", "--setup-id"]
    run(*args, old["setupId"], ok=False)
    put("fail", "")
    run(*args, setup["setupId"], ok=False)
    assert not (root / ".workbuddy/skills/export-demo").exists()
    (root / "fail").unlink()
    put(".agents/skills/export-demo/SKILL.md", "custom")
    for _ in range(2):
        run(*args, setup["setupId"])
    assert (root / ".agents/skills/export-demo/SKILL.md").read_text() == "custom"
    assert (root / ".workbuddy/skills/export-demo/references/note.md").read_text() == "hello"
    assert not (root / ".claude/skills/export-demo").exists()
    assert not (root / ".codebuddy").exists()
    assert not list((root / "agentenv/workspace").glob("skill-export-*"))
    print("PASS export selection, deduplication, stale approval, failure, preservation and retry")
