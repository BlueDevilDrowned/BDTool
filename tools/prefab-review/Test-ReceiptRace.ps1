#requires -Version 7.6
# 两个真实宿主进程从同一屏障起跑；只使用本轮 E 盘合成工程，不启动 Editor。
param([string]$ProviderAssembly)
$ErrorActionPreference = 'Stop'
$area = 'E:/AI/BDTools/M7TestArea/m11-7-receipts-20261129'
$run = Join-Path $area ([guid]::NewGuid().ToString('N'))
$project = Join-Path $run 'source'
$owned = Join-Path $run 'owned'
$tempDir = Join-Path $run 'temp'
foreach ($dir in "$project/Assets",$owned,$tempDir) { [void][IO.Directory]::CreateDirectory($dir) }
foreach ($leaf in 'target.prefab','target.prefab.meta') { [IO.File]::Copy("$PSScriptRoot/fixture/$leaf","$project/Assets/$leaf") }
if (!$ProviderAssembly) { $ProviderAssembly = (Resolve-Path "$PSScriptRoot/../../src/BDTool.Provider.Local/bin/Release/net10.0/BDTool.Provider.Local.dll").Path }
[void][Reflection.Assembly]::LoadFrom($ProviderAssembly)
$store = [BDTool.Provider.Local.PrefabReview.PrefabReviewReceipts]::new($project,$owned,$null)
$ticket = $store.Preview('Assets/target.prefab','2c74643b8be559f409388f08da147582','2866520659692507341','6267642279656454199','3607925450391752611')
$gate = "$run/start"
$worker = {
    $ErrorActionPreference = 'Stop'
    [void][Reflection.Assembly]::LoadFrom($args[0]); $s = [BDTool.Provider.Local.PrefabReview.PrefabReviewReceipts]::new($args[1],$args[2],$null)
    [IO.File]::WriteAllText($args[5],"$PID")
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (![IO.File]::Exists($args[4])) { if ($timer.Elapsed.TotalSeconds -gt 20) { throw '起跑屏障超时' }; Start-Sleep -Milliseconds 10 }
    try { $source = $s.Confirm($args[3]); Write-Output $source.PrefabSha256; exit 0 }
    catch [IO.IOException] { Write-Output $_.Exception.GetBaseException().GetType().Name; exit 23 }
}
$runners = @()
try {
    foreach ($i in 1,2) {
        $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
        $info.UseShellExecute = $false; $info.CreateNoWindow = $true; $info.RedirectStandardOutput = $true
        foreach ($a in @('-NoLogo','-NoProfile','-NonInteractive','-CommandWithArgs',$worker.ToString(),$ProviderAssembly,$project,$owned,$ticket.ReceiptId,$gate,"$run/ready-$i")) { $info.ArgumentList.Add($a) }
        $info.Environment['TEMP']=$tempDir; $info.Environment['TMP']=$tempDir
        $runners += [Diagnostics.Process]::Start($info)
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!(Test-Path "$run/ready-1") -or !(Test-Path "$run/ready-2")) {
        if ($timer.Elapsed.TotalSeconds -gt 20 -or $runners[0].HasExited -or $runners[1].HasExited) { throw '进程未就绪' }; Start-Sleep -Milliseconds 10
    }
    [IO.File]::WriteAllText($gate,'start')
    $results = @(foreach ($p in $runners) {
        if (!$p.WaitForExit(20000)) { throw '确认超时' }
        @{pid=$p.Id;exit=$p.ExitCode;output=$p.StandardOutput.ReadToEnd().Trim()}
    })
    $sha = (Get-FileHash "$PSScriptRoot/fixture/target.prefab").Hash.ToLowerInvariant()
    if (@($results | Where-Object { $_.exit -eq 0 -and $_.output -ceq $sha }).Count -ne 1 -or
        @($results | Where-Object { $_.exit -eq 23 -and $_.output -in 'IOException','FileNotFoundException' }).Count -ne 1) { throw "非单消费结果：$($results | ConvertTo-Json -Compress)" }
    if (@(Get-ChildItem $owned -Directory).Count -ne 1 -or @(Get-ChildItem $project -Recurse -Force).Count -ne 3) { throw '确认不应创建运行工程或写入来源' }
    foreach ($leaf in 'target.prefab','target.prefab.meta') { if ((Get-FileHash "$PSScriptRoot/fixture/$leaf").Hash -ne (Get-FileHash "$project/Assets/$leaf").Hash) { throw '来源变化' } }
    [IO.File]::WriteAllText("$run/race.json",(@{status='passed';previewPid=$PID;results=$results} | ConvertTo-Json -Depth 5))
    Write-Output "通过：$run/race.json"
} finally {
    foreach ($p in $runners) { try { if (!$p.HasExited) { $p.Kill($true); $p.WaitForExit(5000) | Out-Null } } finally { $p.Dispose() } }
}
