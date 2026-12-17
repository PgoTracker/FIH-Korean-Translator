param([Parameter(Mandatory)][string]$GameDir,[Parameter(Mandatory)][string]$OriginalDll,[Parameter(Mandatory)][string]$OutputDll,[string]$Dotnet='dotnet')
$ErrorActionPreference='Stop'
if ((Split-Path $OriginalDll -Leaf) -cne 'KoreanTranslator.dll') { throw 'Expected KoreanTranslator.dll' }
$be=(Resolve-Path (Join-Path $GameDir BepInEx)).Path
$build=Join-Path ([IO.Path]::GetTempPath()) ("fih-adapter-"+[guid]::NewGuid())
& $Dotnet build "$PSScriptRoot/ReleasePatch/ReleasePatch.csproj" "-p:BepInExDir=$be" "-p:BaseIntermediateOutputPath=$build/obj/" -o "$build/out"
if ($LASTEXITCODE) {throw "Build failed"}
& $Dotnet "$build/out/ReleasePatch.dll" $OriginalDll $be $OutputDll
if ($LASTEXITCODE) {throw "Check the original DLL version and output path"}
