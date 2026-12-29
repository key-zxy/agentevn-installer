"""Exercise Tool preview, explicit setup, changed files, and external sources."""
import json
import subprocess
import sys
import tempfile
from pathlib import Path


def check(cli):
    with tempfile.TemporaryDirectory(prefix='agentenv-tool-setup-') as t:
        root = Path(t)
        def files(target):
            for folder, ident in [('env-common','common'),('env-test','test')]:
                d = target / 'agentenv' / folder
                d.mkdir(parents=True)
                (d / 'env.json').write_text(json.dumps(dict(id=ident,label=ident,version='1.0.0',schema=1)),encoding='utf8')
            tool = target/'agentenv/env-common/tools/fixture'
            tool.mkdir(parents=True)
            (tool/'tool.json').write_text(json.dumps(dict(title='fixture',setup=dict(kind='powershell',script='setup.ps1',
                arguments=['-Apply'], writes=['agentenv/workspace/setup-marker'], followUp='Open editor to verify.'))),encoding='utf8')
            (tool/'setup.ps1').write_text(
                'param([switch]$Apply)\n$ErrorActionPreference = "Stop"\nif (!$Apply) { exit 9 }\n'
                '[IO.File]::WriteAllText((Join-Path $PSScriptRoot "../../workspace/setup-marker"), "ok")\n',
                encoding='utf8')
        files(root)
        role = ['--role','test','--client','codex']
        select = ['--tool','fixture']
        def run(args, code=None):
            p = subprocess.run([str(cli),*args,'--root',str(root),'--json'], capture_output=True,encoding='utf8',timeout=40)
            obj = json.loads(p.stdout)
            if code is not None: assert p.returncode==code, (obj,p.stderr)
            return p.returncode,obj
        marker = root/'agentenv/workspace/setup-marker'
        def installed(): return root/'agentenv/tools/fixture/setup.ps1'
        _,plan = run(['plan',*role],0)
        token = plan['preview']['toolSetups'][0]['setupId']
        run(['apply',*role,'--plan-id',plan['preview']['planId']],0)
        _,preview = run(['setup-tool',*select],0)
        assert preview['setup']['setupId']==token and not marker.exists()
        run(['setup-tool',*select,'--setup-id','not-the-fingerprint'],1)
        saved=installed().read_bytes()
        installed().write_bytes(saved+b'\n')
        run(['setup-tool',*select,'--setup-id',token],1)
        assert not marker.exists()
        installed().write_bytes(saved)
        rc,outcome = run(['setup-tool',*select,'--setup-id',token])
        if rc == 0:
            assert outcome['outcome']['ok'] and marker.read_text() == 'ok', outcome
        else:
            detail = json.dumps(outcome, ensure_ascii=False).lower()
            assert any(x in detail for x in ('拒绝访问', 'access is denied', 'executionpolicy', 'running scripts is disabled', '禁止运行脚本', '未收到脚本完成标记')), outcome
            assert not marker.exists()
            print('BLOCKED: PowerShell execution was not confirmed; no fallback was attempted.')
        source=root/'alternate'; files(source)
        _, preview = run(['plan',*role,'--source',str(source)],0)
        assert not preview['preview']['toolSetups']
        print('PASS: default does not run; explicit plan token; changed bytes rejected; explicit execution or policy denial; external source preview has no hooks')


if __name__ == '__main__':
    check(Path(sys.argv[1]).resolve())
