param([string]$Dotnet = 'dotnet', [string]$RuntimeVersion = '10.0.15', [string]$OutputDirectory)
$ErrorActionPreference='Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_NOLOGO='1'
if(!$OutputDirectory){$OutputDirectory=Join-Path $PSScriptRoot 'dist\win-x64'}
$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory)
$distRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'dist'))
$stage=Join-Path $distRoot ('.build-'+[guid]::NewGuid().ToString('N'))
foreach($name in 'Cli','Gui'){
  $proj=Join-Path $PSScriptRoot "src\AgentEnv.$name\AgentEnv.$name.csproj"
  $extra=@()
  if($name -eq 'Gui'){$extra+=('-p:AgentEnvWorker='+(Join-Path $stage 'Cli\agentenv.exe'))}
  & $Dotnet publish $proj @extra -c Release -r win-x64 --self-contained true "-p:RuntimeFrameworkVersion=$RuntimeVersion" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None --ignore-failed-sources -o (Join-Path $stage $name)
  if($LASTEXITCODE -ne 0){throw "Publish failed: $name"}
}
[void][IO.Directory]::CreateDirectory($OutputDirectory)
foreach($relative in 'Cli\agentenv.exe','Gui\agentenv-installer.exe'){
  $artifact=Join-Path $stage $relative
  $target=Join-Path $OutputDirectory ([IO.Path]::GetFileName($artifact))
  [IO.File]::Copy($artifact,$target,$true)
  Get-FileHash -LiteralPath $target -Algorithm SHA256
}

# Only remove this build's staging area, after both final executables were copied.
try {
  $resolved=(Resolve-Path -LiteralPath $stage).ProviderPath
  $resolvedDist=(Resolve-Path -LiteralPath $distRoot).ProviderPath
  $stageInfo=Get-Item -LiteralPath $resolved
  if(![string]::Equals([IO.Path]::GetDirectoryName($resolved),$resolvedDist,[StringComparison]::OrdinalIgnoreCase) -or
     $stageInfo.Name -notmatch '^\.build-[0-9a-f]{32}$' -or
     ($stageInfo.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
     $OutputDirectory.Equals($resolved,[StringComparison]::OrdinalIgnoreCase) -or
     $OutputDirectory.StartsWith($resolved+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){
    throw "Unsafe staging path: $resolved"
  }
  Remove-Item -LiteralPath $resolved -Recurse -Force
} catch {
  Write-Warning "Build succeeded, but its staging files were retained: $($_.Exception.Message)"
}
