param([switch]$CheckOnly)
$ErrorActionPreference='Stop'
$programPath=Join-Path $PSScriptRoot '击杀音效助手.exe'
$pendingPath=Join-Path $PSScriptRoot '待应用自检修复'
$codeFiles=[ordered]@{'击杀音效助手.cs'='source_sha256';'击杀音效助手.exe'='exe_sha256'}
$startupFiles=[ordered]@{'击杀音效助手-开机.exe'='startup_sha256';'build.ps1'='build_sha256'}

function Get-Sha256([string]$path) {
    $stream=[System.IO.File]::OpenRead($path)
    $algorithm=[System.Security.Cryptography.SHA256]::Create()
    try {return [BitConverter]::ToString($algorithm.ComputeHash($stream)).Replace('-','')}
    finally {$algorithm.Dispose();$stream.Dispose()}
}

function Read-VerifiedBuild([string]$directory) {
    $info=Get-Content -LiteralPath (Join-Path $directory '构建信息.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $files=$codeFiles
    if($null -ne $info.PSObject.Properties['startup_sha256']){$files=$codeFiles+$startupFiles}
    foreach($name in $files.Keys) {
        $path=Join-Path $directory $name
        if(-not (Test-Path -LiteralPath $path -PathType Leaf)){throw "缺少构建文件：$name，请完整解压。"}
        if((Get-Sha256 $path) -ne $info.($files[$name])){throw "$name 与构建记录不一致，请重新完整解压或编译。"}
    }
    return $info
}

$config=Join-Path $PSScriptRoot 'config.ini'
$exampleConfig=Join-Path $PSScriptRoot 'config.example.ini'
if(-not (Test-Path -LiteralPath $config -PathType Leaf) -and
   -not (Test-Path -LiteralPath $exampleConfig -PathType Leaf)) {
    throw '缺少 config.example.ini，请完整解压。'
}
$pending=(Test-Path -LiteralPath (Join-Path $pendingPath '构建信息.json')) -and -not (Test-Path -LiteralPath (Join-Path $pendingPath '已应用.txt'))
if($CheckOnly) {
    $null=Read-VerifiedBuild $PSScriptRoot
    if($pending){$null=Read-VerifiedBuild $pendingPath;Write-Output 'PASS: 当前及待更新文件校验通过。'}
    else{Write-Output 'PASS: 当前构建文件校验通过。'}
    exit 0
}
if(@(Get-Process -Name '击杀音效助手','击杀音效助手-开机' -ErrorAction SilentlyContinue).Count -gt 0) {
    Add-Type -AssemblyName System.Windows.Forms
    $message=if($pending){'请先从系统托盘退出音效助手，再重新启动以应用更新。'}
        else{'音效助手正在运行。请双击托盘里的音效助手图标打开。'}
    [System.Windows.Forms.MessageBox]::Show($message,'CODM 音效助手') | Out-Null
    exit 1
}
if($pending) {
    $update=Read-VerifiedBuild $pendingPath
    $files=@($codeFiles.Keys)
    if($null -ne $update.PSObject.Properties['startup_sha256']){$files+=@($startupFiles.Keys)}
    $files+=@('构建信息.json')
    $previous=@{}
    foreach($name in $files) {
        $target=Join-Path $PSScriptRoot $name
        $previous[$name]=Test-Path -LiteralPath $target -PathType Leaf
        if($previous[$name]){Copy-Item -LiteralPath $target -Destination (Join-Path $pendingPath ($name+'.before')) -Force}
    }
    $installed=@()
    try {
        foreach($name in $files) {
            $target=Join-Path $PSScriptRoot $name
            $incoming=$target+'.selfcheck-new'
            Copy-Item -LiteralPath (Join-Path $pendingPath $name) -Destination $incoming -Force
            if($previous[$name]){[IO.File]::Replace($incoming,$target,(Join-Path $pendingPath ($name+'.replaced')))}
            else{[IO.File]::Move($incoming,$target)}
            $installed+=@($name)
        }
        $null=Read-VerifiedBuild $PSScriptRoot
        [IO.File]::WriteAllText((Join-Path $pendingPath '已应用.txt'),[DateTime]::UtcNow.ToString('o'))
    }
    catch {
        $failure=$_
        foreach($name in $installed) {
            $target=Join-Path $PSScriptRoot $name
            if($previous[$name]){
                $incoming=$target+'.selfcheck-new'
                Copy-Item -LiteralPath (Join-Path $pendingPath ($name+'.before')) -Destination $incoming -Force
                [IO.File]::Replace($incoming,$target,(Join-Path $pendingPath ($name+'.rollback-replaced')))
            }
            else{Remove-Item -LiteralPath $target}
        }
        throw $failure
    }
}
$null=Read-VerifiedBuild $PSScriptRoot
if(-not (Test-Path -LiteralPath $config -PathType Leaf)) {
    [IO.File]::Copy($exampleConfig,$config,$false)
}
Start-Process -FilePath $programPath -WorkingDirectory $PSScriptRoot
