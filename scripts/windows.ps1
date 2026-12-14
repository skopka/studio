param([ValidateSet("x64","arm64")] [string]$Arch="x64",
    [string]$Compiler="ISCC.exe",
    [switch]$Unsigned)
$ErrorActionPreference="Stop"
$root=Split-Path $PSScriptRoot
$version=(Get-Content "$PSScriptRoot/package-version.txt" -Raw).Trim()
$rid="win-$Arch"
$dist="$root/bin/dist/$version"
if ($Unsigned) { $dist="$dist/unsigned" }
$work="$root/bin/package-$rid-$([guid]::NewGuid().ToString('N'))"
$app="$work/Skopka Studio"
$stage="$work/output"
New-Item -ItemType Directory -Force $dist,$app,$stage | Out-Null
if ($Arch -eq "x64") {
    $cpu="amd64"
    $sops="5e777b1854ab2a6271d8f66375970e1fe3eea838251c309de151d16a2bdf13a2"
    $age="127128b0b996b289f83515cf623665c720260cbfbb3546fbf5954e5f50b7b45f"
} else {
    $cpu="arm64"
    $sops="bfc95ce0426e78a9dd13a8ef32db61b0587f45660530cb00adcdd374ba84fd9e"
    $age="30ba340886f9841ba92b6b53c486356ba80d6f8646894e7397cce73d7b5d22a3"
}
function Get-VerifiedTool($uri,$destination,$hash) {
    curl.exe --proto '=https' --proto-redir '=https' -fsSL --retry 3 $uri -o $destination
    if ($LASTEXITCODE -or (Get-FileHash $destination).Hash -ne $hash) { throw "Invalid download: $destination" }
}
dotnet publish "$root/Skopka.Studio.csproj" -c Release -r $rid --self-contained true --artifacts-path "$work/build" -o $app "-p:Version=$version" -p:DebugType=None -p:NuGetAudit=false --source https://api.nuget.org/v3/index.json
if ($LASTEXITCODE) {throw "Publish failed"}
Get-VerifiedTool "https://github.com/getsops/sops/releases/download/v3.12.2/sops-v3.12.2.$cpu.exe" "$app/sops.exe" $sops
Get-VerifiedTool "https://github.com/FiloSottile/age/releases/download/v1.4.0/age-v1.4.0-windows-$cpu.zip" "$work/age.zip" $age
Expand-Archive "$work/age.zip" $work
foreach($file in 'age.exe','age-keygen.exe','age-plugin-batchpass.exe'){Copy-Item "$work/age/$file" $app}
Copy-Item "$work/age/LICENSE" "$app/age-LICENSE.txt"
Copy-Item "$root/docs/distribution.md","$root/LICENSE" $app
Copy-Item "$root/licenses" "$app/licenses" -Recurse
if (!$Unsigned) {
    & "$PSScriptRoot/sign-release.ps1" -Path "$app/Skopka.Studio.exe","$app/Skopka.Studio.dll"
    Copy-Item "$root/security/skopka.cer" $app
}
$zip="$stage/Skopka-Studio-$rid-Portable.zip"
[System.IO.Compression.ZipFile]::CreateFromDirectory($app,"$work/package.zip",[System.IO.Compression.CompressionLevel]::Fastest,$true)
Move-Item "$work/package.zip" $zip -Force
& $Compiler /Qp "/DProductVersion=$version" "/DArchitecture=$Arch" "/DPayload=$app" "/DDist=$stage" "$PSScriptRoot/studio.iss"
if ($LASTEXITCODE) { throw "Installer build failed" }
$setup="$stage/Skopka-Studio-$rid-Setup.exe"
if (!$Unsigned) { & "$PSScriptRoot/sign-release.ps1" -Path $setup }
foreach ($file in $zip,$setup){
    (Get-FileHash $file).Hash.ToLowerInvariant()+"  "+(Split-Path -Leaf $file) | Set-Content "$file.sha256" -Encoding ascii
}
# Publish only after both packages and signatures have been validated.
Get-ChildItem -LiteralPath $stage -File | Move-Item -Destination $dist -Force
