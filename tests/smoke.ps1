param([Parameter(Mandatory)][string]$Binaries)
$ErrorActionPreference='Stop'
[Console]::OutputEncoding=[Text.UTF8Encoding]::new()
$utf=[Text.UTF8Encoding]::new($false)
$stage=Join-Path $env:TEMP ('agentenv-smoke-'+[guid]::NewGuid().ToString('N'))
$project=Join-Path $stage 'Test project with spaces'
$bundle=Join-Path $project 'agentenv'
$cli=Join-Path $stage 'agentenv.exe'
$gui=Join-Path $bundle 'agentenv-installer.exe'
function Put($relative,$body){
  $p=Join-Path $project $relative
  [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($p))
  [IO.File]::WriteAllText($p,$body,$utf)
}
function Need($ok,$message){if(!$ok){throw "TEST: $message"}}
function RunCli([int]$exitCode,[string[]]$parts){
  $raw=& $cli @parts --root $project --json
  $n=$LASTEXITCODE
  $obj=($raw -join [Environment]::NewLine) | ConvertFrom-Json
  Need ($n -eq $exitCode) "Expected exit $exitCode, got $n. $raw"
  Need ($obj.protocolVersion -eq 1) 'protocol handshake'
  return $obj
}
$skill="---\nname: project-check\ndescription: Inspection checklist\n---\n# Check".Replace('\n',[string][char]10)
Put 'agentenv\env-common\env.json' '{"schema":1,"id":"common","label":"Common","version":"2.0.0","mcp":[],"tools":[{"id":"legacy-tool","entry":"agentenv/env-common/tools/legacy-tool/notes.txt"}]}'
Put 'agentenv\env-review\env.json' '{"schema":1,"id":"review","label":"Review","version":"1.0.0","mcp":["any-old-id"]}'
Put 'agentenv\env-operator\env.json' '{"schema":1,"id":"operator","label":"Operator","version":"1.0.0"}'
Put 'agentenv\env-common\prompt\agents.common.md' 'Read the project notes first.'
Put 'agentenv\env-common\specs\project-spec\spec.md' '# Fixture spec'
Put 'agentenv\env-review\skills\project-check\SKILL.md' $skill
Put 'agentenv\env-review\optional-skills\notes\SKILL.md' $skill.Replace('project-check','notes')
Put 'agentenv\env-common\tools\fixture-tool\tool.json' '{"title":"Fixture tool","description":"A file to synchronize","entry":"notes.txt"}'
Put 'agentenv\env-common\tools\fixture-tool\notes.txt' 'No scripts are executed.'
Put 'agentenv\env-review\mcp\fixture-local\mcp.json' '{"transport":"stdio","command":"missing-fixture-command","args":[],"dependencies":[{"name":"Fixture Python","version":">=3.10","action":"manual"}]}'
Put 'agentenv\env-review\mcp\fixture-remote\mcp.json' '{"transport":"http","url":"https://example.test/mcp","bearerTokenEnv":"FIXTURE_TOKEN"}'
Put 'agentenv\env-review\optional-tools\chosen-tool\tool.json' '{"title":"Fixture optional tool"}'
Put 'agentenv\env-review\optional-tools\chosen-tool\README.md' 'This is not executable.'
Put 'agentenv\env-review\optional-mcp\chosen-mcp\mcp.json' '{"transport":"http","url":"https://optional.example.invalid/mcp"}'

