# 仅校验本轮合成工程的一条外置输出；不把引用、摘要路径或正文带进窗口验收收据。
function Assert-DesktopExternalOutput($Project, $Run, [string]$Id, $History, $Result) {
    Confirm-Session ($Id -cmatch '\A[0-9a-f]{32}\z' -and $History -is [Collections.IDictionary] -and
        $History['activityId'] -is [string] -and $History['activityId'] -ceq $Id -and
        $History['traceId'] -is [string] -and $History['traceId'] -ceq $Id) '外置输出未绑定本次关联号'
    Confirm-Session ($Result -is [Collections.IDictionary]) '外置输出缺少即时结果对象'
    $output = $History['output']
    Confirm-Session ($output -is [Collections.IDictionary] -and $output['artifact'] -is [Collections.IDictionary] -and
        $output['previewJson'] -is [string]) '历史记录缺少外置输出引用或预览'

    $leaf = "$Id-output.json"
    $relativePath = ".bdtool/artifacts/$leaf"
    $limit = 1MB
    $reference = $output['artifact']
    $size = $reference['sizeBytes']
    $sha = $reference['sha256']
    Confirm-Session ($reference['relativePath'] -is [string] -and $reference['relativePath'] -ceq $relativePath -and
        $reference['fileName'] -is [string] -and $reference['fileName'] -ceq $leaf -and
        $reference['contentType'] -is [string] -and $reference['contentType'] -ceq 'application/json' -and
        ($size -is [long] -or $size -is [int]) -and
        $size -gt 0 -and $size -le $limit -and $sha -is [string] -and $sha -cmatch '\A[0-9a-f]{64}\z') '外置输出引用格式或大小不符'
    try { $preview = Read-JsonObject $output['previewJson'] }
    catch { throw '外置输出预览不是唯一 JSON 对象' }
    Confirm-Session ($preview.Count -eq 5 -and $preview['$artifact'] -is [string] -and $preview['$artifact'] -ceq 'required' -and
        $preview['kind'] -is [string] -and $preview['kind'] -ceq 'output' -and
        $preview['bytes'] -is [long] -and $preview['bytes'] -eq $size -and
        $preview['sha256'] -is [string] -and $preview['sha256'] -ceq $sha -and
        $preview['originalBytes'] -is [long] -and $preview['originalBytes'] -gt 64KB) '外置输出预览与历史引用不符'

    Assert-IsolatedProbePath $Run
    Assert-IsolatedProbePath $Project
    $runRoot = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Run))
    $projectRoot = [IO.Path]::GetFullPath($Project)
    Confirm-Session ($projectRoot.StartsWith("$runRoot\", [StringComparison]::OrdinalIgnoreCase)) '外置输出工程不在本轮隔离目录内'

    # 文件系统路径始终由已校验的根和固定叶名构造，业务 JSON 里的路径不用于打开文件。
    # 先断定长度再分配；同一只读句柄内读取并计算整份字节，不能把 IO 错误当成缺失。
    function Measure-DesktopExternalOutput([string]$Root) {
        $directory = Join-Path $Root '.bdtool/artifacts'
        Assert-IsolatedProbePath $directory
        $path = Join-Path $directory $leaf
        try { $null = [IO.File]::GetAttributes($path) }
        catch [IO.FileNotFoundException] { return @{ state='missing' } }
        catch { throw '无法检查外置输出文件' }
        Assert-IsolatedProbePath $path -File
        try {
            $stream = [IO.File]::Open($path, 'Open', 'Read', 'Read')
            try {
                if ($stream.Length -ne $size) { return @{ state='length-mismatch' } }
                $bytes = [byte[]]::new([int]$size)
                $stream.ReadExactly($bytes, 0, $bytes.Length)
                if ($stream.Length -ne $size) { return @{ state='length-mismatch' } }
            } finally { $stream.Dispose() }
        } catch { throw '无法完整读取外置输出文件' }
        $actualSha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
        $state = if ($actualSha -ieq $sha) { 'match' } else { 'sha-mismatch' }
        return @{ state=$state; bytes=$bytes }
    }

    $original = Measure-DesktopExternalOutput $projectRoot
    Confirm-Session ($original.state -ceq 'match') '外置输出原件长度或 SHA-256 不符'
    try {
        $text = [Text.UTF8Encoding]::new($false, $true).GetString($original.bytes)
        $null = Read-JsonObject $text # 拒绝重复字段；比较同时要求正常 JSON 语法与完整对象。
        $archiveNode = [Text.Json.Nodes.JsonNode]::Parse($text)
        $resultJson = ConvertTo-Json -InputObject $Result -Depth 64 -Compress -WarningAction Stop -ErrorAction Stop
        $resultNode = [Text.Json.Nodes.JsonNode]::Parse($resultJson)
        $sameResult = [Text.Json.Nodes.JsonNode]::DeepEquals($archiveNode, $resultNode)
    } catch { throw '无法对外置输出和即时结果作完整 JSON 比较' }
    Confirm-Session $sameResult '外置输出 JSON 与同次 MCP 即时结果不符'

    # 反例只落到新建的镜像，使用同一比较路径；完成后移除副本，不覆盖工程中的任何文件。
    $copyRoot = Join-Path $runRoot ('external-output-copy-' + [guid]::NewGuid().ToString('N'))
    $copyState = Join-Path $copyRoot '.bdtool'
    $copyDirectory = Join-Path $copyState 'artifacts'
    $copyPath = Join-Path $copyDirectory $leaf
    $copyCreated = $false
    $null = New-Item -ItemType Directory -Path $copyRoot -ErrorAction Stop
    try {
        Assert-IsolatedProbePath $copyRoot
        $null = [IO.Directory]::CreateDirectory($copyDirectory)
        Confirm-Session ((Measure-DesktopExternalOutput $copyRoot).state -ceq 'missing') '外置输出缺失副本未归类为 missing'

        $copy = [IO.File]::Open($copyPath, 'CreateNew', 'Write', 'None')
        $copyCreated = $true
        try { $copy.Write($original.bytes, 0, $original.bytes.Length) }
        finally { $copy.Dispose() }
        Confirm-Session ((Measure-DesktopExternalOutput $copyRoot).state -ceq 'match') '外置输出副本基线不匹配'

        Assert-IsolatedProbePath $copyPath -File
        $copy = [IO.File]::Open($copyPath, 'Open', 'ReadWrite', 'None')
        try {
            $first = $copy.ReadByte()
            Confirm-Session ($first -ge 0) '外置输出副本没有可修改字节'
            $copy.Position = 0
            $copy.WriteByte([byte]($first -bxor 1))
        } finally { $copy.Dispose() }
        $changed = Measure-DesktopExternalOutput $copyRoot
        Confirm-Session ($changed.state -ceq 'sha-mismatch' -and $changed.bytes.LongLength -eq $size) '外置输出同长修改未归类为 SHA-256 不符'
    } finally {
        if ($copyCreated) {
            Assert-IsolatedProbePath $copyPath -File
            [IO.File]::Delete($copyPath)
        }
        foreach ($directory in $copyDirectory,$copyState,$copyRoot) {
            if ([IO.Directory]::Exists($directory)) {
                Assert-IsolatedProbePath $directory
                [IO.Directory]::Delete($directory)
            }
        }
    }
    Confirm-Session ((Measure-DesktopExternalOutput $projectRoot).state -ceq 'match') '外置输出原件在副本验收后不匹配'
    return @{ bytes=$original.bytes.LongLength; match=$true; missingCopy=$true; sameLengthMismatch=$true }
}
