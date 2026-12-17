#requires -Version 7.0
param([Parameter(Mandatory=$true)][string]$Destination,[Parameter(Mandatory=$true)][string]$MapDependencyRoot)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$destination=[IO.Path]::GetFullPath($Destination)
if(Test-Path -LiteralPath $destination){throw 'Destination already exists; do not overwrite user packages/data.'}
$appRelative='依赖/App'
$app=Join-Path $destination $appRelative
$launcherName='UTSL-Manager.exe'
$runtimeSources=[ordered]@{}
$terraria='1.4.6.2'
foreach ($component in 'UnifierTSL','OTAPI.UnifiedServerProcess','MapStudio') {
    $modulePath="external/$component"
    $commit=git -C $root rev-parse "HEAD:$modulePath"
    $checkedOut=git -C (Join-Path $root $modulePath) rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[a-f0-9]{40}$' -or $commit -ne $checkedOut) {
        throw "Initialize the pinned $component submodule before packaging."
    }
    if ($component -eq 'MapStudio') {
        $mapCommit=$commit
        continue
    }
    $runtimeSources[$component]=[ordered]@{repository="https://github.com/Pigeon-X/$component";commit=$commit;terraria=$terraria}
}
$launcher=Join-Path $destination $launcherName
$map=Join-Path $root 'external/MapStudio'
$lock=Get-Content (Join-Path $map 'dependency-manifest.json') -Raw|ConvertFrom-Json
$catalog=Get-Content (Join-Path $map "assets/seeds/engine-$terraria.json") -Raw|ConvertFrom-Json
$otapi=@($lock.engine | Where-Object path -eq 'engine/OTAPI.dll')
if ($lock.engine.Count -ne 3 -or $lock.engineSource -notmatch 'OTAPI\.Upcoming 3\.3\.18\b' -or
    $otapi[0].sha256 -ne 'D878CE0A0808E623D8786E454326C19E44563D8990BC818ADB0E60D92C932E92' -or
    ($lock.engine | Where-Object path -eq 'engine/OTAPI.Runtime.dll').sha256 -ne 'E6FFBD75466C506D753766D76147DA2A46CBE046FE41401E6296F4DDD9325FA8') {
    throw 'MapStudio requires official OTAPI.Upcoming 3.3.18.'
}
if ($otapi.Count -ne 1 -or $catalog.engineVersion -ne $terraria -or
    $catalog.engineSha256 -notmatch '^[a-f0-9]{64}$' -or $catalog.engineSha256 -ne $otapi[0].sha256) {
    throw "MapStudio seed catalog and OTAPI dependency lock must match Terraria $terraria."
}
$mapEngine=[ordered]@{repository='https://github.com/CNS-Team/UTSL-MapStudio';terraria=$terraria;package="OTAPI.Upcoming";version="3.3.18";otapiSha256=$catalog.engineSha256}
& (Join-Path $map 'scripts/Import-Dependencies.ps1') -EngineSource (Join-Path $MapDependencyRoot 'engine') -TEditSource (Join-Path $MapDependencyRoot 'lib/TEdit')|Format-List
& (Join-Path $PSScriptRoot 'Build.ps1')
& dotnet build (Join-Path $map 'src/Generator/Generator.csproj') -c Release -o (Join-Path $root 'out/map-app') --nologo
if($LASTEXITCODE -ne 0){throw 'Map generator build failed'}
& dotnet build (Join-Path $map 'src/NativeWorker/NativeWorker.csproj') -c Release -o (Join-Path $root 'out/map-worker') --nologo -p:RestoreLockedMode=true
if($LASTEXITCODE -ne 0){throw 'Map worker build failed'}
New-Item -ItemType Directory -Path $destination|Out-Null
foreach($folder in @('依赖/Core/Engines','Plugins','服务器配置/地图','备份','依赖/ManagerData','依赖/Sandboxes')){New-Item -ItemType Directory -Path (Join-Path $destination $folder) -Force|Out-Null}
[IO.File]::WriteAllText((Join-Path $destination '依赖/layout-v3.json'),'{"schema":3}')
foreach($folder in @('manager','host','mapstudio/app','mapstudio/worker','mapstudio/engine','mapstudio/lib/TEdit','licenses')){New-Item -ItemType Directory -Path (Join-Path $app $folder) -Force|Out-Null}
# Copy only Windows x64 assets. Keep RID-neutral "win" managed libraries used by the map worker.
foreach ($pair in @(@('out/manager','manager'),@('out/host','host'),@('out/map-app','mapstudio/app'),@('out/map-worker','mapstudio/worker'))) {
    $source = Join-Path $root $pair[0]
    $target = Join-Path $app $pair[1]
    foreach ($file in Get-ChildItem -LiteralPath $source -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($source, $file.FullName).Replace('\','/')
        if ($relative -match '^runtimes/([^/]+)/' -and $Matches[1] -notin 'win','win-x64') { continue }
        if ($relative -match '^runtimes/[^/]+/native/.*\.pdb$') { continue }
        $outputFile = Join-Path $target $relative
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($outputFile)) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $outputFile
    }
}
foreach ($name in 'av_libglesv2.dll','libHarfBuzzSharp.dll','libSkiaSharp.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $app "manager/runtimes/win-x64/native/$name") -PathType Leaf)) {
        throw "Missing required Windows x64 graphics dependency: $name"
    }
}
foreach($file in @($lock.engine)+@($lock.tedit)){$source=Join-Path $map $file.path;$target=Join-Path $app ('mapstudio/'+$file.path);Copy-Item -LiteralPath $source -Destination $target;if((Get-FileHash -LiteralPath $target).Hash -ne $file.sha256){throw 'Packaged dependency hash mismatch'}}
Copy-Item -LiteralPath (Join-Path $map 'LICENSE') -Destination (Join-Path $app 'licenses/MapStudio-GPL-3.0.txt')
Copy-Item -LiteralPath (Join-Path $map 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $app 'licenses/MapStudio-THIRD-PARTY-NOTICES.md')
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $app 'licenses/Manager-GPL-3.0.txt')
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $app 'licenses/THIRD-PARTY-NOTICES.md')
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination (Join-Path $destination 'README.md')
$dotnet=Split-Path (Get-Command dotnet).Source
$sdk=(& dotnet --list-sdks|Select-String '^10\.'|Select-Object -Last 1).ToString().Split(' ')[0]
Add-Type -Path (Join-Path $dotnet "sdk/$sdk/Microsoft.NET.HostModel.dll")
$pack=Get-ChildItem (Join-Path $dotnet 'packs/Microsoft.NETCore.App.Host.win-x64') -Directory|Where-Object Name -like '10.*'|Sort-Object {[version]$_.Name}|Select-Object -Last 1
$managerRelative="$appRelative/manager/UTSL-Manager.dll"
$managerAssembly=Join-Path $destination $managerRelative
$searchOptions=[Microsoft.NET.HostModel.AppHost.HostWriter+DotNetSearchOptions]::new()
$searchOptions.Location='AppRelative, EnvironmentVariable, Global'
$searchOptions.AppRelativeDotNet='依赖/Runtime'
# Copy the manager assembly's Win32 resources, including its ApplicationIcon, to the root apphost.
[Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost((Join-Path $pack.FullName 'runtimes/win-x64/native/apphost.exe'),$launcher,$managerRelative,$true,$managerAssembly,$false,$false,$searchOptions)
$searchOptions.AppRelativeDotNet='../../Runtime'
$hostAssembly=Join-Path $app 'host/UTSL-Manager.Host.dll'
$hostLauncher=Join-Path $app 'host/UTSL-Manager.Host.exe'
[Microsoft.NET.HostModel.AppHost.HostWriter]::CreateAppHost((Join-Path $pack.FullName 'runtimes/win-x64/native/apphost.exe'),$hostLauncher,'UTSL-Manager.Host.dll',$true,$hostAssembly,$false,$false,$searchOptions)
$forbidden = @(Get-ChildItem -LiteralPath $app -Recurse -File | Where-Object {
    $_.Extension -in '.bat','.cmd','.ps1','.psm1','.psd1','.vbs','.vbe','.wsf','.hta','.js','.cjs','.mjs','.sh','.py' -or
    $_.Name -match '^(Manager\.(Tests|RuntimeTests|StartupTests|ConsoleProbe|RuntimeFixture)|UTSL-Manager\.(Terminal\.MemoryTests|ConsoleDecision\.Bench))\.'
})
if($forbidden.Count){throw ('Runtime package must contain product code only, no scripts/test tools: '+($forbidden.Name -join ', '))}
$facts=@(Get-ChildItem -LiteralPath $app -Recurse -File|ForEach-Object{[ordered]@{path=[IO.Path]::GetRelativePath($destination,$_.FullName);bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName).Hash}})+@([ordered]@{path=$launcherName;bytes=(Get-Item -LiteralPath $launcher).Length;sha256=(Get-FileHash -LiteralPath $launcher).Hash})
[ordered]@{at=(Get-Date -Format o);version='0.3.3';platform='win-x64';source=(git -C $root rev-parse HEAD 2>$null);runtimeSources=$runtimeSources;mapSource=$mapCommit;mapEngine=$mapEngine;scope='local package; no servers imported or started';files=@($facts)}|ConvertTo-Json -Depth 6|Set-Content (Join-Path $app 'package-manifest.json') -Encoding utf8
Get-Item -LiteralPath $launcher|Select-Object FullName,Length
