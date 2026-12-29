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

# Wrap the self-extracting WPF bundle in a tiny .NET Framework 4.x launcher so single-file
# native libraries extract into <exe-dir>\workspace\.net-cache instead of %TEMP%\.net (which EDRs often block).
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if(!(Test-Path -LiteralPath $csc)){throw "Windows .NET Framework C# compiler not found: $csc"}
$guiPayload = Join-Path $stage 'Gui\agentenv-installer.exe'
$payloadHash = (Get-FileHash -LiteralPath $guiPayload -Algorithm SHA256).Hash.ToLower().Substring(0, 12)
$payloadSize = (Get-Item -LiteralPath $guiPayload).Length
[xml]$propsXml = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props')
$ver = $propsXml.Project.PropertyGroup.Version.Trim()
$gitSha = ''
try { $gitSha = (& git -C $PSScriptRoot rev-parse HEAD 2>$null).Trim() } catch { }
$infoVer = if($gitSha){"$ver+$gitSha"}else{$ver}
$launcherDir = Join-Path $stage 'Launcher'
[void][IO.Directory]::CreateDirectory($launcherDir)
$buildInfoPath = Join-Path $launcherDir 'BuildInfo.cs'
@"
using System.Reflection;
[assembly: AssemblyTitle("AgentEnv Installer")]
[assembly: AssemblyProduct("AgentEnv")]
[assembly: AssemblyVersion("$ver.0")]
[assembly: AssemblyFileVersion("$ver.0")]
[assembly: AssemblyInformationalVersion("$infoVer")]
namespace AgentEnv.Launcher
{
    internal static class BuildInfo
    {
        internal const string PayloadTag = "$payloadHash";
        internal const long PayloadSize = $payloadSize;
    }
}
"@ | Set-Content -LiteralPath $buildInfoPath -Encoding UTF8
$wrappedGui = Join-Path $launcherDir 'agentenv-installer.exe'
& $csc /nologo /target:winexe /platform:x64 /optimize+ `
  "/out:$wrappedGui" `
  "/win32icon:$(Join-Path $PSScriptRoot 'src\AgentEnv.Gui\Branding\AgentEnv.ico')" `
  "/win32manifest:$(Join-Path $PSScriptRoot 'src\AgentEnv.Gui\app.manifest')" `
  "/resource:$guiPayload,AgentEnv.GuiPayload.exe" `
  /r:System.Windows.Forms.dll `
  (Join-Path $PSScriptRoot 'src\AgentEnv.Launcher\Program.cs') `
  $buildInfoPath
if($LASTEXITCODE -ne 0){throw "Launcher build failed"}

[void][IO.Directory]::CreateDirectory($OutputDirectory)
foreach($relative in 'Cli\agentenv.exe','Launcher\agentenv-installer.exe'){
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
