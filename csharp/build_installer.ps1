# Build a self-contained publish and a Velopack installer (per-user, x64).
# Usage: powershell -ExecutionPolicy Bypass -File build_installer.ps1 [-Version 1.0.0-preview.3] [-NoDelta] [-Baseline <prev-full.nupkg>]
# Delta 更新：默认先拉取上一版完整包，vpk pack 会据此生成 <版本>-delta.nupkg；
# 同版本重建或离线构建请加 -NoDelta（只出完整包）。
# 网络受限时可传 -Baseline 指定本地上一版完整包（如安装目录 packages 下的缓存包），跳过下载。
param(
    [string]$Version = "",
    [switch]$NoDelta,
    [string]$Baseline = "",
    [string]$RepoUrl = "https://github.com/Origin-XiChen/campus-net-auth"
)

$ErrorActionPreference = "Stop"
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnetRoot = Join-Path $env:USERPROFILE ".dotnet"
$env:PATH = "$dotnetRoot;$dotnetRoot\tools;$env:PATH"
$env:DOTNET_ROOT = $dotnetRoot

$projVersion = (Select-String -Path (Join-Path $here "src\CampusNetAuth.App\CampusNetAuth.App.csproj") `
    -Pattern '<Version>([0-9A-Za-z.+-]+)</Version>').Matches[0].Groups[1].Value
if (-not $Version) { $Version = $projVersion }
Write-Host "Packaging CampusNetAuth $Version (project default: $projVersion)"

$publish = Join-Path $here "dist\publish"
$releases = Join-Path $here "dist\releases"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
if (Test-Path $releases) { Remove-Item -Recurse -Force $releases }
New-Item -ItemType Directory -Path $releases | Out-Null

# vpk pack 只有在输出目录里能看到上一版完整包时才会生成 delta。
# 本地构建通常已发布过上一版，直接拉取即可；拉取失败时降级为只出完整包。
if (-not $NoDelta) {
    if ($Baseline) {
        if (-not (Test-Path $Baseline)) { throw "Baseline package not found: $Baseline" }
        $baseItem = Get-Item $Baseline
        if ($baseItem.Name -match '-(\d[0-9A-Za-z.\-]*)-full\.nupkg$') {
            $prevVersion = $matches[1]
            if ($prevVersion -eq $Version) {
                Write-Warning "Baseline is the same version ($Version); skipping delta baseline."
            } else {
                Copy-Item $baseItem.FullName (Join-Path $releases $baseItem.Name) -Force
                Write-Host "Delta baseline (local): $($baseItem.Name)"
            }
        } else {
            throw "Baseline file name must look like <id>-<version>-full.nupkg: $($baseItem.Name)"
        }
    } else {
        $vpk = Join-Path $dotnetRoot "tools\vpk.exe"
        $tokenArgs = @()
        if ($env:GH_TOKEN) { $tokenArgs = @("--token", $env:GH_TOKEN) }
        elseif ($env:GITHUB_TOKEN) { $tokenArgs = @("--token", $env:GITHUB_TOKEN) }
        Write-Host "Fetching previous release for delta generation..."
        & $vpk download github -o $releases --repoUrl $RepoUrl @tokenArgs
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Previous release download failed; building full package only."
        } else {
            # vpk download 只拉上一个完整包，不写清单；从文件名判断基线版本。
            $baseline = Get-ChildItem $releases -Filter "*-full.nupkg" -ErrorAction SilentlyContinue |
                Select-Object -First 1
            if ($baseline) {
                $prevVersion = $null
                if ($baseline.Name -match '-(\d[0-9A-Za-z.\-]*)-full\.nupkg$') { $prevVersion = $matches[1] }
                if ($prevVersion) { Write-Host "Delta baseline: v$prevVersion" }
                if ($prevVersion -and $prevVersion -eq $Version) {
                    Write-Warning "Latest release is the same version ($Version); skipping delta baseline."
                    Remove-Item $baseline.FullName -Force
                }
            }
        }
    }
}

& (Join-Path $dotnetRoot "dotnet.exe") publish (Join-Path $here "src\CampusNetAuth.App") `
    -c Release -r win-x64 --self-contained true `
    -p:Version=$Version `
    -o $publish

& (Join-Path $dotnetRoot "tools\vpk.exe") pack `
    --packId CampusNetAuth --packVersion $Version --packTitle CampusNetAuth `
    --packAuthors "Origin-XiChen" --mainExe CampusNetAuth.exe `
    --packDir $publish --runtime win-x64 --instLocation PerUser `
    --icon (Join-Path $here "assets\app.ico") `
    --splashImage (Join-Path $here "assets\splash.png") `
    --splashProgressColor "#007AFF" `
    --outputDir $releases

$delta = Get-ChildItem $releases -Filter "*-delta.nupkg" -ErrorAction SilentlyContinue
if ($delta) {
    Write-Host ("Delta package: {0} ({1:N1} MB)" -f $delta[0].Name, ($delta[0].Length / 1MB))
} else {
    Write-Warning "No delta package generated (first release or baseline missing)."
}

# GitHub Release 每个 tag 只应包含本版本的 full + delta（旧包仅用于生成本次 delta）。
# vpk pack 会把输出目录里的旧版本也写进 releases.win.json / RELEASES，上传前裁剪，
# 与 vpk upload github 的产物保持一致。
$manifest = Join-Path $releases "releases.win.json"
if (Test-Path $manifest) {
    $feed = Get-Content $manifest -Raw | ConvertFrom-Json
    $current = @($feed.Assets | Where-Object { $_.Version -eq $Version })
    if ($current.Count -eq 0) {
        throw "releases.win.json has no assets for v$Version; aborting before upload."
    }
    $feed.Assets = $current
    $json = $feed | ConvertTo-Json -Depth 10 -Compress
    [System.IO.File]::WriteAllText($manifest, $json, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host ("Release feed: {0} asset(s) for v{1}" -f $current.Count, $Version)
}
$legacy = Join-Path $releases "RELEASES"
if (Test-Path $legacy) {
    $lines = @(Get-Content $legacy | Where-Object {
        $_ -match ('-' + [regex]::Escape($Version) + '-full\.nupkg')
    })
    if ($lines.Count -eq 0) {
        throw "RELEASES has no entry for v$Version; aborting before upload."
    }
    [System.IO.File]::WriteAllLines($legacy, $lines, (New-Object System.Text.UTF8Encoding($false)))
}

Write-Host "Done. Installer: $releases\CampusNetAuth-win-Setup.exe"

# 自绘安装引导器：内嵌 Velopack Setup，输出单文件（安装按钮 / 路径 / 选项）
$setup = Join-Path $releases "CampusNetAuth-win-Setup.exe"
$boot = Join-Path $here "dist\installer"
if (Test-Path $boot) { Remove-Item -Recurse -Force $boot }
& (Join-Path $dotnetRoot "dotnet.exe") publish (Join-Path $here "src\CampusNetAuth.Setup") `
    -c Release -r win-x64 --self-contained true `
    -p:Version=$Version `
    -p:SetupPayload=$setup `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None -p:DebugSymbols=false `
    -o $boot
Get-ChildItem -LiteralPath $boot -File |
    Where-Object { $_.Name -ne 'CampusNetAuth-Installer.exe' } |
    Remove-Item -Force
Copy-Item (Join-Path $boot "CampusNetAuth-Installer.exe") `
    (Join-Path $releases "CampusNetAuth-Installer.exe") -Force
Write-Host ("Installer UI: {0} ({1:N1} MB)" -f (Join-Path $releases "CampusNetAuth-Installer.exe"),
    ((Get-Item (Join-Path $releases "CampusNetAuth-Installer.exe")).Length / 1MB))
