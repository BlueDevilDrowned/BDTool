#requires -Version 7.5
# 固定合成事件只检验关联算法；不打开网络、Editor 或项目文件。
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
. "$PSScriptRoot/Invoke-BoundCompilationStatus.ps1"
$id='00000000000000000000000000000001'; $other='00000000000000000000000000000002'
$r="2026-12-01T00:00:00.0000000Z`t$id`trequested`n"
$b="2026-12-01T00:00:01.0000000Z`t$id`tbegin`n"
$e="2026-12-01T00:00:02.0000000Z`t$id`tend`n"
$req=ConvertFrom-DirectCompilationEvents $r; $open=ConvertFrom-DirectCompilationEvents ($r+$b); $end=ConvertFrom-DirectCompilationEvents ($r+$b+$e)
$otherEnd=ConvertFrom-DirectCompilationEvents (($r+$b+$e).Replace($id,$other))
$yes=@{kind='status';httpStatus=200;compiling=$true}; $falseState=@{kind='status';httpStatus=200;compiling=$false}
$cases=@(
    ,@($true,$open,$yes,$open,$end)
    ,@($false,$req,$yes,$open,$end)
    ,@($false,$open,$yes,$end,$end)
    ,@($false,$open,$falseState,$open,$end)
    ,@($false,$open,$yes,$open,$open)
    ,@($false,$open,$yes,$open,$otherEnd)
    ,@($false,$open,@{kind='client_deadline';httpStatus=$null;compiling=$null},$open,$end)
)
foreach ($c in $cases) { if ((Test-DirectCompilationWindow $c[1] $c[2] $c[3] $c[4]) -ne $c[0]) { throw '事件窗判断错误' } }
$bad=@(($r+$b+$e.TrimEnd()),($r+$e),($r+$b+$e.Replace($id,$other)),($r+$b+$e+$e),($r+$b.Replace('00:00:01','00:00:02')+$e.Replace('00:00:02','00:00:01')))
foreach ($text in $bad) {
    $rejected=$false; try { $null=ConvertFrom-DirectCompilationEvents $text } catch { $rejected=$true }
    if (!$rejected) { throw '无效事件流未拒绝' }
}
"PASS: $($cases.Count) compilation-window decisions and $($bad.Count) invalid streams (synthetic, no Editor)."
