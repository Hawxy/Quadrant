<#
.SYNOPSIS
Publishes Quadrant for one runtime and packs it as a Velopack release.

.DESCRIPTION
Publishes Quadrant.Client self-contained, with the Windows App SDK runtime and a Host folder of NativeAOT agent and
service builds (see the PublishHost target in Quadrant.Client.csproj). The symbols go to a zip of their own, since
Velopack leaves .pdb files out of its packages. vpk then packs the folder into <Output>\<Runtime>\releases: a Setup.exe,
a portable zip, a full package, and a delta from the previous release when that release's packages are already in the
folder (the release workflow downloads them first). vpk comes from the repository's tool manifest.

.EXAMPLE
./eng/Package.ps1 -Version 0.2.0 -Runtime win-arm64
#>
param(
    [Parameter(Mandatory)]
    [string] $Version,

    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Runtime = 'win-x64',

    [string] $Output = (Join-Path $PSScriptRoot '..\artifacts\package')
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..')
$target = Join-Path $Output $Runtime
$publish = Join-Path $target 'publish'
$symbols = Join-Path $target 'symbols'
$releases = Join-Path $target 'releases'

Remove-Item $publish, $symbols -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $releases | Out-Null

dotnet publish (Join-Path $root 'src\Quadrant.Client') -c Release -r $Runtime -p:Version=$Version -o $publish
if ($LASTEXITCODE) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

Get-ChildItem $publish -Recurse -Filter *.pdb | ForEach-Object {
    $destination = Join-Path $symbols ([IO.Path]::GetRelativePath($publish, $_.FullName))
    New-Item -ItemType Directory -Force (Split-Path $destination) | Out-Null
    Move-Item $_.FullName $destination
}
$symbolsZip = Join-Path $target "Quadrant-$Version-$Runtime-symbols.zip"
Remove-Item $symbolsZip -ErrorAction SilentlyContinue
[IO.Compression.ZipFile]::CreateFromDirectory($symbols, $symbolsZip)

# The pack id names the install folder, %LocalAppData%\QuadrantApp. It is not "Quadrant", whose folder holds the
# client's and the host's data, which Velopack would delete with the app.
dotnet tool restore
if ($LASTEXITCODE) { throw "dotnet tool restore failed with exit code $LASTEXITCODE." }
dotnet vpk pack --packId QuadrantApp --packVersion $Version --packDir $publish --mainExe Quadrant.exe `
    --packTitle Quadrant --packAuthors 'Quadrant contributors' --icon (Join-Path $root 'assets\Quadrant.ico') --runtime $Runtime --channel $Runtime --outputDir $releases
if ($LASTEXITCODE) { throw "vpk pack failed with exit code $LASTEXITCODE." }