# Deliberately obsolete metadata and directories must not participate in deployment.
Put 'agentenv\env-common\mcp\common-local\mcp.json' '{"transport":"stdio","command":"missing-common-command"}'
Put 'agentenv\env-common\tools\legacy-tool\notes.txt' 'No descriptor; do not copy'
Put 'agentenv\env-operator\templates\agents.role.md' 'Do not load the obsolete folder'
Put 'agentenv\env-common\prompt\config.base.yaml' '# version: 9.9.9'
Put 'AGENTS.md' 'Team manual content.'
Put 'business.txt' 'Unmanaged business file'
[IO.File]::Copy((Join-Path $Binaries 'agentenv.exe'),$cli)
[IO.File]::Copy((Join-Path $Binaries 'agentenv-installer.exe'),$gui)
$version=& $cli --version
Need ($LASTEXITCODE -eq 0 -and $version -like 'AgentEnv*') 'standalone CLI starts'
$catalog=RunCli 0 @('list')
Need ($catalog.roles.Count -eq 2 -and $catalog.clients.Count -eq 8) 'detect two roles and eight adapters'
Need (@($catalog.clients | Where-Object {$_.id -eq 'antigravity'}).Count -eq 1) 'antigravity adapter listed'
$operator=(RunCli 0 @('plan','--role','operator','--client','codex','--details')).preview
Need (@($operator.changes | Where-Object {$_.path -eq 'agentenv/config.yaml'}).Count -eq 0) 'obsolete config.base.yaml is ignored'
$select=@('--role','review','--client','codex','--skill','notes')
$plan=(RunCli 0 (@('plan')+$select)).preview
Need ($plan.planId.Length -eq 64 -and $plan.onlineMcp.Count -eq 1) 'plan ID and online MCP'
Need (@($plan.inventory | Where-Object {$_.id -eq 'project-spec'}).Count -eq 1) 'confirm lists actual spec'
Need (@($plan.inventory | Where-Object {$_.id -eq 'notes'}).Count -eq 1) 'confirm lists selected skill'
Need (@($plan.inventory | Where-Object {$_.id -in @('chosen-tool','chosen-mcp')}).Count -eq 0) 'confirm excludes unselected options'
Need (($plan.inventory | Where-Object {$_.id -eq 'fixture-local'}).dependencies[0].name -eq 'Fixture Python') 'confirm includes declared dependency'
Need (!(Test-Path -LiteralPath (Join-Path $project 'agentenv\.deployment-state'))) 'preview never writes state'

# Test the WPF entry point against the bundled CLI from an isolated project.
$psi=[Diagnostics.ProcessStartInfo]::new($gui,'--smoke-test --expect-bundled-count 8 --exercise-cli')
$psi.UseShellExecute=$false;$psi.CreateNoWindow=$true;$psi.WorkingDirectory=$bundle
$p=[Diagnostics.Process]::Start($psi)
if(!$p.WaitForExit(60000)){$p.Kill();throw 'WPF + CLI test timed out'}
if($p.ExitCode -ne 0){
 $err=Join-Path $bundle 'smoke-error.txt'
 if(Test-Path -LiteralPath $err){Get-Content -LiteralPath $err -Encoding utf8}
 throw "WPF + CLI test failed: $($p.ExitCode)"
}
Need (!(Test-Path -LiteralPath (Join-Path $project 'agentenv\.deployment-state'))) 'WPF preview and doctor do not apply or write deployment state'
$workspace=Join-Path $bundle 'workspace'
Need (Test-Path -LiteralPath $workspace -PathType Container) 'WPF creates a missing installer-side workspace'
Need (@(Get-ChildItem -LiteralPath $workspace -Force -Filter '.agentenv-worker-*').Count -eq 0) 'WPF cleans up its own worker directory'
Put 'agentenv\workspace\keep.txt' 'Keep existing workspace files'
$p=[Diagnostics.Process]::Start($psi)
if(!$p.WaitForExit(60000)){$p.Kill();throw 'Second WPF workspace test timed out'}
Need ($p.ExitCode -eq 0) 'WPF reuses an existing workspace'
Need ((Get-Content -Raw -LiteralPath (Join-Path $workspace 'keep.txt')) -eq 'Keep existing workspace files') 'existing workspace file is preserved'
Need (@(Get-ChildItem -LiteralPath $workspace -Force -Filter '.agentenv-worker-*').Count -eq 0) 'worker directory removed while other content remains'

