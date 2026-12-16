# Run the production guard under Inno Setup without touching a real Studio installation.
param([string]$Compiler = 'ISCC.exe')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$base = [IO.Directory]::CreateDirectory((Join-Path $root 'bin')).FullName
$work = Join-Path $base ("studio-guard-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    Copy-Item "$root/scripts/version-guard.iss" "$work/version-guard.iss"
    Set-Content "$work/payload.txt" 'updated' -Encoding ascii -NoNewline
    @'
#define StudioAppId "ru.skopka.studio.guard-test"
[Setup]
AppId={#StudioAppId}
AppName=Studio guard test
AppVersion={#ProductVersion}
DefaultDirName={src}\target
PrivilegesRequired=lowest
Uninstallable=no
UsePreviousAppDir=no
OutputDir=.
OutputBaseFilename=guard
[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
[Files]
Source: "payload.txt"; DestDir: "{app}"; Flags: ignoreversion
#include "version-guard.iss"
'@ | Set-Content "$work/guard.iss" -Encoding utf8
    function Build-GuardFixture([string]$Version) {
        & $Compiler /Q "/DProductVersion=$Version" "$work/guard.iss"
        if ($LASTEXITCODE) { throw 'Guard compilation failed' }
    }
    function Test-GuardInstall([string]$Installed, [bool]$Blocked, [string]$Language = 'en') {
        $target = [IO.Directory]::CreateDirectory((Join-Path $work ([guid]::NewGuid().ToString('N')))).FullName
        Set-Content "$target/payload.txt" 'original' -Encoding ascii -NoNewline
        if ($Installed -eq 'missing') { Set-Content "$target/Skopka.Studio.exe" 'fixture' -Encoding ascii }
        elseif ($Installed) { Set-Content "$target/studio.install" $Installed -Encoding ascii }
        $log = "$target/setup.log"
        $process = Start-Process -FilePath "$work/guard.exe" -WindowStyle Hidden -Wait -PassThru -ArgumentList @(
            '/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',"/LANG=$Language","/DIR=""$target""","/LOG=""$log""")
        $exitCode = if ($Blocked) { 7 } else { 0 }
        $payload = if ($Blocked) { 'original' } else { 'updated' }
        if ($process.ExitCode -ne $exitCode -or (Get-Content "$target/payload.txt" -Raw) -ne $payload) {
            Get-Content $log -Tail 10
            throw "Unexpected install result for '$Installed', exit $($process.ExitCode)"
        }
        if ($Blocked -and $Installed -notin @('invalid','missing')) {
            $message = if ($Language -eq 'ru') { 'Уже установлена Skopka Studio' } else { 'is already installed' }
            if (!(Select-String -Path $log -SimpleMatch $message)) { throw "Missing $Language warning" }
        }
        Write-Output "PASS installed='$Installed' blocked=$Blocked lang=$Language"
    }
    Build-GuardFixture '0.1.0-beta.9'
    Test-GuardInstall '' $false
    Test-GuardInstall '0.1.0-beta.8' $false
    Test-GuardInstall '0.1.0-beta.9' $false
    Test-GuardInstall '0.1.0-beta.10' $true
    Test-GuardInstall '0.1.0' $true 'ru'
    Test-GuardInstall '0.2.0-beta.1' $true
    Test-GuardInstall 'invalid' $true
    Test-GuardInstall 'missing' $true
    Build-GuardFixture '0.1.0'
    Test-GuardInstall '0.1.0-beta.10' $false
    Test-GuardInstall '0.1.0' $false
    Test-GuardInstall '0.1.1-beta.1' $true
}
finally {
    $work = (Resolve-Path -LiteralPath $work).Path
    if ((Split-Path $work -Parent) -eq $base -and
        (Split-Path $work -Leaf) -like 'studio-guard-*') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
