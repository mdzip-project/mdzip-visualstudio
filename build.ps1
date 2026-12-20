# Builds the web view bundle, then the .vsix, with Visual Studio's own MSBuild.
# Output: src/MDZip.VisualStudio/bin/Release/net48/MDZip.VisualStudio.vsix
# Native tools are checked by exit code: Windows PowerShell 5.1 treats any
# stderr output from them as an error under ErrorActionPreference=Stop.
# The Marketplace refuses a longer description, and only when publishing.
$description = ([xml](Get-Content "$PSScriptRoot/src/MDZip.VisualStudio/source.extension.vsixmanifest" -Encoding UTF8)).PackageManifest.Metadata.Description.InnerText
if (-not $description -or $description.Length -ge 280) { throw "The description in source.extension.vsixmanifest must be 1 to 279 characters; it's $($description.Length)." }

Push-Location "$PSScriptRoot/webview"
try {
    if (-not (Test-Path node_modules)) {
        npm install --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw "npm install failed ($LASTEXITCODE)" }
    }
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "Web view build failed ($LASTEXITCODE)" }
} finally { Pop-Location }

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -prerelease -products * -find "MSBuild\**\Bin\MSBuild.exe" | Select-Object -First 1
# -latest skips an installation Visual Studio Installer marks incomplete (an
# update waiting to finish, for example): look in any installation's folder.
if (-not $msbuild) {
    $vsPath = & $vswhere -all -prerelease -products * -property installationPath | Select-Object -Last 1
    if ($vsPath -and (Test-Path "$vsPath\MSBuild\Current\Bin\MSBuild.exe")) { $msbuild = "$vsPath\MSBuild\Current\Bin\MSBuild.exe" }
}
if (-not $msbuild) { throw 'MSBuild not found: install Visual Studio 2022 or later.' }
# The VSSDK targets keep a copy of the manifest in obj/ and don't refresh it when
# only the version changes, so the .vsix kept saying 0.1.0. Remove it first.
Remove-Item "$PSScriptRoot/src/MDZip.VisualStudio/obj/*/*/extension.vsixmanifest" -ErrorAction SilentlyContinue
& $msbuild "$PSScriptRoot/src/MDZip.VisualStudio/MDZip.VisualStudio.csproj" /restore /p:Configuration=Release /v:minimal /nologo
if ($LASTEXITCODE -ne 0) { throw "MSBuild failed ($LASTEXITCODE)" }
Get-Item "$PSScriptRoot/src/MDZip.VisualStudio/bin/Release/net48/MDZip.VisualStudio.vsix"
