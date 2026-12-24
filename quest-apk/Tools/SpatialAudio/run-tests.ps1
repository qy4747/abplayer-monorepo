# Runs the JVM test suite for the screen-anchored audio renderer (no Android SDK needed).
# Usage:  powershell -File Tools/SpatialAudio/run-tests.ps1 [-WithPoseVectors]
param(
    [string]$Jdk,
    [switch]$WithPoseVectors
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (!$Jdk) {
    $editor = if ($env:UNITY_EDITOR) { Split-Path -Parent $env:UNITY_EDITOR } else {
        $version = ((Get-Content -LiteralPath "$root/ProjectSettings/ProjectVersion.txt" -First 1) -split '\s+')[-1]
        Join-Path $root "../../.toolchain/Unity/$version/Editor"
    }
    $Jdk = Join-Path $editor 'Data/PlaybackEngines/AndroidPlayer/OpenJDK'
}
$tempRoot = if ($env:ABPLAYER_VERIFY_SCRATCH) { $env:ABPLAYER_VERIFY_SCRATCH } else { [IO.Path]::GetTempPath() }
$tempRoot = [IO.Path]::GetFullPath($tempRoot)
$out = Join-Path $tempRoot ('abplayer-spatial-tests-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $out -ErrorAction Stop | Out-Null
try {

& (Join-Path $Jdk 'bin\javac.exe') -Xlint:all -encoding UTF-8 -d $out `
    (Join-Path $root 'Assets\Plugins\Android\SpatialDsp.java') `
    (Join-Path $PSScriptRoot 'SpatialDspTest.java') `
    (Join-Path $root 'Assets\Plugins\Android\FilmDynamics.java') `
    (Join-Path $PSScriptRoot 'FilmDynamicsTest.java') `
    (Join-Path $root 'Assets\Plugins\Android\MusicSpectrumTap.java') `
    (Join-Path $PSScriptRoot 'MusicSpectrumTapTest.java') `
    (Join-Path $root 'Assets\Plugins\Android\MusicScoreAnalyzer.java') `
    (Join-Path $PSScriptRoot 'MusicScoreAnalyzerTest.java')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $Jdk 'bin\java.exe') -cp $out com.abplayer.xr.FilmDynamicsTest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $Jdk 'bin\java.exe') -cp $out com.abplayer.xr.MusicSpectrumTapTest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $Jdk 'bin\java.exe') -cp $out com.abplayer.xr.MusicScoreAnalyzerTest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$vectors = ''
if ($WithPoseVectors) {
    $gen = Join-Path $out 'posegen'
    New-Item -ItemType Directory -Force -Path $gen | Out-Null
    Copy-Item (Join-Path $PSScriptRoot 'PoseVectorGen.cs') (Join-Path $gen 'PoseVectorGen.cs') -Force
    $unityMath = Join-Path $root 'Library\ScriptAssemblies\Unity.Mathematics.dll'
    if (-not (Test-Path -LiteralPath $unityMath)) { throw 'Import quest-apk in Unity before generating pose vectors.' }
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>disable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="Unity.Mathematics">
      <HintPath>$unityMath</HintPath>
    </Reference>
  </ItemGroup>
</Project>
"@ | Set-Content (Join-Path $gen 'posegen.csproj') -Encoding UTF8
    $vectors = Join-Path $out 'pose-vectors.txt'
    dotnet run --project $gen -- $vectors
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

& (Join-Path $Jdk 'bin\java.exe') -cp $out com.abplayer.xr.SpatialDspTest $vectors
exit $LASTEXITCODE
} finally {
    $target = (Resolve-Path -LiteralPath $out).Path
    if ([IO.Path]::GetDirectoryName($target) -ne $tempRoot.TrimEnd('\','/')) { throw "Unexpected test directory $target" }
    Add-Type -AssemblyName Microsoft.VisualBasic
    [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($target, 'OnlyErrorDialogs', 'SendToRecycleBin', 'ThrowException')
    Write-Host "Recycled $target"
}
