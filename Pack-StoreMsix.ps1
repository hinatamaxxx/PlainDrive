# Builds the Microsoft Store's package of PlainDrive (one MSIX for Partner Center; unsigned: the Store signs what it
# publishes). Nothing is uploaded or sent anywhere: the package is left in artifacts\store for the owner to upload.
#   artifacts\store\PlainDrive-<Version>.0-x64.msix    the package (makeappx pack, with its full checks: no /nv)
#   artifacts\store-assets\                            the Store listing's images (BoxArt, SquareArt, PosterArt)
#   artifacts\store-assets\<locale>\Screenshot-*.png   the screenshots of each listing's language (ja-jp, en-us, zh-cn,
#     zh-tw, ko-kr, es-es, pt-br, fr-fr, de-de, id-id, th-th, vi-vn: 6 screens x light/dark = 12 each, 1920 x 1080), each folder dropped as it is on its listing
# What the package holds (its root is the folder Windows installs under C:\Program Files\WindowsApps):
#   PlainDrive.exe and the whole .NET 10 it runs on (self-contained: the Store has no .NET 10 Desktop Runtime framework
#     package to depend on, so a clean Windows PC starts it at once), built with StoreBuild=true (updated by the Store
#     only: no Velopack, no experimental features) and ReleaseBuild=true; no .pdb files.
#   (nothing else: PlainDrive talks to Google Drive itself, and has no Explorer extension; its own explorer is in PlainDrive.exe)
#   LICENSE.txt, THIRD-PARTY-NOTICES.txt, DOTNET-RUNTIME-THIRD-PARTY-NOTICES.TXT, docs\ (the guide the account page opens, the privacy policy, the site's top page
#     with docs\guides\*.html and llms.txt, so its links work offline; not the web site's sitemap.xml and robots.txt)
#   AppxManifest.xml (src\CryptDrive\StorePackage, with this version), Assets\ and resources.pri (makepri: the images'
#     scales and target sizes)
# -SignThumbprint signs it with a certificate of the user's store (whose subject must be the manifest's Publisher), only
# to install it on this PC for a test; the Store's upload is the unsigned package.
param(
    [string]$Version = ([xml](Get-Content (Join-Path $PSScriptRoot 'src/Directory.Build.props'))).Project.PropertyGroup.Version,
    [string]$Output = (Join-Path $PSScriptRoot 'artifacts/store'),
    [string]$SignThumbprint,
    # Draws the images again (Generate-StoreAssets.ps1) and the screenshots (the tests' StoreScreenshots).
    [switch]$SkipAssets,
    # Allows packing before Partner Center assigns FullLicenseAddOnStoreId (for local sideload testing only; never submit empty ID).
    [switch]$AllowEmptyStoreId
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$appBrand = Get-Content -LiteralPath (Join-Path $root 'src/CryptDrive/AppBrand.cs') -Raw -Encoding UTF8
$msixPkg = Get-Content -LiteralPath (Join-Path $root 'src/CryptDrive/Windows/MsixPackage.cs') -Raw -Encoding UTF8
foreach ($forbiddenStoreId in @('9PDQ866BBNL0', '9MX7KCVV53L5')) {
    if ($appBrand.Contains($forbiddenStoreId) -or $msixPkg.Contains($forbiddenStoreId)) {
        throw "CryptDrive Store ID '$forbiddenStoreId' must NEVER be used in PlainDrive."
    }
}
if (-not $AllowEmptyStoreId) {
    if ($appBrand -match 'StoreProductId\s*=\s*""') {
        throw 'AppBrand.StoreProductId is empty. Set the PlainDrive Partner Center 12-char Store Product ID before packing for Store submission (or pass -AllowEmptyStoreId for local sideload tests only).'
    }
    if ($appBrand -match 'FullLicenseAddOnStoreId\s*=\s*""') {
        throw 'AppBrand.FullLicenseAddOnStoreId is empty. Set the PlainDrive Partner Center 12-char FullLicense Add-on Store ID before packing for Store submission (or pass -AllowEmptyStoreId for local sideload tests only).'
    }
}
$layout = Join-Path $root 'artifacts/store-layout'
$priStaging = Join-Path $root 'artifacts/store-pri'
foreach ($folder in @($layout, $priStaging)) { if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force } }
New-Item -ItemType Directory -Force -Path $layout, $Output | Out-Null

$sdk = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Directory | Where-Object { Test-Path (Join-Path $_.FullName 'x64\makeappx.exe') } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw 'The Windows SDK (makeappx.exe, makepri.exe) was not found under C:\Program Files (x86)\Windows Kits\10\bin.' }
$makeappx = Join-Path $sdk.FullName 'x64\makeappx.exe'
$makepri = Join-Path $sdk.FullName 'x64\makepri.exe'

