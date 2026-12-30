"""Load copyable builder templates through the public CLI without running their hooks."""
import json
import re
import subprocess
import sys
import tempfile
from pathlib import Path

cli = Path(sys.argv[1]).resolve()
builder = Path(__file__).resolve().parents[1] / ".agents/skills/agentenv-builder"
entry = (builder / "SKILL.md").read_text(encoding="utf-8")
assert entry.split("---", 2)[1].splitlines()[1] == "name: agentenv-builder"
for reference in re.findall(r"\((references/[^)]+)\)", entry):
    assert (builder / reference.split("#")[0]).is_file(), reference
with tempfile.TemporaryDirectory(prefix="agentenv-builder-check-") as tmp:
    root = Path(tmp)
    def put(path, content):
        path = root / path
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
    for doc in ("env-config.md", "authoring.md"):
        text = (builder / "references" / doc).read_text(encoding="utf-8")
        for path, lang, body in re.findall(r"<!-- fixture: ([^ ]+) -->\s*~~~(\w+)\n(.*?)\n~~~", text, re.S):
            if lang == "json":
                json.loads(body)
            put(path, body + "\n")
    common = "agentenv/env-common/tools/catalog-cli/"
    role = "agentenv/env-client/optional-tools/"
    put(common + "README.md", "# CLI registered as a documented tool\n")
    put(role + "catalog-ps/setup.ps1", "throw 'plan must not launch PowerShell'\n")
    put(role + "catalog-py/setup.py", "raise SystemExit('plan must not launch Python')\n")
    put(role + "catalog-probe/checks/catalog.py", "raise SystemExit('plan must not launch probes')\n")
    put(role + "catalog-npm/package.json", '{"name":"catalog-npm","version":"1.0.0","engines":{"node":">=22.20.0"}}\n')
    put(role + "catalog-npm/package-lock.json", '{"name":"catalog-npm","version":"1.0.0","lockfileVersion":3,"packages":{"":{"version":"1.0.0","dependencies":{}}}}\n')
    put(role + "catalog-npm/cli.js", "throw Error('plan must not launch Node.js');\n")
    put("agentenv/env-client/mcp/catalog-local/server.mjs", "throw Error('plan must not start MCP');\n")
    def plan(client, *extra):
        p = subprocess.run([str(cli), "plan", "--root", str(root), "--role", "client", "--client", client,
                            "--json", *extra], capture_output=True, text=True, encoding="utf-8", timeout=30)
        assert p.returncode == 0, (p.stdout, p.stderr)
        return json.loads(p.stdout)["preview"]
    minimal = plan("codex", "--no-optional")
    assert not minimal["toolSetups"], minimal
    extended = plan("codex", "--mcp", "catalog-http", "--tool", "catalog-ps", "--tool", "catalog-py",
                    "--tool", "catalog-npm", "--tool", "catalog-probe")
    assert {s["id"] for s in extended["toolSetups"]} == {"catalog-ps", "catalog-py", "catalog-npm"}, extended
    assert "https://mcp.example.invalid/mcp" in json.dumps(extended), extended
    plan("example-agent", "--no-optional")
    export = plan("workbuddy", "--client", "codex", "--client", "cursor", "--tool", "export-demo")
    step = next(s for s in export["toolSetups"] if s["id"] == "export-demo")
    assert step["skillTargets"] == [".agents/skills", ".workbuddy/skills"], step
    assert set(step["writes"]) == {"agentenv/tools/export-demo/bin", *step["skillTargets"]}
    assert not (root / "agentenv" / ".deployment-state").exists()
print("PASS: documented environment, tools, MCP modes and client adapter preview read-only")