Put 'AGENTS.md' 'Team manual content changed after preview.'
$null=RunCli 1 (@('apply','--plan-id',$plan.planId)+$select)
Need (!(Test-Path -LiteralPath (Join-Path $project 'agentenv\.deployment-state'))) 'stale plan rejected before writing'
$plan=(RunCli 0 (@('plan')+$select)).preview
$applied=(RunCli 0 (@('apply','--plan-id',$plan.planId)+$select)).result
Need (!$applied.partial) 'fresh plan applies'
$optionalToolPath=Join-Path $project 'agentenv\tools\chosen-tool\tool.json'
$configFile=@(Get-ChildItem -LiteralPath $project -File -Filter 'config.toml' -Recurse | Where-Object {$_.FullName -match '\\.codex\\'})[0].FullName
$cfg=[IO.File]::ReadAllText($configFile)
Need ($cfg.Contains('fixture-local') -and $cfg.Contains('fixture-remote') -and $cfg.Contains('common-local') -and !$cfg.Contains('any-old-id')) 'both required MCP folders are used, even when legacy arrays are present'
Need (!(Test-Path -LiteralPath (Join-Path $bundle 'tools\legacy-tool'))) 'old tool catalog and missing tool.json do not deploy'
$state=Get-Content -LiteralPath (Join-Path $bundle '.deployment-state\portable.json') -Raw | ConvertFrom-Json
Need ($state.commonVersion -eq '2.0.0' -and $state.version -eq '1.0.0') 'common and role versions both come from env.json'
Need (!(Test-Path -LiteralPath $optionalToolPath) -and ([IO.File]::ReadAllText($configFile) -notmatch 'chosen-mcp')) 'optional tools and MCP excluded by default'

$rule=[IO.File]::ReadAllText((Join-Path $project 'AGENTS.md'))
Need ($rule.Contains('Team manual content changed') -and $rule.Contains('BEGIN AGENTENV ENVIRONMENT')) 'manual rules preserved'
Need ((RunCli 0 (@('plan')+$select)).preview.changes.Count -eq 0) 'second preview has no file changes'
$skills=@(Get-ChildItem -LiteralPath $project -Filter 'SKILL.md' -File -Recurse | Where-Object {$_.FullName -notmatch '\\env-review\\'})
Need ($skills.Count -ge 2) 'required and optional skills are projected'
$localSpec='agentenv/specs/project-spec/spec.md'
Put $localSpec '# My local edits'
$conflicts=(RunCli 0 (@('plan','--details')+$select)).preview
Need (@($conflicts.conflictDetails | Where-Object {$_.relative -eq $localSpec}).Length -eq 1) 'structured conflict details'
Need (@($conflicts.changes | Where-Object {$_.conflict -and $_.path -eq $localSpec}).Length -eq 1) 'local edit detected as a conflict'
$partial=(RunCli 2 (@('apply','--plan-id',$conflicts.planId)+$select)).result
Need ($partial.partial -and ($partial.kept -contains $localSpec)) 'default keeps local edit'
Need ([IO.File]::ReadAllText((Join-Path $project $localSpec)) -eq '# My local edits') 'local edit remains'
$conflicts=(RunCli 0 (@('plan')+$select)).preview
$null=RunCli 0 (@('apply','--plan-id',$conflicts.planId,'--override',$localSpec)+$select)
Need ([IO.File]::ReadAllText((Join-Path $project $localSpec)) -eq '# Fixture spec') 'explicit override succeeds'
$backup=@(Get-ChildItem -LiteralPath (Join-Path $project 'agentenv\.deployment-state\override-backups') -Filter 'spec.md' -File -Recurse)
Need ($backup.Count -eq 1 -and [IO.File]::ReadAllText($backup[0].FullName) -eq '# My local edits') 'override creates backup'
$null=RunCli 0 (@('install','--yes')+$select)
$null=RunCli 0 @('doctor')
Need ([IO.File]::ReadAllText((Join-Path $project 'business.txt')) -eq 'Unmanaged business file') 'business file untouched'
Need (!(Test-Path -LiteralPath (Join-Path $project 'openspec'))) 'does not create any legacy project directory'

