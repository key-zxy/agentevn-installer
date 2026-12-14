"""Selected missing MCPs are restored; local edits and deselections remain protected."""
import json
import re
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory

cli = Path(sys.argv[1]).resolve()
with TemporaryDirectory(prefix="agentenv-mcp-restore-") as folder:
    root = Path(folder)
    codex = root / ".codex/config.toml"

    def write(path, value):
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(value if isinstance(value, str) else json.dumps(value), encoding="utf-8")

    for role in ("common", "test"):
        write(root / f"agentenv/env-{role}/env.json",
              dict(schema=1, id=role, version="1.0.0", label=role))
    for section, key in (("mcp", "restore"), ("mcp", "edited"), ("optional-mcp", "deselected")):
        write(root / f"agentenv/env-test/{section}/{key}/mcp.json",
              dict(transport="stdio", command="fixture", args=[key]))

    def run(command, *args, code=0):
        if "--mcp" not in args:
            args = (*args, "--no-optional-mcp")
        result = subprocess.run([str(cli), command, "--root", folder, "--role", "test",
                                 "--client", "codex", "--json", *args],
                                capture_output=True, encoding="utf-8", timeout=30)
        assert result.returncode == code, (result.returncode, result.stdout, result.stderr)
        return json.loads(result.stdout)

    def without(text, key):
        updated, count = re.subn(r"(?m)^\[mcp_servers\." + key + r"\]\n(?:(?:command|args) = [^\n]*\n)+", "", text)
        assert count == 1, text
        return updated

    write(codex, 'model = "keep"\n')
    run("install", "--yes", "--mcp", "deselected")
    full = codex.read_text(encoding="utf-8")

    # Deletion inside a managed block must not get flagged, even when another table is modified.
    partial = without(without(full, "restore"), "deselected").replace(
        'command = "fixture"\nargs = ["edited"]', 'command = "local-edit"\nargs = ["edited"]')
    assert 'command = "local-edit"' in partial
    write(codex, partial)
    plan = run("plan")["preview"]
    assert [row["item"] for row in plan["manual"]] == ["edited"], plan
    assert codex.read_text(encoding="utf-8") == partial
    run("apply", "--plan-id", plan["planId"], code=2)
    merged = codex.read_text(encoding="utf-8")
    assert '[mcp_servers.restore]' in merged and 'command = "local-edit"' in merged, merged
    assert '[mcp_servers.deselected]' not in merged and 'model = "keep"' in merged, merged

    # Same-name local definition outside the block is not a missing entry.
    local = without(merged, "restore") + '\n[mcp_servers.restore]\ncommand = "manual-local"\n'
    write(codex, local)
    plan = run("plan")["preview"]
    assert {row["item"] for row in plan["manual"]} == {"restore", "edited"}, plan
    assert any(row["key"] == "codex/restore" for row in plan["mcpOverrides"]), plan
    run("apply", "--plan-id", plan["planId"], code=2)
    kept = codex.read_text(encoding="utf-8")
    assert kept.count('[mcp_servers.restore]') == 1 and 'command = "manual-local"' in kept, kept

    # The entire block, or even the entire file, can also be recreated.
    for form in ("empty-markers", "no-block", "no-file"):
        if form == "no-file":
            codex.unlink()
        else:
            markers = "# BEGIN AGENTENV ENVIRONMENT MCP\n# END AGENTENV ENVIRONMENT MCP\n" if form == "empty-markers" else ""
            write(codex, 'model = "still-keep"\n' + markers)
        plan = run("plan")["preview"]
        assert plan["manual"] == [], plan
        run("apply", "--plan-id", plan["planId"])
        text = codex.read_text(encoding="utf-8")
        assert '[mcp_servers.restore]' in text and '[mcp_servers.edited]' in text, text
        assert '[mcp_servers.deselected]' not in text, text
        if form != "no-file":
            assert 'model = "still-keep"' in text, text
print("PASS: restore selected missing TOML MCPs; protect local tables; never restore unchecked MCPs")
