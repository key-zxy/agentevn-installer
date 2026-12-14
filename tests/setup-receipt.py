"""Reproduce an obsolete nested skill blocking tool initialization after refresh."""
import json
import subprocess
import sys
import tempfile
from pathlib import Path

cli = str(Path(sys.argv[1]).resolve())
with tempfile.TemporaryDirectory(prefix="agentenv-receipt-") as work:
    root = Path(work)
    def put(path, data):
        file = root / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(data, encoding="utf-8")
        return file
    def run(*args, expected=0):
        result = subprocess.run([cli, *args, "--root", str(root), "--json"],
                                capture_output=True, encoding="utf-8", timeout=35)
        data = json.loads(result.stdout)
        assert result.returncode == expected, data
        return data
    def preview(*args):
        return run("plan", "--role", "test", "--client", "codex", *args)["preview"]
    def apply(pre, *args, expected=0):
        return run("apply", "--role", "test", "--client", "codex", "--plan-id", pre["planId"],
                   *args, expected=expected)
    for d, ident in (("env-common", "common"), ("env-test", "test")):
        put(f"agentenv/{d}/env.json", json.dumps(dict(schema=1, id=ident, label=ident, version="1.0.0")))
    src = "agentenv/env-common/tools/example"
    installed = "agentenv/tools/example"
    put(f"{src}/tool.json", json.dumps(dict(setup=dict(kind="powershell", script="setup.ps1",
        arguments=[], writes=["agentenv/workspace/test"]))))
    put(f"{src}/setup.ps1", "throw 'This preview regression must not run a setup script'")
    stale = "skills/retired/SKILL.md"
    kept = "skills/edited/SKILL.md"
    stale_source = put(f"{src}/{stale}", "# obsolete")
    kept_source = put(f"{src}/{kept}", "# old, will be edited locally")
    put("agentenv/env-test/optional-skills/real-client-skill/SKILL.md", "# ordinary client skill")
    first = ("--skill", "real-client-skill")
    apply(preview(*first), *first)
    # Mirror a pre-upgrade receipt that did not yet record exact setup payload membership.
    receipt = root / "agentenv/.deployment-state/portable.json"
    data = json.loads(receipt.read_text(encoding="utf-8"))
    del data[next(key for key in data if key.lower() == "setupfiles")]
    receipt.write_text(json.dumps(data), encoding="utf-8")
    stale_source.unlink()
    (root / f"{installed}/{stale}").unlink()
    kept_source.unlink()
    put(f"{installed}/{kept}", "# local changes")
    current = ("--no-optional-skills",)
    clean = preview(*current)
    assert clean["manual"], clean
    apply(clean, *current, expected=2)
    data = json.loads(receipt.read_text(encoding="utf-8"))
    assert f"{installed}/{stale}" not in data[next(key for key in data if key.lower() == "files")]
    assert (root / ".agents/skills/real-client-skill/SKILL.md").is_file()
    assert (root / f"{installed}/{kept}").read_text(encoding="utf-8") == "# local changes"
    assert run("setup-tool", "--tool", "example")["setup"]["setupId"] == clean["toolSetups"][0]["setupId"]
    put(f"{installed}/setup.ps1", "# tampered")
    run("setup-tool", "--tool", "example", expected=1)
print("PASS legacy receipt migration, real client skill preservation and setup fingerprint protections")
