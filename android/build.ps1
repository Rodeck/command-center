# Builds the desk dashboard launcher (android\build\command-center-dashboard.apk) without Gradle.
# Needs the Android SDK (build-tools + platform) and a JDK. Install with:
#   adb -s <phone> install -r android\build\command-center-dashboard.apk
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { Join-Path $env:LOCALAPPDATA 'Android\Sdk' }
$bt = Get-ChildItem (Join-Path $sdk 'build-tools') | Sort-Object { [version]$_.Name } | Select-Object -Last 1
$platform = Get-ChildItem (Join-Path $sdk 'platforms') | Sort-Object { [int]($_.Name -replace '\D', '') } | Select-Object -Last 1
$androidJar = Join-Path $platform.FullName 'android.jar'
$out = Join-Path $here 'build'

function Invoke-Tool([string]$exe, [string[]]$arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$([IO.Path]::GetFileName($exe)) failed ($LASTEXITCODE)." }
}

# Keep the signing key between builds: Android refuses an update signed with another key.
$keystore = Join-Path $out 'debug.keystore'
Get-ChildItem $out -Exclude 'debug.keystore' -ErrorAction SilentlyContinue | Remove-Item -Recurse -Force
New-Item -ItemType Directory -Force $out, "$out\classes", "$out\dex" | Out-Null

Invoke-Tool "$($bt.FullName)\aapt2.exe" @('compile', '--dir', "$here\res", '-o', "$out\res.zip")
Invoke-Tool "$($bt.FullName)\aapt2.exe" @('link', '-o', "$out\unsigned.apk", '-I', $androidJar,
    '--manifest', "$here\AndroidManifest.xml", "$out\res.zip", '--java', "$out\gen",
    '--min-sdk-version', '26', '--target-sdk-version', '35', '--version-code', '1', '--version-name', '1.0')

$sources = @(Get-ChildItem "$here\src", "$out\gen" -Recurse -Filter *.java | ForEach-Object FullName)
Invoke-Tool 'javac' (@('--release', '11', '-classpath', $androidJar, '-d', "$out\classes", '-nowarn') + $sources)

$classes = @(Get-ChildItem "$out\classes" -Recurse -Filter *.class | ForEach-Object FullName)
Invoke-Tool "$($bt.FullName)\d8.bat" (@('--release', '--min-api', '26', '--lib', $androidJar, '--output', "$out\dex") + $classes)

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open("$out\unsigned.apk", 'Update')
try { [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, "$out\dex\classes.dex", 'classes.dex') | Out-Null }
finally { $zip.Dispose() }

Invoke-Tool "$($bt.FullName)\zipalign.exe" @('-f', '4', "$out\unsigned.apk", "$out\aligned.apk")

if (-not (Test-Path $keystore)) {
    Invoke-Tool 'keytool' @('-genkeypair', '-keystore', $keystore, '-storepass', 'android', '-keypass', 'android',
        '-alias', 'dashboard', '-keyalg', 'RSA', '-keysize', '2048', '-validity', '10000', '-dname', 'CN=Command Center')
}
$apk = "$out\command-center-dashboard.apk"
Invoke-Tool "$($bt.FullName)\apksigner.bat" @('sign', '--ks', $keystore, '--ks-pass', 'pass:android',
    '--ks-key-alias', 'dashboard', '--out', $apk, "$out\aligned.apk")
Write-Host "Built $apk"
