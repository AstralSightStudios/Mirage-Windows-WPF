# 在 x64 Developer PowerShell 内使用本机工具链构建。
param(
    [string]$QemuDirectory = '.build/windows/wpf-stage',
    [string]$Destination = '.build/windows/Mirage-WPF',
    [string]$SwiftBin,
    [string]$Runtime,
    [string]$Sdk = $env:SDKROOT,
    [switch]$SeparateQemu
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Push-Location -LiteralPath $repo
try {
    if (!$SwiftBin) { $SwiftBin = Split-Path (Get-Command swiftc.exe).Source }
    $swiftRoot = Join-Path $env:LOCALAPPDATA 'Programs/Swift'
    if (!$Runtime) {
        $core = Get-Command swiftCore.dll -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($core) { $Runtime = Split-Path $core.Source }
        else {
            $Runtime = Get-ChildItem "$swiftRoot/Runtimes" -Recurse -File -Filter swiftCore.dll |
                Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1 -ExpandProperty DirectoryName
        }
    }
    if (!$Sdk -or !(Test-Path "$Sdk/SDKSettings.json")) {
        $Sdk = Get-ChildItem "$swiftRoot/Platforms" -Recurse -Directory -Filter Windows.sdk |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if (!$Runtime -or !(Test-Path "$Runtime/swiftCore.dll")) { throw '请指定 Swift 运行库目录 -Runtime' }
    $env:Path = "$SwiftBin;$Runtime;$env:Path"
    if (!$Sdk) { throw '请指定 Swift Windows SDK 目录 -Sdk' }
    $compiler = Join-Path $SwiftBin 'swiftc.exe'
    $clang = Join-Path $SwiftBin 'clang.exe'
    $build = Join-Path $repo '.build/wpf-release'
    $output = [IO.Path]::GetFullPath($Destination, $repo)
    if (!$SeparateQemu) {
        $engine = (Resolve-Path -LiteralPath $QemuDirectory).Path
        if (!(Test-Path -LiteralPath "$engine\qemu-system-arm.exe")) { throw '缺少已编译的 QEMU' }
    }
    if (Test-Path -LiteralPath $output) { throw "请指定新的输出目录，已有 $output" }
    $null = New-Item -ItemType Directory -Force -Path $build
    $sources = Join-Path $repo 'Packages/MirageKit/Sources'
    $little = Join-Path $sources 'CLittleFS'

    # 直接使用 Swift 编译器，避免依赖 SwiftPM 的清单运行环境。
    $objects = @()
    foreach ($unit in 'lfs','lfs_util','mirage_lfs') {
        $object = "$build\$unit.obj"
        & $clang -target x86_64-unknown-windows-msvc -O2 -fblocks -I "$little\include" -DLFS_MULTIVERSION -DLFS_NO_DEBUG -DLFS_NO_WARN -D_MT -D_DLL -Xclang --dependent-lib=msvcrt -c "$little\$unit.c" -o $object
        if ($LASTEXITCODE) { throw "编译 $unit 失败" }
        $objects += $object
    }
    $headers = "$little/include".Replace('\','/')
    "module CLittleFS { umbrella ""$headers"" export * }" | Set-Content -LiteralPath "$build\module.modulemap" -Encoding utf8NoBOM
    @'
import Foundation
extension Foundation.Bundle {
    static let module = Bundle(path: Bundle.main.bundleURL.appendingPathComponent("MirageKit_MirageKit.resources").path)!
}
'@ | Set-Content -LiteralPath "$build\Resources.swift" -Encoding utf8NoBOM

    # 运行库与前端分目录放置，便于撤换独立组件。
    $target = @('-target','x86_64-unknown-windows-msvc','-sdk',$Sdk,'-libc','MD','-use-ld=lld')
    $flags = $target + @('-O','-whole-module-optimization','-static','-parse-as-library','-swift-version','5',
        '-I',$build,'-module-cache-path',"$build\cache",'-Xcc',"-fmodule-map-file=$build\module.modulemap",
        '-Xcc',"-I$little\include",'-Xcc','-D_MT','-Xcc','-D_DLL','-Xcc','-Xclang','-Xcc','--dependent-lib=msvcrt')
    $kit = @(Get-ChildItem "$sources\MirageKit" -Recurse -File -Filter '*.swift' | ForEach-Object FullName)
    & $compiler @flags -module-name MirageKit -emit-module -emit-module-path "$build\MirageKit.swiftmodule" -emit-object @kit "$build\Resources.swift" -o "$build\MirageKit.obj"
    if ($LASTEXITCODE) { throw '编译 MirageKit 失败' }
    $bridge = @(Get-ChildItem "$sources\MirageHost" -File -Filter '*.swift' | ForEach-Object FullName)
    & $compiler @flags -module-name MirageHost -emit-object @bridge -o "$build\MirageHost.obj"
    if ($LASTEXITCODE) { throw '编译 MirageHost 失败' }
    & $compiler @target -emit-executable -module-name MirageHost @objects "$build\MirageKit.obj" "$build\MirageHost.obj" -lntdll -lshell32 -lws2_32 -Xlinker /OPT:REF -Xlinker /OPT:ICF -Xlinker /STACK:16777216 -o "$build\MirageHost.exe"
    if ($LASTEXITCODE) { throw '链接 MirageHost 失败' }

    # 还原范围仅包含本地项目目录和已安装的桌面框架。
    $project = "$repo\Windows\Mirage.Desktop"
    & dotnet publish "$project\Mirage.Desktop.csproj" -c Release --self-contained false --source $project -p:NuGetAudit=false -p:DebugType=None -o $output
    if ($LASTEXITCODE) { throw '发布 WPF 失败' }
    $backend = New-Item -ItemType Directory -Path "$output\backend"
    $resources = New-Item -ItemType Directory -Path "$backend\MirageKit_MirageKit.resources"
    Copy-Item -LiteralPath "$sources\MirageKit\Resources\BindTemplate" -Destination $resources.FullName -Recurse
    Copy-Item -LiteralPath "$build\MirageHost.exe" -Destination $backend.FullName
    Copy-Item -Path "$Runtime\*.dll" -Destination $backend.FullName
    if (!$SeparateQemu) {
        Copy-Item -LiteralPath $engine -Destination "$output\qemu" -Recurse
        Copy-Item -LiteralPath "$repo\External\qemu-miwear\COPYING" -Destination "$output\LICENSE-QEMU.txt"
    }
    Copy-Item -LiteralPath "$repo\LICENSE" -Destination "$output\LICENSE-Mirage.txt"
    Copy-Item -LiteralPath "$repo\NOTICE.md" -Destination $output
    Copy-Item -LiteralPath "$little\LICENSE.md" -Destination "$output\LICENSE-LittleFS.md"
    Copy-Item -LiteralPath "$project\使用说明.txt" -Destination $output
    Write-Output "$output\Mirage.exe"
} finally {
    Pop-Location
}
