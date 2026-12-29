import json, subprocess, sys, tempfile
from pathlib import Path

cli=Path(sys.argv[1]).resolve() if len(sys.argv)>1 else Path(__file__).resolve().parents[1]/"dist/win-x64/agentenv.exe"
with tempfile.TemporaryDirectory(prefix="agentenv-installer-nested-") as tmp:
    root=Path(tmp)
    def put(rel, body="sample"):
        p=root/rel
        p.parent.mkdir(parents=True,exist_ok=True)
        p.write_text(body,encoding="utf-8")
        return p
    for role in ("common","template"):
        put(f"agentenv/env-{role}/env.json",json.dumps({"schema":1,"id":role,"label":role,"version":"1.0.0"}))
    def run(*a, ok=True):
        p=subprocess.run([str(cli),*a,"--root",tmp,"--role","template","--client","codex","--no-optional","--json"],capture_output=True,encoding="utf-8",timeout=60)
        assert (p.returncode in ((0,2) if a[0]=="apply" else (0,)))==ok,(a,p.returncode,p.stdout,p.stderr)
        return json.loads(p.stdout) if ok else p.stdout+p.stderr
    old=put("agentenv/env-template/specs/client-lua-ui/spec.md")
    p=run("plan")["preview"]
    assert "client-lua-ui" in {x["id"] for x in p["inventory"]}
    run("apply","--plan-id",p["planId"])
    assert (root/"agentenv/specs/client-lua-ui/spec.md").exists()
    old.unlink()
    old.parent.rmdir()
    put("agentenv/env-template/specs/lua/ui/spec.md")
    put("agentenv/env-template/specs/lua/ui/reference/example/spec.md")
    put("agentenv/env-common/specs/design/ui/spec.md")
    custom=put("agentenv/specs/custom/notes/spec.md","local")
    p=run("plan")["preview"]
    assert {"lua/ui","design/ui"}<={x["id"] for x in p["inventory"]}
    assert sorted((x["id"],x["action"]) for x in p["capabilityChanges"] if x["kind"]=="规范")==[("client-lua-ui","移除"),("design/ui","新增"),("lua/ui","新增")]
    assert not any(x["id"]=="lua/ui/reference/example" for x in p["inventory"])
    assert any(x["path"]=="agentenv/specs/custom/notes/spec.md" for x in p["manual"])
    assert any(x["path"]=="agentenv/specs/client-lua-ui/spec.md" and x["action"]=="remove" for x in p["changes"])
    run("apply","--plan-id",p["planId"])
    assert (root/"agentenv/specs/lua/ui/spec.md").exists()
    assert (root/"agentenv/specs/lua/ui/reference/example/spec.md").exists()
    assert (root/"agentenv/specs/design/ui/spec.md").exists()
    assert not (root/"agentenv/specs/client-lua-ui/spec.md").exists()
    assert custom.read_text(encoding="utf-8")=="local"
    overview = put("agentenv/env-common/specs/index.html", "<!doctype html><title>Shared Specs</title>")
    put("agentenv/env-template/specs/index.html", "<title>Ignored role override</title>")
    page = root/"agentenv/specs/index.html"
    p = run("plan")["preview"]
    assert any(x["path"] == "agentenv/specs/index.html" and x["action"] == "create" for x in p["changes"])
    assert "index.html" not in {x["id"] for x in p["inventory"]}
    run("apply", "--plan-id", p["planId"])
    assert page.read_bytes() == overview.read_bytes()
    assert not any(x["path"] == "agentenv/specs/index.html" for x in run("plan")["preview"]["changes"])
    page.write_text("local edit", encoding="utf-8")
    overview.write_text("<!doctype html><title>Updated Specs</title>", encoding="utf-8")
    p = run("plan")["preview"]
    assert any(x["path"] == "agentenv/specs/index.html" and x.get("conflict") for x in p["changes"])
    run("apply", "--plan-id", p["planId"])
    assert page.read_text(encoding="utf-8") == "local edit"
    print("PASS optional shared Spec index, redeploy, and local conflict protection")
    put("agentenv/env-template/specs/design/ui/spec.md")
    assert "Duplicate Spec capability path: design/ui" in run("plan",ok=False)
    print("PASS flat install, nested upgrade, same leaf across domains, custom preservation, duplicate rejection")
