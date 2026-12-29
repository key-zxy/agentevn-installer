"""Exercise opt-in MCP replacement and exact backups without running any MCP."""
import json
import subprocess
import sys
from pathlib import Path
from tempfile import TemporaryDirectory


def test(cli):
    with TemporaryDirectory(prefix='agentenv-override-test-') as temp:
        root = Path(temp)
        config = root / 'agentenv'
        for folder, name in [('env-common', 'common'), ('env-test', 'test')]:
            d = config / folder
            d.mkdir(parents=True)
            (d / 'env.json').write_text(json.dumps(
                dict(schema=1, id=name, version='1.0.0', label=name)), encoding='utf8')
        for key in ['demo', 'other']:
            p = config / 'env-test' / 'mcp' / key
            p.mkdir(parents=True)
            (p / 'mcp.json').write_text(json.dumps(
                dict(transport='stdio', command='agentenv-new', args=[key])), encoding='utf8')
        # Read the built-in client path metadata rather than guessing.
        repo = Path(__file__).resolve().parents[1]
        raw = json.loads((repo / 'src/AgentEnv.Core/clients/oh-my-pi/adapter.json').read_text(encoding='utf-8-sig'))
        from collections.abc import Mapping
        def lookup(obj):
            if isinstance(obj, str) and obj.endswith('/mcp.json') and obj.startswith('.'):
                return obj
            if isinstance(obj, Mapping):
                return next((m for v in obj.values() if (m := lookup(v))), None)
        omp = root / (lookup(raw) or '.omp/mcp.json')
        codex = root / '.codex/config.toml'
        for p in (omp, codex):
            p.parent.mkdir()
        original_toml = (b'model = "keep"\r\n\r\n[mcp_servers.demo]\r\ncommand = "legacy"\r\nargs = ["demo"]\r\n'
                         b'\r\n[mcp_servers.other]\r\ncommand = "legacy"\r\n\r\n[mcp_servers.other.env]\r\nSAMPLE = "keep"\r\n')
        original_json = b'{"stay":true,"mcpServers":{"demo":{"command":"legacy"},"other":{"command":"legacy"}}}\n'
        codex.write_bytes(original_toml)
        omp.write_bytes(original_json)

        cli_base = ['--root', str(root), '--role', 'test', '--client', 'codex', '--client', 'oh-my-pi', '--json']
        def run(cmd, extra, expect):
            proc = subprocess.run([str(cli), cmd, *cli_base, *extra], capture_output=True, encoding='utf8', timeout=30)
            data = json.loads(proc.stdout)
            assert proc.returncode == expect, data
            return data
        clear = run('plan', [], 0)['preview']
        assert {row['key'] for row in clear['mcpOverrides']} == {'codex/demo', 'oh-my-pi/demo', 'oh-my-pi/other'}, clear
        assert codex.read_bytes() == original_toml and omp.read_bytes() == original_json
        run('install', ['--yes','--override-mcp','codex/demo'], 1)
        run('plan', ['--override-mcp','codex/other'], 1)
        opt = ['--override-mcp','codex/demo','--override-mcp','oh-my-pi/demo']
        preview = run('plan', opt, 0)['preview']
        assert [(c['id'], c['action']) for c in preview['capabilityChanges'] if c['kind']=='MCP'] == [('demo', '更新')]
        chosen = preview['planId']
        assert chosen != clear['planId']
        run('apply', opt + ['--plan-id',clear['planId']], 1)
        omp.write_bytes(original_json + b'\n')
        run('apply', opt + ['--plan-id',chosen], 1)
        omp.write_bytes(original_json)
        run('apply', opt + ['--plan-id',chosen], 2)
        assert 'model = "keep"' in codex.read_text() and '[mcp_servers.other.env]' in codex.read_text()
        assert codex.read_text().count('[mcp_servers.demo]') == 1 and 'command = "agentenv-new"' in codex.read_text()
        assert json.loads(omp.read_bytes()) == dict(stay=True, mcpServers={
            'demo': {'command':'agentenv-new','args':['demo']},'other':{'command':'legacy'}})
        encoded = [p.read_bytes() for p in (config / '.deployment-state' / 'override-backups').rglob('*') if p.is_file()]
        assert sorted(encoded) == sorted([original_toml, original_json])
        print('PASS: Codex/OMP opt-in replacement, nested TOML kept, stale plan rejected, install cannot skip consent, exact backups')


if __name__ == '__main__':
    test(Path(sys.argv[1]).resolve())