$withOptions=@('--tool','chosen-tool','--mcp','chosen-mcp')
$selected=(RunCli 0 (@('plan')+$select+$withOptions)).preview
Need (@($selected.onlineMcp).Count -eq 2) 'selected optional MCP in read-only review'
$null=RunCli 0 (@('apply','--plan-id',$selected.planId)+$select+$withOptions)
Need ((Test-Path -LiteralPath $optionalToolPath) -and ([IO.File]::ReadAllText($configFile) -match 'chosen-mcp')) 'selected optional Tool and MCP deployed'
Need (@((RunCli 0 (@('plan')+$select)).preview.changes).Count -eq 0) 'optional selections retained'
$null=RunCli 0 (@('install','--yes','--no-optional-tools','--no-optional-mcp')+$select)
Need (!(Test-Path -LiteralPath $optionalToolPath) -and ([IO.File]::ReadAllText($configFile) -notmatch 'chosen-mcp')) 'deselected managed optional items removed'
Write-Output ("ALL TESTS PASSED: " + $project)

$null=RunCli 0 @('install','--yes','--role','operator','--client','codex')
Need (![IO.File]::ReadAllText((Join-Path $project 'AGENTS.md')).Contains('Do not load the obsolete folder')) 'templates/ no longer provides prompts'
$agyPlan=(RunCli 0 @('plan','--role','review','--client','codex','--client','antigravity','--mcp','chosen-mcp')).preview
Need (@($agyPlan.changes | Where-Object {$_.path -eq '.agents/mcp_config.json'}).Count -eq 1) 'antigravity plans .agents/mcp_config.json'
Need (@($agyPlan.manual | Where-Object {$_.path -eq '.agents/mcp_config.json' -and $_.item -eq 'fixture-remote'}).Count -eq 1) 'antigravity flags bearerTokenEnv MCP for manual auth'
$agyChosen=@($agyPlan.onlineMcp | Where-Object {$_.id -eq 'chosen-mcp'})[0]
Need ($agyChosen.clients -contains 'Antigravity') 'antigravity registers unauthenticated remote MCP'
$agyApplied=(RunCli 2 @('apply','--plan-id',$agyPlan.planId,'--role','review','--client','codex','--client','antigravity','--mcp','chosen-mcp')).result
$agyCfg=Get-Content -Raw -LiteralPath (Join-Path $project '.agents\mcp_config.json') | ConvertFrom-Json
Need ($agyCfg.mcpServers.'fixture-local'.command -eq 'missing-fixture-command' -and $agyCfg.mcpServers.'chosen-mcp'.serverUrl -eq 'https://optional.example.invalid/mcp' -and $null -eq $agyCfg.mcpServers.'fixture-remote') 'antigravity writes stdio and remote serverUrl entries to .agents/mcp_config.json'

