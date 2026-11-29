param([switch]$CheckOnly)
$ErrorActionPreference='Stop'
$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if(-not (Test-Path -LiteralPath $compiler)){$compiler=Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'}
if(-not (Test-Path -LiteralPath $compiler)){throw '.NET Framework 编译器不存在'}
$framework=Split-Path -Parent $compiler
$source=Join-Path $PSScriptRoot '击杀音效助手.cs'
$output=Join-Path $PSScriptRoot '击杀音效助手.exe'
$startupOutput=Join-Path $PSScriptRoot '击杀音效助手-开机.exe'
$manifest=Join-Path $PSScriptRoot '击杀音效助手.manifest'
if(-not (Test-Path -LiteralPath $source)){throw '源码缺失'}
if(-not (Test-Path -LiteralPath $manifest)){throw '清单缺失'}
if($CheckOnly){Write-Output 'PASS: 编译输入完整，使用本目录明确源码。';exit 0}
$busy=@(Get-Process -Name '击杀音效助手','击杀音效助手-开机' -ErrorAction SilentlyContinue |
    Where-Object { $_.Path -in @($output,$startupOutput) })
if($busy.Count -gt 0){throw '请先通过托盘退出本目录中的音效助手，再编译。'}
$startupManifest=Join-Path $PSScriptRoot ('.startup-'+[Guid]::NewGuid().ToString('N')+'.manifest')
$manifestText=[IO.File]::ReadAllText($manifest)
if(!$manifestText.Contains('level="highestAvailable"')){throw '主程序权限清单格式无效'}
try {
    [IO.File]::WriteAllText($startupManifest,$manifestText.Replace('level="highestAvailable"','level="asInvoker"'),(New-Object System.Text.UTF8Encoding($false)))
    & $compiler /nologo /optimize+ /target:winexe /define:STARTUP_HOST "/win32manifest:$startupManifest" "/out:$startupOutput" $source
    if($LASTEXITCODE -ne 0){throw '开机启动入口编译失败'}
}
finally {
    if(Test-Path -LiteralPath $startupManifest){Remove-Item -LiteralPath $startupManifest}
}
& $compiler /nologo /warn:0 /unsafe /optimize+ /target:winexe "/win32manifest:$manifest" "/out:$output" /r:System.Windows.Forms.dll /r:System.Drawing.dll "/r:$framework\WPF\PresentationCore.dll" "/r:$framework\WPF\WindowsBase.dll" $source
if($LASTEXITCODE -ne 0){throw '编译失败'}
$info=@{
    version='v1'
    source_sha256=(Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    exe_sha256=(Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash
    startup_sha256=(Get-FileHash -LiteralPath $startupOutput -Algorithm SHA256).Hash
    build_sha256=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash
}
$info | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $PSScriptRoot '构建信息.json') -Encoding UTF8
Write-Output 'v1 编译完成。'
