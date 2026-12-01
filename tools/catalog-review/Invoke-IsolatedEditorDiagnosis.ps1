#requires -Version 7.5
<#
.SYNOPSIS
复跑 §11.2 的 Official、无描述符对照与 Akio 诊断；要求本工作树的 CLI/MCP Release 构建已就绪。
.DESCRIPTION
只需关闭未知 Unity 实例，不会替调用方关闭它们。使用既有 E 盘本地夹具，不打开用户工程。
先运行 Official 与其离线对照，正常退出后再运行 Akio；只有六次调用全部通过才输出脱敏收据。
#>
[CmdletBinding()]
param([string]$UnityCli='E:/AI/BDTools/BDTool/.tools/unity-cli/win-x64/unity-cli.exe')
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
. "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"
Assert-NoUnexpectedUnity
$build=Get-DiagnosisBuild
$officialText=& "$PSScriptRoot/Invoke-IsolatedConsoleSample.ps1" -VerifyDiagnosis
$official=Read-JsonObject ($officialText -join "`n")
if ($official.official.buildSha256 -cne $build.sha256 -or $official.offline.buildSha256 -cne $build.sha256) {
    throw 'Official 组未使用验收起始构建'
}
Assert-NoUnexpectedUnity
if ((Get-DiagnosisBuild).sha256 -cne $build.sha256) { throw '组间构建发生改变' }
$akioText=& "$PSScriptRoot/Invoke-IsolatedAkioDependencyProbe.ps1" -VerifyDiagnosis -UnityCli $UnityCli
$akio=Read-JsonObject ($akioText -join "`n")
Assert-NoUnexpectedUnity
if ($akio.buildSha256 -cne $build.sha256 -or (Get-DiagnosisBuild).sha256 -cne $build.sha256) {
    throw 'Akio 对照未使用同一构建'
}
[ordered]@{operation='workflow.diagnose-editor'; buildSha256=$build.sha256;
    official=$official.official; akio=$akio; offline=$official.offline} | ConvertTo-Json -Depth 12