# 1. The images (the package's and the listing's).
if (-not $SkipAssets) {
    & (Join-Path $root 'Generate-StoreAssets.ps1')
}
$assets = Join-Path $root 'src/CryptDrive/StorePackage/Assets'
if (-not (Get-ChildItem -LiteralPath $assets -Filter 'Square44x44Logo.targetsize-*.png' -ErrorAction SilentlyContinue) -or -not (Get-ChildItem -LiteralPath $assets -Filter 'ExplorerSquare44x44Logo.targetsize-*.png' -ErrorAction SilentlyContinue)) { throw "The package's images are missing: run Generate-StoreAssets.ps1." }

# 2. PlainDrive itself, self-contained, for the Store.
dotnet publish (Join-Path $root 'src/CryptDrive/CryptDrive.csproj') -c Release -r win-x64 `
    -p:SelfContained=true -p:DebugType=none -p:DebugSymbols=false -p:StoreBuild=true -p:ReleaseBuild=true -p:Version=$Version -o $layout
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
$pdbs = @(Get-ChildItem -LiteralPath $layout -Recurse -Filter *.pdb)
if ($pdbs.Count -gt 0) { throw "The package must carry no .pdb files: $($pdbs.FullName -join ', ')" }
if (-not (Test-Path -LiteralPath (Join-Path $layout 'PlainDrive.exe'))) { throw 'PlainDrive.exe is missing from the published files.' }
if (-not (Test-Path -LiteralPath (Join-Path $layout 'hostfxr.dll'))) { throw 'The published PlainDrive is not self-contained (no hostfxr.dll).' }
foreach ($gone in @('rclone', 'shell')) { if (Test-Path -LiteralPath (Join-Path $layout $gone)) { throw "The package must not carry $gone\ any more." } }
# The Store updates the package: StoreBuild=true leaves Velopack out altogether (CryptDrive.csproj), and none may come in.
$velopack = @(Get-ChildItem -LiteralPath $layout -Recurse -File -Filter 'Velopack*.dll')
if ($velopack.Count -gt 0) { throw "The Store's package must carry no Velopack (the Store updates it): $($velopack.FullName -join ', ')" }
"PlainDrive: self-contained, $((Get-ChildItem -LiteralPath $layout -Recurse -File).Count) files, 0 .pdb, 0 Velopack*.dll"

# 3. The license, the notices and the documents.
Copy-Item -LiteralPath (Join-Path $root 'LICENSE.txt') -Destination $layout
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.txt') -Destination $layout
$depsJsonPath = Join-Path $layout 'PlainDrive.deps.json'
if (-not (Test-Path -LiteralPath $depsJsonPath)) {
    throw 'Could not determine exact Microsoft.NETCore.App.Runtime.win-x64 version from PlainDrive.deps.json.'
}
$deps = Get-Content -LiteralPath $depsJsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
$runtimePrefix = 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/'
$runtimeEntry = $null
if ($deps -and $deps.libraries) {
    $runtimeEntry = @($deps.libraries.PSObject.Properties.Name) |
        Where-Object { $_.StartsWith($runtimePrefix, [System.StringComparison]::OrdinalIgnoreCase) } |
        Select-Object -First 1
}
$runtimeVer = if ($runtimeEntry) { $runtimeEntry.Substring($runtimePrefix.Length).Trim() } else { '' }
if ([string]::IsNullOrWhiteSpace($runtimeVer)) {
    throw 'Could not determine exact Microsoft.NETCore.App.Runtime.win-x64 version from PlainDrive.deps.json.'
}
$globalPackages = $null
$nugetLine = (& dotnet nuget locals global-packages --list 2>$null) |
    Where-Object { $_ -match '^\s*global-packages:\s*(.+)$' } |
    Select-Object -First 1
if ($LASTEXITCODE -eq 0 -and $nugetLine -and $nugetLine -match '^\s*global-packages:\s*(.+)$') {
    $globalPackages = $Matches[1].Trim()
}
if ([string]::IsNullOrWhiteSpace($globalPackages)) {
    $globalPackages = if (-not [string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) {
        $env:NUGET_PACKAGES.Trim()
    } else {
        Join-Path $env:USERPROFILE '.nuget\packages'
    }
}
$runtimeNoticeCandidates = @(
    (Join-Path $globalPackages "microsoft.netcore.app.runtime.win-x64\$runtimeVer\THIRD-PARTY-NOTICES.TXT"),
    "C:\Program Files\dotnet\packs\Microsoft.NETCore.App.Runtime.win-x64\$runtimeVer\THIRD-PARTY-NOTICES.TXT"
)
$dotnetRuntimeNotices = $runtimeNoticeCandidates |
    Where-Object { Test-Path -LiteralPath $_ } |
    Select-Object -First 1
if (-not $dotnetRuntimeNotices) {
    throw "Could not locate THIRD-PARTY-NOTICES.TXT for exact runtime version Microsoft.NETCore.App.Runtime.win-x64/$runtimeVer."
}
Copy-Item -LiteralPath $dotnetRuntimeNotices -Destination (Join-Path $layout 'DOTNET-RUNTIME-THIRD-PARTY-NOTICES.TXT')
New-Item -ItemType Directory -Path (Join-Path $layout 'docs') | Out-Null
# (sitemap.xml and robots.txt are for the web site only: the package does not carry them)
Get-ChildItem -LiteralPath (Join-Path $root 'docs') -File |
    Where-Object { -not $_.Name.StartsWith('.') -and $_.Name -notin @('sitemap.xml', 'robots.txt') } |
    Copy-Item -Destination (Join-Path $layout 'docs')
# The top page's guides (./guides/*.html) if present, so its links work in the installed package too.
$guidesSrc = Join-Path $root 'docs/guides'
if (Test-Path -LiteralPath $guidesSrc) {
    New-Item -ItemType Directory -Path (Join-Path $layout 'docs/guides') | Out-Null
    Get-ChildItem -LiteralPath $guidesSrc -File -Filter '*.html' |
        Copy-Item -Destination (Join-Path $layout 'docs/guides')
}
# Offline assets for docs/*.html and docs/guides/*.html (favicon, Store badges, WebP screenshots).
$docsAssetsDest = Join-Path $layout 'docs/assets'
New-Item -ItemType Directory -Path $docsAssetsDest | Out-Null
$favicon = Join-Path $root 'docs/assets/favicon.svg'
if (Test-Path -LiteralPath $favicon) { Copy-Item -LiteralPath $favicon -Destination $docsAssetsDest }
foreach ($assetSub in @('badges', 'screenshots', 'showcase')) {
    $srcSub = Join-Path $root "docs/assets/$assetSub"
    if (Test-Path -LiteralPath $srcSub) { Copy-Item -LiteralPath $srcSub -Destination (Join-Path $docsAssetsDest $assetSub) -Recurse }
}

# 4. The manifest with this version, the images and their index (resources.pri, made from the images alone).
$manifest = [xml](Get-Content -LiteralPath (Join-Path $root 'src/CryptDrive/StorePackage/AppxManifest.xml') -Raw -Encoding UTF8)
$manifest.Package.Identity.Version = "$Version.0"
$manifestPath = Join-Path $layout 'AppxManifest.xml'
$manifest.Save($manifestPath)
Copy-Item -LiteralPath $assets -Destination (Join-Path $layout 'Assets') -Recurse
New-Item -ItemType Directory -Path $priStaging | Out-Null
Copy-Item -LiteralPath $assets -Destination (Join-Path $priStaging 'Assets') -Recurse
Copy-Item -LiteralPath $manifestPath -Destination $priStaging
$priConfig = Join-Path $root 'artifacts/store-priconfig.xml'
& $makepri createconfig /cf $priConfig /dq 'ja-JP_en-US_zh-Hans_zh-Hant_ko-KR_es-ES_pt-BR_fr-FR_de-DE_id-ID_th-TH_vi-VN' /pv 10.0.0 /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makepri createconfig failed with exit code $LASTEXITCODE." }
# One package for every PC: all the scales and languages in the one resources.pri (the default configuration would split
# them into resource packs, which only a bundle carries, leaving this package with the 100 % images alone).
$config = [xml](Get-Content -LiteralPath $priConfig -Raw)
foreach ($packaging in @($config.SelectNodes('//packaging'))) { [void]$packaging.ParentNode.RemoveChild($packaging) }
$config.Save($priConfig)
& $makepri new /pr $priStaging /cf $priConfig /mn (Join-Path $priStaging 'AppxManifest.xml') /of (Join-Path $layout 'resources.pri') /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makepri new failed with exit code $LASTEXITCODE." }
Remove-Item -LiteralPath $priStaging, $priConfig -Recurse -Force
$priFiles = @(Get-ChildItem -LiteralPath $layout -Filter *.pri)
if ($priFiles.Count -ne 1) { throw "Expected one resources.pri, found: $($priFiles.Name -join ', ')" }

# 5. The package, with makeappx's full checks of the manifest and the files it names.
$msix = Join-Path $Output "PlainDrive-$Version.0-x64.msix"
if (Test-Path -LiteralPath $msix) { Remove-Item -LiteralPath $msix -Force }
$packLog = & $makeappx pack /d $layout /p $msix /o 2>&1
if ($LASTEXITCODE -ne 0) { $packLog | Out-Host; throw "makeappx pack failed with exit code $LASTEXITCODE." }
($packLog | Select-String -Pattern 'succeeded|warning' -SimpleMatch:$false) | Out-Host

if ($SignThumbprint) {
    $signtool = Join-Path $sdk.FullName 'x64\signtool.exe'
    & $signtool sign /fd SHA256 /sha1 $SignThumbprint $msix | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed with exit code $LASTEXITCODE (the certificate's subject must be $($manifest.Package.Identity.Publisher))." }
    "Signed with $SignThumbprint (for a test on this PC only; upload the unsigned package to Partner Center)."
}
$size = [Math]::Round((Get-Item -LiteralPath $msix).Length / 1MB, 1)
"Store package: $msix ($size MB)"
"Store listing images: $(Join-Path $root 'artifacts\store-assets')"
