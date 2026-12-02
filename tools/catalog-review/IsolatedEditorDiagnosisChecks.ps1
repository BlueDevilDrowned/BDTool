. "$PSScriptRoot/IsolatedProbePaths.ps1"
. "$PSScriptRoot/IsolatedEditorIdentity.ps1"
. "$PSScriptRoot/IsolatedPublicOperation.ps1"

# 对比实际加载目录的完整公共程序集集合与 catalog；宿主自身的哈希也放入跨启动器指纹。
function Get-DiagnosisBuild {
    $repo=[IO.Path]::GetFullPath("$PSScriptRoot/../..")
    $cliDir="$repo/src/BDTool.Cli/bin/Release/net10.0"; $mcpDir="$repo/src/BDTool.Mcp/bin/Release/net10.0"
    foreach ($dir in $cliDir,$mcpDir) { Assert-IsolatedProbePath $dir }
    $shared=@(Get-ChildItem -LiteralPath $cliDir -Filter 'BDTool.*.dll' -File | ForEach-Object Name | Sort-Object -CaseSensitive)
    $other=@(Get-ChildItem -LiteralPath $mcpDir -Filter 'BDTool.*.dll' -File | ForEach-Object Name | Sort-Object -CaseSensitive)
    if ($shared.Count -lt 10 -or ($shared -join '|') -cne ($other -join '|') -or
        'BDTool.Provider.Akio.dll' -cnotin $shared -or 'BDTool.Provider.Official.dll' -cnotin $shared) { throw 'CLI 和 MCP 的公共程序集集合不符' }
    $fingerprint=@(foreach ($file in @($shared)+@('catalog/operations.json')) {
        foreach ($dir in $cliDir,$mcpDir) { Assert-IsolatedProbePath "$dir/$file" -File }
        $sha=(Get-FileHash -LiteralPath "$cliDir/$file" -Algorithm SHA256).Hash
        if ($sha -cne (Get-FileHash -LiteralPath "$mcpDir/$file" -Algorithm SHA256).Hash) { throw 'CLI/MCP 公共程序集或目录字节不一致' }
        "$file|$sha"
    })
    $catalog="$repo/catalog/operations.json"; Assert-IsolatedProbePath $catalog -File
    if ($fingerprint[-1] -cne "catalog/operations.json|$((Get-FileHash -LiteralPath $catalog -Algorithm SHA256).Hash)") { throw '宿主目录与工作树目录不一致' }
    foreach ($hostBuild in @(@{dir=$cliDir;name='bdtool'},@{dir=$mcpDir;name='bdtool-mcp'})) {
        foreach ($suffix in 'dll','deps.json','runtimeconfig.json') {
            $name="$($hostBuild.name).$suffix"; $full="$($hostBuild.dir)/$name"
            Assert-IsolatedProbePath $full -File
            $fingerprint+="$name|$((Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash)"
        }
    }
    @{ cli="$cliDir/bdtool.dll"; mcp="$mcpDir/bdtool-mcp.dll"; shared=$shared.Count; sha256=Get-DiagnosisDigest $fingerprint }
}

# 收据只保存排序后的清单指纹，不回显工程文件名或正文。
function Get-DiagnosisDigest([string[]]$Lines) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($Lines -join "`n"))).ToLowerInvariant()
}