# Unselecting a previously deployed client succeeds and leaves its existing config/skills intact.
$bothPlan=(RunCli 0 @('plan','--role','review','--client','codex','--client','claude')).preview
$null=RunCli 0 @('apply','--plan-id',$bothPlan.planId,'--role','review','--client','codex','--client','claude')
$claudeSkill=Join-Path $project '.claude\skills\project-check\SKILL.md'
$claudeMcp=Join-Path $project '.mcp.json'
Need ((Test-Path -LiteralPath $claudeSkill) -and (Test-Path -LiteralPath $claudeMcp)) 'claude files deployed'
$claudeMcpBefore=[IO.File]::ReadAllText($claudeMcp)
$codexOnlyPlan=(RunCli 0 @('plan','--role','review','--client','codex')).preview
Need (@($codexOnlyPlan.changes | Where-Object {$_.path -like '.claude/*' -or $_.path -eq '.mcp.json'}).Count -eq 0) 'unselected claude files are not modified or deleted'
$null=RunCli 0 @('apply','--plan-id',$codexOnlyPlan.planId,'--role','review','--client','codex')
Need ((Test-Path -LiteralPath $claudeSkill) -and ([IO.File]::ReadAllText($claudeMcp) -eq $claudeMcpBefore)) 'unselected claude files preserved after re-deploy'
$partialState=Get-Content -LiteralPath (Join-Path $bundle '.deployment-state\portable.json') -Raw | ConvertFrom-Json
Need (($partialState.Tools -join ',') -eq 'codex' -and $null -ne $partialState.Mcp.claude) 'state records only selected clients while keeping unselected MCP ownership'
$wbArgs=@('--role','review','--client','codex','--client','workbuddy')
$wbPlan=(RunCli 0 (@('plan') + $wbArgs)).preview
$wbResult=RunCli 2 (@('apply','--plan-id',$wbPlan.planId) + $wbArgs)
Need ($wbResult.result.partial -and ($wbResult.result | ConvertTo-Json -Depth 8) -match 'fixture-remote') 'WorkBuddy requires manual bearer authentication'
Need (Test-Path -LiteralPath (Join-Path $project '.workbuddy/skills/project-check/SKILL.md')) 'WorkBuddy desktop skill deployed'
Need (!(Test-Path -LiteralPath (Join-Path $project '.codebuddy/skills'))) 'no CodeBuddy skills created'
Need (Test-Path -LiteralPath (Join-Path $project '.workbuddy/mcp.json')) 'WorkBuddy MCP path unchanged'

# Skill migration cleanup and structured skill summary over CLI protocol.
Put 'agentenv\env-review\skills\project-check\nested-old\SKILL.md' "---`nname: nested-old`ndescription: old nested`n---`n# Nested"
$v1Plan=(RunCli 0 @('plan','--role','review','--client','codex','--skill','notes')).preview
$v1Res=(RunCli 0 @('apply','--plan-id',$v1Plan.planId,'--role','review','--client','codex','--skill','notes')).result
Need (Test-Path -LiteralPath (Join-Path $project '.agents/skills/project-check/nested-old/SKILL.md')) 'nested old skill installed'
Remove-Item -LiteralPath (Join-Path $project 'agentenv\env-review\skills\project-check\nested-old') -Recurse -Force
Put 'agentenv\env-review\optional-skills\nested-old\SKILL.md' "---`nname: nested-old`ndescription: latest`n---`n# Latest"
$migPlan=(RunCli 0 @('plan','--role','review','--client','codex','--skill','nested-old')).preview
Need ($migPlan.skillSummary.cleaned -eq 1 -and $migPlan.skillSummary.duplicateConflicts -eq 0) 'preview reports cleaned historical skill and zero duplicates'
$migRes=(RunCli 0 @('apply','--plan-id',$migPlan.planId,'--role','review','--client','codex','--skill','nested-old')).result
Need (!$migRes.partial -and $migRes.skillSummary.cleaned -eq 1 -and $migRes.skillSummary.duplicateConflicts -eq 0) 'apply reports cleaned historical skill'
Need (!(Test-Path -LiteralPath (Join-Path $project '.agents/skills/project-check/nested-old'))) 'old nested skill directory cleaned up'
Need (Test-Path -LiteralPath (Join-Path $project '.agents/skills/nested-old/SKILL.md')) 'new migrated skill installed'
Need (Test-Path -LiteralPath (Join-Path $project '.agents/skills/notes/SKILL.md')) 'unselected existing optional skill preserved on same-role redeploy'
Write-Output 'DIRECTORY-ONLY REGRESSION TESTS PASSED'
