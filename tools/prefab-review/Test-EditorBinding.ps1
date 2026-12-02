#requires -Version 7.6
# 本机安装的可重复验收输入，不是通用主机配置或供应商签名。绝不执行可执行文件副本。
param([string]$ProviderAssembly)
$ErrorActionPreference = 'Stop'
$actual = 'D:/Unity文件夹/6000.6.0f1/Editor/Unity.exe'
$pin = '748952e2be083672d36fca166483291a93a064eb898342492b7596723a917eb4'
$caseRoot = Join-Path 'E:/AI/BDTools/M7TestArea/m11-7-editor-binding-20261129' ([guid]::NewGuid().ToString('N'))
$source = Join-Path $caseRoot 'source'; $owned = Join-Path $caseRoot 'owned'; $copyRoot = Join-Path $caseRoot 'temporary-install/Editor'
foreach ($dir in $source,$owned,$copyRoot) { [void][IO.Directory]::CreateDirectory($dir) }
if (!$ProviderAssembly) { $ProviderAssembly = (Resolve-Path "$PSScriptRoot/../../src/BDTool.Provider.Local/bin/Release/net10.0/BDTool.Provider.Local.dll").Path }
[void][Reflection.Assembly]::LoadFrom($ProviderAssembly)
$binding = [BDTool.Provider.Local.PrefabReview.PrefabReviewEditor]::Bind($source,$owned,$actual,$pin)
$binding.RequireCurrent()
$copy = Join-Path $copyRoot 'Unity.exe'
[IO.File]::Copy($actual,$copy)
$old = [BDTool.Provider.Local.PrefabReview.PrefabReviewEditor]::Bind($source,$owned,$copy,$pin)
# 追加一个无关字节：产品版本仍可读取，仅已固定的原始摘要失效。
$stream = [IO.File]::Open($copy,[IO.FileMode]::Append,[IO.FileAccess]::Write,[IO.FileShare]::None)
try { $stream.WriteByte(0) } finally { $stream.Dispose() }
$changed = (Get-FileHash $copy).Hash.ToLowerInvariant()
if ($changed -eq $pin -or [Diagnostics.FileVersionInfo]::GetVersionInfo($copy).ProductVersion -cne '6000.6.0f1_f7f8ed4d1e24') { throw '副本未构造出同版本不同摘要' }
$rejection = $null
try { $old.RequireCurrent() } catch { $rejection = $_.Exception.GetBaseException().Message }
if (!$rejection) { throw '启动前复检没有拒绝已换字节的副本' }
if (@(Get-ChildItem -Force -LiteralPath $source,$owned).Count -ne 0 -or (Get-FileHash $actual).Hash -ne $pin) { throw '来源、账本或安装文件发生变化' }
[IO.File]::WriteAllText("$caseRoot/binding.json",(@{status='passed';productVersion=[Diagnostics.FileVersionInfo]::GetVersionInfo($actual).ProductVersion;original=$pin;changed=$changed;refusal=$rejection;launched=$false} | ConvertTo-Json))
Write-Output "通过：$caseRoot/binding.json"