# 明确限定 Activity 路径结构，先拒绝重解析点再进入日期目录；记录每个旧文件哈希以查出改写。
function Get-DiagnosisActivities([string]$Project) {
    Assert-IsolatedProbePath $Project
    $records=@{}
    $path=$Project
    foreach ($segment in '.bdtool','state','activity') {
        $item=@([IO.DirectoryInfo]::new($path).EnumerateFileSystemInfos() | Where-Object Name -IEQ $segment)
        if (!$item.Count) { return $records }
        $path=$item[0].FullName
        Assert-IsolatedProbePath $path
    }
    foreach ($day in [IO.DirectoryInfo]::new($path).EnumerateFileSystemInfos()) {
        if ($day -isnot [IO.DirectoryInfo] -or $day.Name -cnotmatch '\A[0-9]{8}\z') { throw '非预期 Activity 日期目录' }
        Assert-IsolatedProbePath $day.FullName
        foreach ($file in $day.EnumerateFileSystemInfos()) {
            if ($file -isnot [IO.FileInfo] -or $file.Name -cnotmatch '\A[0-9a-f]{32}\.json\z') { throw '非预期 Activity 文件' }
            Assert-IsolatedProbePath $file.FullName -File
            $records[$file.FullName]=(Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
    }
    $records
}

# 已验安全字段的诊断信封是小型内联结果。逐项比对历史输出与同一次宿主响应，
# 不能仅凭相同操作名、来源或 partial 判为同一次观察；不回显不匹配的正文。
function Assert-DiagnosisAuditOutput($Record, $Result) {
    if ($Record['output'] -isnot [System.Collections.IDictionary] -or $null -ne $Record['output']['artifact'] -or
        $Record['output']['previewJson'] -isnot [string] -or !$Record.Contains('error')) { throw '诊断 Activity 缺少可比对的内联审计输出或错误字段' }
    try {
        $preview=$Record['output']['previewJson']
        $null=Read-JsonObject $preview # 拒绝含重复属性的历史摘要，而不是静默取末值。
        $archived=[Text.Json.Nodes.JsonNode]::Parse($preview)
        $observed=[Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $Result -Depth 32 -Compress))
        $first=$null; if ($Result['errors'].Count) { $first=$observed['errors'][0] }
        $errorNode=[Text.Json.Nodes.JsonNode]::Parse((ConvertTo-Json -InputObject $Record['error'] -Depth 32 -Compress))
        $matches=[Text.Json.Nodes.JsonNode]::DeepEquals($archived,$observed) -and [Text.Json.Nodes.JsonNode]::DeepEquals($first,$errorNode)
    } catch { throw '诊断 Activity 无法与已验宿主信封作结构比较' }
    if (!$matches) { throw '诊断 Activity 的输出或首个错误与同次宿主结果不一致' }
}

# 每个调用只新增一条外层 Activity；来源、结果和映射后的退出码须与该次调用一致。
function Assert-DiagnosisActivity([string]$Project, [hashtable]$Before, [string]$Source, [string]$Status, [int]$ExpectedExit, $Result) {
    $after=Get-DiagnosisActivities $Project
    $added=@($after.Keys | Where-Object { !$Before.ContainsKey($_) })
    if ($added.Count -ne 1 -or $after.Count -ne $Before.Count+1) { throw '每个诊断调用必须仅新增一条外层 Activity' }
    foreach ($file in $Before.Keys) {
        if ($Before[$file] -cne $after[$file]) { throw '诊断改写或删除了先前 Activity' }
    }
    Assert-IsolatedProbePath $added[0] -File
    try { $record=Read-JsonObject ([IO.File]::ReadAllText($added[0])) } catch { throw 'Activity JSON 无法验证' }
    if ($record['activityId'] -cne [IO.Path]::GetFileNameWithoutExtension($added[0]) -or
        $record['traceId'] -cne $record['activityId'] -or $record['parentActivityId'] -or
        $record['operationId'] -cne 'workflow.diagnose-editor' -or $record['source'] -cne $Source -or
        $record['providerId'] -cne 'local' -or $record['status'] -cne $Status -or
        $record['exitCode'] -isnot [long] -or $record['exitCode'] -ne $ExpectedExit -or
        $record['changedAssets'] -isnot [array] -or $record['changedAssets'].Count -or
        $record['artifacts'] -isnot [array] -or $record['artifacts'].Count) { throw 'Activity 身份、来源、local、状态或副作用不符' }
    Assert-DiagnosisAuditOutput $record $Result
    return $record['activityId']
}

# MCP 同时暴露结构化结果和 JSON text 镜像；两条通道必须完全一致才能共享安全字段断言。
function Assert-DiagnosisMcpWire($Wire, [bool]$ExpectedError) {
    $isError=$Wire['isError']
    if (($Wire.Contains('isError') -and $isError -isnot [bool]) -or [bool]$isError -ne $ExpectedError -or
        $Wire['content'] -isnot [array] -or $Wire['content'].Count -ne 1 -or
        $Wire['content'][0]['type'] -cne 'text' -or $Wire['content'][0]['text'] -isnot [string]) { throw 'MCP 业务错误位或 JSON 镜像结构不符' }
    try {
        $mirror=[Newtonsoft.Json.Linq.JObject]::Parse($Wire['content'][0]['text'])
        $structured=[Newtonsoft.Json.Linq.JObject]::Parse((ConvertTo-Json -InputObject $Wire['structuredContent'] -Compress -Depth 32))
    } catch { throw 'MCP 结果镜像不是合法 JSON' }
    if (![Newtonsoft.Json.Linq.JToken]::DeepEquals($mirror,$structured)) { throw 'MCP text 与 structuredContent 不一致' }
}

# 在确认绑定并固定构建后执行两个入口；异常也检查持久清单，不把未验证的数据打印成收据。
function Test-IsolatedEditorDiagnosis([string]$Scenario, [string]$Project, [string]$RunDirectory,
    [hashtable]$HostEnvironment, [scriptblock]$AssertTarget) {
    if ($Scenario -cnotin @('official','akio','offline')) { throw '未知诊断场景' }
    $provider=if ($Scenario -ceq 'akio') { 'akio' } else { 'official' }
    & $AssertTarget
    Assert-IsolatedProbePath $RunDirectory
    $build=Get-DiagnosisBuild
    if ((Get-DiagnosisActivities $Project).Count) { throw '需要本轮空白 Activity 目录' }
    $before=@(Get-ProjectInventory $Project | Sort-Object -CaseSensitive)
    try {
        $calls=@(foreach ($source in 'cli','mcp') {
            if ((Get-DiagnosisBuild).sha256 -cne $build.sha256) { throw '宿主构建在验收中发生改变' }
            & $AssertTarget
            $previous=Get-DiagnosisActivities $Project
            $call=Invoke-IsolatedPublicOperation $source $build[$source] 'workflow.diagnose-editor' $provider $Project $RunDirectory @{} $HostEnvironment $AssertTarget
            $status=if ($Scenario -ceq 'official') { 'completed' } else { 'partial' }
            $expectedExit=if ($status -ceq 'completed') { 0 } else { 5 }
            if ($call.result -isnot [System.Collections.IDictionary] -or $call.result['status'] -cne $status -or
                ($source -ceq 'cli' -and $call.exit -ne $expectedExit)) { throw "$Scenario/$source 诊断外层状态或退出不符" }
            if ($source -ceq 'mcp') { Assert-DiagnosisMcpWire $call.wire ($status -cne 'completed') }
            $observation=Assert-DiagnosisPublicResult $Scenario $call.result
            $activityId=Assert-DiagnosisActivity $Project $previous $source $status $expectedExit $call.result
            # CLI 没有即时编号，不以差集伪造其关联证据；MCP 须另外匹配本次响应的编号。
            $matched=$null
            if ($source -ceq 'mcp') {
                if ((Get-IsolatedMcpInvocationId $call.wire) -cne $activityId) { throw '诊断 MCP 编号与实际落盘记录不符' }
                $matched=$true
            }
            [ordered]@{source=$source; status=$status; hostExit=$call.exit; activityProvider='local'; auditOutputMatched=$true; responseIdMatched=$matched; observation=$observation}
        })
    } finally {
        $after=@(Get-ProjectInventory $Project | Sort-Object -CaseSensitive)
        if ($before.Count -ne $after.Count -or ($before -join "`n") -cne ($after -join "`n")) { throw '诊断前后持久工程文件清单不一致' }
    }
    if ((Get-DiagnosisBuild).sha256 -cne $build.sha256) { throw '宿主构建在验收中发生改变' }
    [ordered]@{scenario=$Scenario; buildSha256=$build.sha256; sharedAssemblies=$build.shared; run=[IO.Path]::GetFileName($RunDirectory);
        filesCompared=$before.Count; inventoryBeforeSha256=Get-DiagnosisDigest $before; inventoryAfterSha256=Get-DiagnosisDigest $after; calls=$calls}
}

# 离线对照不启动 Editor；固定目标子目录，缺描述符且所有 Unity 实例已退出，继续拒绝外部发现。
function Assert-OfflineDiagnosisTarget([string]$RunDirectory, [string]$Project) {
    Assert-NoUnexpectedUnity
    if ($Project -ine "$RunDirectory/OfflineProject") { throw '不是本轮离线对照工程' }
    Assert-IsolatedProbePath $Project
    if (@([IO.DirectoryInfo]::new($Project).EnumerateFileSystemInfos() | Where-Object Name -IEQ 'Library').Count) {
        throw '离线工程存在 Library 或管线描述符路径，拒绝验收'
    }
    Assert-IsolatedProbePath "$Project/ProjectSettings/ProjectVersion.txt" -File
}

# 固定 DTO 字段名，连同嵌套对象一起白名单化；不能只搜索几个已知敏感字段名。
function Assert-DiagnosisKeys($Object, [string[]]$Required, [string[]]$Optional = @()) {
    if ($Object -isnot [System.Collections.IDictionary]) { throw '诊断字段不是对象' }
    $allowed=$Required+$Optional
    foreach ($key in $Object.Keys) { if ($key -cnotin $allowed) { throw '诊断返回了契约外字段' } }
    foreach ($key in $Required) { if ($key -cnotin @($Object.Keys)) { throw '诊断缺少契约必需字段' } }
}

# 错误必须是稳定、安全的本地文案，不能在已允许的 message/details/next 中夹带 Provider 原值。
function Assert-DiagnosisError($ErrorObject, [string]$Code, [string]$Step) {
    Assert-DiagnosisKeys $ErrorObject @('code','message','stage','retryable','details','next')
    $message=switch -CaseSensitive ($Code) {
        'CAPABILITY_UNSUPPORTED' { '当前 Editor Provider 不具备该步骤所需能力。' }
        'EDITOR_NOT_FOUND' { '未找到项目绑定的 Editor。' }
        'PRECONDITION_FAILED' { '未确认 Editor 已就绪并匹配宿主项目，未读取摘要。' }
        default { throw '诊断验收用例出现未知公共错误' }
    }
    Assert-DiagnosisKeys $ErrorObject['details'] @()
    if ($ErrorObject['code'] -cne $Code -or $ErrorObject['stage'] -cne $Step -or $ErrorObject['message'] -cne $message -or
        $ErrorObject['retryable'] -isnot [bool] -or $ErrorObject['retryable'] -or $null -ne $ErrorObject['next']) {
        throw '诊断错误码、阶段或安全投影不符'
    }
}

# 接受有限计数/编译采样；状态 ready 不衍生 healthy，缺摘要是 null 而不是伪造零计数。
function Assert-DiagnosisPublicResult([string]$Scenario, $Result) {
    Assert-DiagnosisKeys $Result @('status','data','changedAssets','warnings','errors','artifacts','proof','next')
    foreach ($key in 'changedAssets','warnings','artifacts') {
        if ($Result[$key] -isnot [array] -or $Result[$key].Count) { throw '只读诊断出现副作用、警告或 Artifact' }
    }
    $proof=$Result['proof']; Assert-DiagnosisKeys $proof @('algorithm','inputFingerprint','outputFingerprint','evidence')
    Assert-DiagnosisKeys $proof['evidence'] @()
    if ($proof['algorithm'] -cne 'sha256' -or $proof['inputFingerprint'] -cne '' -or $proof['outputFingerprint'] -cne '' -or
        $null -ne $Result['next']) { throw '诊断出现了契约外证明或自动操作' }
    $data=$Result['data']; Assert-DiagnosisKeys $data @('connection','console','steps')
    $connection=$data['connection']; Assert-DiagnosisKeys $connection @('state','connected','projectMatches')
    $isOffline=$Scenario -ceq 'offline'; $hasConsole=$Scenario -ceq 'official'
    $provider=if ($Scenario -ceq 'akio') { 'akio' } else { 'official' }
    $state=if ($isOffline) { 'not-found' } else { 'ready' }
    if ($connection['state'] -cne $state -or $connection['connected'] -isnot [bool] -or $connection['connected'] -ne !$isOffline -or
        ($isOffline -and $null -ne $connection['projectMatches']) -or
        (!$isOffline -and ($connection['projectMatches'] -isnot [bool] -or !$connection['projectMatches']))) { throw '连接观察、绑定或未知状态不符' }
    if ($hasConsole) {
        $console=$data['console']; Assert-DiagnosisKeys $console @('errors','warnings','logs','compilationFailed') @('compiling','sampleAgeMs')
        foreach ($key in 'errors','warnings','logs') {
            if ($console[$key] -isnot [long] -or $console[$key] -lt 0 -or $console[$key] -gt [int]::MaxValue) { throw 'Console 计数不符合公共契约' }
        }
        if (($null -ne $console['compilationFailed'] -and $console['compilationFailed'] -isnot [bool]) -or
            ($console.Contains('compiling') -and $console['compiling'] -isnot [bool]) -or
            ($console.Contains('sampleAgeMs') -and ($console['sampleAgeMs'] -isnot [long] -or $console['sampleAgeMs'] -lt 0))) { throw '无效 Console 编译采样' }
    } elseif ($null -ne $data['console']) { throw '未读到摘要时不得返回真实或伪造计数' }

    $expects=@(
        @{name='connection';attempt=$true;obtained=$true;status=$(if ($isOffline) {'failed'} else {'completed'});
          code=$(if ($isOffline) {'EDITOR_NOT_FOUND'} else {$null})},
        @{name='console';attempt=$hasConsole;obtained=$hasConsole;
          status=$(if ($hasConsole) {'completed'} elseif ($isOffline) {'failed'} else {'unsupported'});
          code=$(if ($isOffline) {'PRECONDITION_FAILED'} elseif (!$hasConsole) {'CAPABILITY_UNSUPPORTED'} else {$null})}
    )
    $steps=$data['steps']; $errors=$Result['errors']
    if ($steps -isnot [array] -or $steps.Count -ne 2 -or $errors -isnot [array]) { throw '诊断步数或错误列表不符' }
    $errorIndex=0
    for ($index=0; $index -lt $expects.Count; $index++) {
        $step=$steps[$index]; $expected=$expects[$index]
        Assert-DiagnosisKeys $step @('name','providerId','attempted','resultObtained','status','errors')
        if ($step['name'] -cne $expected.name -or $step['providerId'] -cne $provider -or $step['status'] -cne $expected.status -or
            $step['attempted'] -isnot [bool] -or $step['attempted'] -ne $expected.attempt -or
            $step['resultObtained'] -isnot [bool] -or $step['resultObtained'] -ne $expected.obtained -or $step['errors'] -isnot [array]) {
            throw '诊断步骤身份、实际尝试、观察结果或状态不符'
        }
        if ($expected.code) {
            if ($step['errors'].Count -ne 1 -or $errorIndex -ge $errors.Count) { throw '诊断缺少唯一预期步骤错误' }
            Assert-DiagnosisError $step['errors'][0] $expected.code $expected.name
            Assert-DiagnosisError $errors[$errorIndex] $expected.code $expected.name
            $errorIndex++
        } elseif ($step['errors'].Count) { throw '成功步骤出现非预期错误' }
    }
    if ($errorIndex -ne $errors.Count) { throw '外层出现多余错误' }
    [ordered]@{provider=$provider;connection=$state;projectMatches=$connection['projectMatches']; consoleStatus=$steps[1]['status'];
        connectionAttempted=$steps[0]['attempted']; connectionResultObtained=$steps[0]['resultObtained'];
        consoleAttempted=$steps[1]['attempted']; consoleResultObtained=$steps[1]['resultObtained'];
        consoleSample=$data['console']; errorCodes=@($errors | ForEach-Object { $_['code'] })}
}
