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

# 两个真实宿主使用独立子进程环境；MCP 没有 --unity-cli 参数，显式路径经 Composition 环境选项传入。
function Invoke-PublicDependency([string]$Source,[hashtable]$Query,[int]$ExpectedExit) {
    $mcp = $Source -ceq 'mcp'
    $si = [Diagnostics.ProcessStartInfo]::new((Get-Command dotnet -CommandType Application | Select-Object -First 1).Source)
    $si.UseShellExecute=$false; $si.CreateNoWindow=$true; $si.WorkingDirectory=$projectPath
    $si.RedirectStandardOutput=$true; $si.RedirectStandardError=$true; $si.RedirectStandardInput=$mcp
    foreach ($key in @($si.Environment.Keys)) {
        if ($key -match '^(?:BDTOOL_|UNITY_|RUST_|(?:HTTP|HTTPS|ALL|NO)_PROXY$)') { [void]$si.Environment.Remove($key) }
    }
    foreach ($key in 'TEMP','TMP','USERPROFILE','HOME','LOCALAPPDATA','APPDATA','DOTNET_CLI_HOME'){ $si.Environment[$key]=$runDirectory }
    foreach ($kv in @{UNITY_CLI_NO_AUTO_UPDATE='1';UNITY_CLI_UNITYD_PORT='0';UNITY_CLI_CACHE_ROOT=$cliPath;UNITY_CLI_TOOLS_ROOT=$cliPath;UNITY_CLI_HOST='127.0.0.1';UNITY_CLI_PORT=[string]$Port;UNITY_CLI_EDITORS_DIR=$authDirectory;UNITY_CLI_AUTH_TOKEN_FILE=$authFile;BDTOOL_UNITY_CLI_PATH=$cliPath}.GetEnumerator()) { $si.Environment[$kv.Key]=$kv.Value }
    $argsList=if($mcp){@($mcpDll,'serve')}else{@($cliDll,'run',$operation,'--json','--input-json',($Query|ConvertTo-Json -Compress))}
    foreach ($v in ($argsList+@('--project',$projectPath,'--editor-provider','akio'))){ $si.ArgumentList.Add($v) }
    Assert-PublicBinding
    $proc=[Diagnostics.Process]::Start($si)
    try {
        $stderr=$proc.StandardError.ReadToEndAsync()
        if($mcp){
            # 在收到 initialize 响应后才发通知和调用，并等业务帧后关闭 stdin，避免 EOF 取消在途请求。
            foreach ($msg in @(@{id=1;method='initialize';params=@{protocolVersion='2025-11-25';capabilities=@{};clientInfo=@{name='p1';version='1'}}},@{method='notifications/initialized';params=@{}},@{id=2;method='tools/call';params=@{name=$operation;arguments=$Query}})){
                $msg.jsonrpc='2.0'; $proc.StandardInput.WriteLine(($msg|ConvertTo-Json -Depth 8 -Compress)); $proc.StandardInput.Flush()
                if(!$msg.ContainsKey('id')){continue}
                do {
                    $line=$proc.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(50)).GetAwaiter().GetResult()
                    if(!$line){throw 'MCP 响应缺失'}; $frame=Read-JsonObject $line
                }until($frame.Contains('id'))
                if($frame.jsonrpc -cne '2.0' -or $frame.id -ne $msg.id -or $frame.Contains('error')){throw 'MCP 响应身份或状态不符'}
                if($msg.id -eq 1 -and $frame.result.protocolVersion -cne '2025-11-25'){throw 'MCP 协议不匹配'}
            }
            $proc.StandardInput.Close()
            if(!$proc.WaitForExit(6500) -or $proc.ExitCode -ne 0 -or $frame.result.isError){throw 'MCP 业务或退出失败'}
            Assert-PublicBinding
            return $frame.result.structuredContent
        }
        $stdout=$proc.StandardOutput.ReadToEndAsync()
        if(!$proc.WaitForExit(65000)){throw '公共入口进程超时'}
        $text=$stdout.GetAwaiter().GetResult(); $null=$stderr.GetAwaiter().GetResult()
        Assert-PublicBinding
        $packet=Read-JsonObject $text
        if($proc.ExitCode -ne $ExpectedExit){throw "CLI 退出不符：exit=$($proc.ExitCode) code=$($packet.errors.code -join ',')"}
        return $packet
    } finally {if(!$proc.HasExited){$proc.Kill($true)}; $proc.Dispose()}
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
