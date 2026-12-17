# From the repository root, pass the Windows smoke build with SOPS and age beside it.
# Requires Node, playwright-core, Playwright Chromium and Microsoft Edge.
param([Parameter(Mandatory)][string]$Build)
$ErrorActionPreference = 'Stop'
$directory = (Resolve-Path -LiteralPath $Build).Path
$exe = Join-Path $directory 'Skopka.Smoke.exe'
$hostName = 'ru.skopka.studio.test_' + [guid]::NewGuid().ToString('N')
$manifest = Join-Path $directory ($hostName + '.json')
$config = Get-Content -LiteralPath (Join-Path $directory 'ru.skopka.studio.json') -Raw | ConvertFrom-Json
$config.name = $hostName
$config.path = $exe
$root = [Microsoft.Win32.Registry]::CurrentUser
$created = @()
$oldPath = $env:PATH
$oldHost = $env:STUDIO_TEST_BROWSER_HOST
try {
    [IO.File]::WriteAllText($manifest, ($config | ConvertTo-Json))
    foreach ($browser in 'Google\Chrome', 'Microsoft\Edge') {
        $path = "Software\$browser\NativeMessagingHosts\$hostName"
        if ($root.OpenSubKey($path)) { throw "Test registration exists: $path" }
        $key = $root.CreateSubKey($path)
        try { $key.SetValue('', $manifest); $created += $path }
        finally { $key.Dispose() }
    }
    $env:PATH = "$directory;$oldPath"
    $env:STUDIO_TEST_BROWSER_HOST = $hostName
    & $exe --local-api --browser-session
    if ($LASTEXITCODE) { throw 'Browser session test failed' }
}
finally {
    $env:PATH = $oldPath
    $env:STUDIO_TEST_BROWSER_HOST = $oldHost
    foreach ($path in $created) {
        $key = $root.OpenSubKey($path)
        if ($key) {
            try { $owned = $key.GetValue('') -eq $manifest -and $key.ValueCount -eq 1 -and $key.SubKeyCount -eq 0 }
            finally { $key.Dispose() }
            if ($owned) { $root.DeleteSubKey($path) }
        }
    }
    if (Test-Path -LiteralPath $manifest) { Remove-Item -LiteralPath $manifest }
}
