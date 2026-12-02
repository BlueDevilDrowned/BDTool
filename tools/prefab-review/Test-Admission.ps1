#requires -Version 7.4
[CmdletBinding()]
param([string]$PrefabPath = (Join-Path $PSScriptRoot 'fixture/target.prefab'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$area = 'E:/AI/BDTools/M7TestArea'
$run = Join-Path $area ('m11-7-admission-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $run
$savedTemp, $savedTmp, $savedTmpDir = $env:TEMP, $env:TMP, $env:TMPDIR
$env:TEMP = $env:TMP = $env:TMPDIR = $run
$results = [Collections.Generic.List[object]]::new()
$sources = @()
$baselineHash = $null
$fatal = $null
$exitCode = 1

# 用 Latin1 作字节到字符的一一映射，仅定位两个 ASCII 边界；不解码、规范化或重新序列化候选。
function Assert-CandidateBytes([byte[]]$Bytes, [byte[]]$Candidate) {
    if ($null -eq $Candidate -or [object]::ReferenceEquals($Bytes, $Candidate)) { throw '候选为空或与输入共用数组' }
    $view = [Text.Encoding]::Latin1.GetString($Bytes)
    $eol = if ($view.Contains("`r`n")) { "`r`n" } else { "`n" }
    $slot = "  - component: {fileID: $colliderId}$eol"
    $header = "--- !u!65 &$colliderId$eol"
    $a = $view.IndexOf($slot, [StringComparison]::Ordinal)
    $b = $view.IndexOf($header, [StringComparison]::Ordinal)
    if ($a -lt 0 -or $b -lt ($a + $slot.Length) -or
        $view.LastIndexOf($slot, [StringComparison]::Ordinal) -ne $a -or
        $view.LastIndexOf($header, [StringComparison]::Ordinal) -ne $b) { throw '基线差异边界不唯一' }
    $expected = $view.Substring(0, $a) + $view.Substring($a + $slot.Length, $b - $a - $slot.Length)
    if (![string]::Equals($expected, [Text.Encoding]::Latin1.GetString($Candidate), [StringComparison]::Ordinal)) {
        throw '候选逐字节差异不是且仅是根槽位行与尾部 BoxCollider 文档'
    }
}

# 只将准入层的 InvalidDataException 算作预期拒绝；编译、反射、旧守卫或测试自身的错误不能冒充通过。
function Invoke-Case([string]$Name, [bool]$Accept, [byte[]]$Bytes,
    [string]$Root = $rootId, [string]$Transform = $transformId, [string]$Collider = $colliderId) {
    $before = [Convert]::ToBase64String($Bytes)
    $errorText = $null
    $rejected = $false
    $candidate = $null
    try {
        try { $candidate = $invoke.Invoke($Bytes, $Root, $Transform, $Collider) }
        catch {
            $exc = $_.Exception
            while ($exc -is [System.Management.Automation.MethodInvocationException] -or
                   $exc -is [Reflection.TargetInvocationException]) { $exc = $exc.InnerException }
            if ($exc -isnot [IO.InvalidDataException]) { throw }
            $rejected = $true
        }
        if ($Accept -eq $rejected) { throw "准入结果不符合预期：拒绝=$rejected" }
        if ($Accept) { Assert-CandidateBytes $Bytes $candidate }
    } catch { $errorText = $_.Exception.Message }
    if ($before -cne [Convert]::ToBase64String($Bytes)) { $errorText = "输入数组被修改；$errorText" }
    $results.Add([ordered]@{ name=$Name; expect=if ($Accept) {'accept'} else {'reject'}; passed=($null -eq $errorText); error=$errorText })
}

# 每次只替换基线中唯一命中的片段；样本漂移不能退化成未变异的伪反例。
function Change([string]$Old, [string]$New) {
    $at = $lf.IndexOf($Old, [StringComparison]::Ordinal)
    if ($at -lt 0 -or $at -ne $lf.LastIndexOf($Old, [StringComparison]::Ordinal) -or $Old -ceq $New) {
        throw "基线不含唯一的预期变异位置：$Old"
    }
    return $lf.Replace($Old, $New)
}

try {
    $PrefabPath = (Resolve-Path -LiteralPath $PrefabPath).ProviderPath
    $repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
    $editor = Join-Path $repo 'unity/com.bdtool.ai-core/Editor'
    $paths = @(
        (Join-Path $PSScriptRoot 'Editor/ReviewPrefabAdmission.cs')
        (Join-Path $editor 'UnityCoreException.cs')
        (Join-Path $editor 'Services/PrefabPatchInputValidation.cs')
        (Join-Path $editor 'Services/PrefabRootPatchDiskGuard.cs')
        (Join-Path $editor 'Services/PrefabComponentAddDiskGuard.cs')
    )
    $sources = @(Get-FileHash -LiteralPath $paths | Select-Object Path,Hash)
    $compiled = @(Add-Type -LiteralPath $paths -PassThru)
    $type = $compiled[0].Assembly.GetType('BDTool.PrefabReview.ReviewPrefabAdmission', $true)
    $method = $type.GetMethod('Candidate', [Reflection.BindingFlags]'Static,NonPublic')
    $invoke = $method.CreateDelegate([Func[byte[],string,string,string,byte[]]])

    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    $original = [IO.File]::ReadAllBytes($PrefabPath)
    $baselineHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($original))
    $lf = $utf8.GetString($original).Replace("`r`n", "`n")
    $rootId, $transformId, $colliderId = foreach ($kind in '1','4','65') {
        $matchesForKind = [regex]::Matches($lf, "(?m)^--- !u!$kind &(-?[0-9]+)$")
        if ($matchesForKind.Count -ne 1) { throw "基线没有唯一的 !u!$kind 文档" }
        $matchesForKind[0].Groups[1].Value
    }
    Invoke-Case 'archived-original' $true $original
    Invoke-Case 'LF' $true ($utf8.GetBytes($lf))
    Invoke-Case 'CRLF' $true ($utf8.GetBytes($lf.Replace("`n", "`r`n")))
    $nameLine = [regex]::Match($lf, '(?m)^  m_Name: .+$').Value
    if (!$nameLine) { throw '基线没有根名称' }
    $position = '  m_LocalPosition: {x: 0, y: 0, z: 0}'
    Invoke-Case 'multibyte-name' $true ($utf8.GetBytes((Change $nameLine '  m_Name: 审查目标_2')))
    Invoke-Case 'inactive' $true ($utf8.GetBytes((Change '  m_IsActive: 1' '  m_IsActive: 0')))
    Invoke-Case 'finite-transform' $true ($utf8.GetBytes((Change $position '  m_LocalPosition: {x: -1.25, y: 2e-3, z: 0}')))

    Invoke-Case 'UTF8-BOM' $false ([byte[]](@(0xef,0xbb,0xbf) + $original))
    $badUtf8 = [byte[]]$original.Clone(); $badUtf8[2] = 0xff
    Invoke-Case 'invalid-UTF8' $false $badUtf8
    Invoke-Case 'mixed-newlines' $false ($utf8.GetBytes((Change "%YAML 1.1`n" "%YAML 1.1`r`n")))
    Invoke-Case 'bare-CR' $false ($utf8.GetBytes($lf.Replace("`n", "`r")))
    Invoke-Case 'missing-final-LF' $false ($utf8.GetBytes($lf.TrimEnd("`n")))
    Invoke-Case 'extra-document' $false ($utf8.GetBytes($lf + "--- !u!114 &42`nMonoBehaviour:`n"))
    foreach ($v in @(
        @('unknown-field','  m_Layer: 0',"  m_Layer: 0`n  m_Unknown: 0"),
        @('external-reference','  m_Icon: {fileID: 0}','  m_Icon: {fileID: 42, guid: 0123456789abcdef0123456789abcdef, type: 3}'),
        @('hidden-collider',"BoxCollider:`n  m_ObjectHideFlags: 0","BoxCollider:`n  m_ObjectHideFlags: 1"),
        @('wrong-owner',"  m_GameObject: {fileID: $rootId}`n  m_Material:","  m_GameObject: {fileID: $transformId}`n  m_Material:"),
        @('wrong-slot',"  - component: {fileID: $colliderId}","  - component: {fileID: $transformId}"),
        @('nested','  m_Children: []',"  m_Children: [{fileID: $rootId}]"),
        @('custom-tag','  m_TagString: Untagged','  m_TagString: Enemy'),
        @('YAML-alias',$nameLine,'  m_Name: *alias'),
        @('YAML-boolean',$nameLine,'  m_Name: yes'),
        @('nondefault-collider','  m_IsTrigger: 0','  m_IsTrigger: 1'),
        @('NaN',$position,'  m_LocalPosition: {x: NaN, y: 0, z: 0}'),
        @('float-overflow',$position,'  m_LocalPosition: {x: 1e99, y: 0, z: 0}'),
        @('wrong-axis',$position,'  m_LocalPosition: {x: 0, x: 0, z: 0}')
    )) { Invoke-Case $v[0] $false ($utf8.GetBytes((Change $v[1] $v[2]))) }
    Invoke-Case 'wrong-root-anchor' $false $original '-42'
    Invoke-Case 'wrong-transform-anchor' $false $original $rootId '-42'
    Invoke-Case 'wrong-collider-anchor' $false $original $rootId $transformId '-42'
    Invoke-Case 'duplicate-ID' $false $original $rootId $rootId $colliderId
    Invoke-Case 'zero-ID' $false $original '0'
    Invoke-Case 'noncanonical-ID' $false $original "0$rootId"
    Invoke-Case 'Int64-overflow' $false $original '9223372036854775808'
    Invoke-Case 'empty' $false ([byte[]]::new(0))
    Invoke-Case 'oversize' $false ([byte[]]::new(4097))
    if ((Get-FileHash -LiteralPath $PrefabPath).Hash -cne $baselineHash) { throw '磁盘基线摘要变化' }
    if (@($results | Where-Object { !$_.passed }).Count -eq 0) { $exitCode = 0 }
} catch { $fatal = $_.ToString() }
finally {
    $env:TEMP, $env:TMP, $env:TMPDIR = $savedTemp, $savedTmp, $savedTmpDir
}

$report = [ordered]@{ exitCode=$exitCode; fatal=$fatal; prefab=$PrefabPath; sha256=$baselineHash;
    scriptSha256=(Get-FileHash -LiteralPath $PSCommandPath).Hash; sources=$sources;
    powershell=$PSVersionTable.PSVersion.ToString(); dotnet=[Environment]::Version.ToString(); cases=$results }
$report | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run 'report.json') -Encoding utf8NoBOM
$passed = @($results | Where-Object { $_.passed }).Count
Write-Output "Admission: $passed/$($results.Count) passed; exit=$exitCode; report=$run/report.json"
if ($fatal) { [Console]::Error.WriteLine($fatal) }
exit $exitCode
