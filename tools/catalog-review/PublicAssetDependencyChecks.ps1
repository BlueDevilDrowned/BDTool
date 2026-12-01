# 由原生探针在仍持有已核验的 CLI 句柄时加载；复用同一次启动的绑定与合成夹具。
function Assert-PublicBinding {
    if ((Get-VerifiedEditorBinding) -ne $editorIdentity) { throw '公共入口：Editor 身份已改变' }
    # v0.19.1 editor status 的 running()/doctor 会对其他 Unity 命令行的工程路径 canonicalize。
    # 有其他工程、缺失命令行或无法证明同项目的 worker 时，连只读 status 也不能发送。
    foreach ($other in Get-CimInstance Win32_Process -Filter "Name='Unity.exe'") {
        if ($other.ProcessId -ne $EditorProcessId) {
            Assert-EditorProject @(Read-EditorArguments $other.CommandLine) $other.ExecutablePath $projectPath
        }
    }
}

. "$PSScriptRoot/IsolatedPublicOperation.ps1"

# 依赖验收沿用原有 Akio 路由约束和预期退出；与诊断共用进程/MCP 握手而不共享业务断言。
function Invoke-PublicDependency([string]$Source,[hashtable]$Query,[int]$ExpectedExit) {
    $environment=New-IsolatedAkioEnvironment $cliPath $Port $authDirectory $authFile
    $dll=if ($Source -ceq 'mcp') { $mcpDll } else { $cliDll }
    $call=Invoke-IsolatedPublicOperation $Source $dll $operation 'akio' $projectPath $runDirectory $Query $environment { Assert-PublicBinding }
    if ($call.exit -ne $ExpectedExit -or ($Source -ceq 'mcp' -and $call.wire['isError'])) { throw '公共依赖入口业务或退出失败' }
    $call.result
}

# 每次只允许产生自己的审计记录；未找到文件是 Handler 预检，不用记录上的 Provider 选择冒充执行证据。
function Test-PublicAssetDependencies {
    $repo=[IO.Path]::GetFullPath("$PSScriptRoot/../.."); $cliDir="$repo/src/BDTool.Cli/bin/Release/net10.0"; $mcpDir="$repo/src/BDTool.Mcp/bin/Release/net10.0"
    $cliDll="$cliDir/bdtool.dll"; $mcpDll="$mcpDir/bdtool-mcp.dll"; $operation='unity.asset.dependencies'
    $shared=@(Get-ChildItem "$cliDir/BDTool.*.dll" | Where-Object {Test-Path "$mcpDir/$($_.Name)"})
    if($shared.Count -lt 10 -or 'BDTool.Provider.Akio.dll' -notin $shared.Name){throw '缺少同源程序集'}
    foreach($file in $shared){if((Get-FileHash $file).Hash -ne (Get-FileHash "$mcpDir/$($file.Name)").Hash){throw '共享程序集不一致'}}
    $auditRoot="$projectPath/.bdtool/state/activity"; if(Test-Path $auditRoot){throw '需要全新审计目录'}
    $known=@{}
    foreach($case in @(
        @{source='cli';name='Root.prefab';mode='direct';limit=64;paths=@($mid);count=1;exit=0},
        @{source='mcp';name='Root.prefab';mode='transitive';limit=1;paths=@($end);count=2;exit=0},
        @{source='cli';name='IndependentLeaf.txt';mode='direct';limit=64;paths=@();count=0;exit=0},
        @{source='cli';name='Missing.asset';mode='direct';limit=64;exit=2}
    )){
        $query=@{assetPath="$prefix/$($case.name)";mode=$case.mode;limit=$case.limit}; $result=Invoke-PublicDependency $case.source $query $case.exit
        if($case.exit -eq 0){
            $d=$result.data
            if($result.status -cne 'completed' -or $result.errors.Count -or $d.assetPath -cne $query.assetPath -or $d.mode -cne $case.mode -or $d.limit -ne $case.limit -or $d.coverage -cne 'provider-loadable-index' -or $d.totalCount -ne $case.count -or $d.truncated -isnot [bool] -or $d.truncated -ne ($case.count -gt $case.limit) -or $d.dependencies -isnot [array] -or ($d.dependencies -join '|') -cne ($case.paths -join '|')){ throw '公共依赖投影不符' }
        }elseif($result.status -cne 'failed' -or $result.errors.Count -ne 1 -or $result.errors[0].code -cne 'NOT_FOUND'){throw '缺失资产不应返回成功或空页'}
        $files=@(Get-ChildItem $auditRoot -File -Force -Recurse); $new=@($files | Where-Object {!$known.ContainsKey($_.FullName)})
        if($new.Count -ne 1 -or $files.Count -ne ($known.Count+1)){throw '每个调用必须新增且仅新增一份 Activity'}
        foreach($f in $files){$sha=(Get-FileHash $f).Hash; if($known.ContainsKey($f.FullName) -and $known[$f.FullName] -ne $sha){throw '先前的 Activity 已改变'}; $known[$f.FullName]=$sha}
        $rec=Read-JsonObject ([IO.File]::ReadAllText($new[0].FullName))
        if($rec.traceId -cne $rec.activityId -or $new[0].BaseName -cne $rec.activityId -or $rec.operationId -cne $operation -or $rec.source -cne $case.source -or $rec.providerId -cne 'akio' -or $rec.status -cne $result.status -or $rec.exitCode -ne $case.exit -or $rec.changedAssets.Count){throw 'Activity 来源、Provider、身份或结果不符'}
    }
    'P1_PUBLIC_DEPENDENCIES passed direct=1 clipped=1/2 leaf=0 missing=NOT_FOUND activity=cli:3,mcp:1 selected=akio'
}
