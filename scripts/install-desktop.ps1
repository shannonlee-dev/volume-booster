[CmdletBinding()]
param([switch]$Launch)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$desktop = [Environment]::GetFolderPath('DesktopDirectory')
$local = [Environment]::GetFolderPath('LocalApplicationData')
$install = Join-Path $local 'Programs\VolumeBooster'
$target = Join-Path $install 'VolumeBooster.exe'
$linkPath = Join-Path $desktop 'Volume Booster.lnk'
$shell = New-Object -ComObject WScript.Shell
if (Test-Path $linkPath) {
    $existing = $shell.CreateShortcut($linkPath)
    if ($existing.TargetPath -and $existing.TargetPath -ne $target) {
        throw "Desktop shortcut belongs to another target: $($existing.TargetPath)"
    }
}
$running = @(Get-Process VolumeBooster -ErrorAction SilentlyContinue)
if ($running.Count) {
    throw 'Volume Booster is running. Use its tray menu > Exit, then run this script again. No process was terminated.'
}
$publish = Join-Path $root 'publish'
& dotnet publish (Join-Path $root 'src\VolumeBooster\VolumeBooster.csproj') -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o $publish
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
New-Item -ItemType Directory -Force $install | Out-Null
# The optional ConsoleHost is published separately under publish/console.
foreach ($relative in @('VolumeBooster.exe', 'LICENSE', 'THIRD_PARTY_NOTICES.md')) {
    $source = Join-Path $publish $relative
    Copy-Item -LiteralPath $source -Destination $install -Force
    if ((Get-FileHash $source).Hash -ne (Get-FileHash (Join-Path $install $relative)).Hash) {
        throw "Installed file hash mismatch: $relative"
    }
}
$sourceIcon = Join-Path $root 'src\VolumeBooster\Assets\volume-booster.ico'
$hash = (Get-FileHash $sourceIcon -Algorithm SHA256).Hash.ToLowerInvariant().Substring(0, 12)
$iconDir = Join-Path $install 'Assets'
New-Item -ItemType Directory -Force $iconDir | Out-Null
$iconPath = Join-Path $iconDir "volume-booster-$hash.ico"
Copy-Item $sourceIcon $iconPath -Force
if ((Get-FileHash $sourceIcon).Hash -ne (Get-FileHash $iconPath).Hash) { throw 'Icon hash mismatch.' }
Add-Type -AssemblyName System.Drawing
$ico = [Drawing.Icon]::new($iconPath)
$ico.Dispose()
$link = $shell.CreateShortcut($linkPath)
$link.TargetPath = $target
$link.Arguments = ''
$link.WorkingDirectory = $install
$link.Description = 'Volume Booster - per-app audio amplification'
$link.IconLocation = "$iconPath,0"
$link.Save()
$saved = $shell.CreateShortcut($linkPath)
if ($saved.TargetPath -ne $target -or $saved.Arguments -ne '' -or $saved.WorkingDirectory -ne $install -or $saved.IconLocation -ne "$iconPath,0") {
    throw 'Saved shortcut verification failed.'
}
if (!(Test-Path $saved.TargetPath) -or !(Test-Path $iconPath)) { throw 'Shortcut references a missing file.' }
if ($Launch) {
    Start-Process $linkPath
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        Start-Sleep -Milliseconds 300
        $app = Get-Process VolumeBooster -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target -and $_.MainWindowHandle -ne 0 }
    } until ($app -or [DateTime]::UtcNow -gt $deadline)
    if (!$app) { throw 'Desktop shortcut launched, but the app window was not detected.' }
}
[pscustomobject]@{ InstalledApp=$target; Shortcut=$linkPath; Icon=$iconPath; LaunchVerified=[bool]$Launch }
