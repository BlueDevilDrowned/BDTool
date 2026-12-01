# 仅用于隔离测试启动器：禁止目录链或本地包内的重解析点。
function Assert-PlainPath([string]$Path) {
    $item=Get-Item -LiteralPath $Path -Force
    while ($null -ne $item) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {throw 'Unexpected reparse point'}
        if ($item -is [IO.FileInfo]) {$item=$item.Directory} else {$item=$item.Parent}
    }
}
# 本地 UPM 包会由 Unity 递归读取；不允许包内链接把导入带出隔离区。
function Assert-PlainPackage([string]$Path) {
    Assert-PlainPath $Path
    $stack=[Collections.Generic.Stack[string]]::new(); $stack.Push($Path)
    while($stack.Count) {
        foreach($item in [IO.DirectoryInfo]::new($stack.Pop()).EnumerateFileSystemInfos()) {
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Reparse entry in a local UPM package'}
            if($item -is [IO.DirectoryInfo]){$stack.Push($item.FullName)}
        }
    }
}

# 诊断门禁逐段检查 E 盘测试区；必须在访问子项前拒绝 junction、符号链接和非规范写法。
function Assert-IsolatedProbePath([string]$Path, [switch]$File) {
    $full = [IO.Path]::GetFullPath($Path)
    $area = 'E:\AI\BDTools\M7TestArea'
    if ($full -ine $Path.Replace('/', '\') -or $full -match '[. ](?:\\|\z)' -or
        ($full -ine $area -and !$full.StartsWith("$area\", [StringComparison]::OrdinalIgnoreCase))) {
        throw '仅接受 E 盘测试区的规范绝对路径'
    }
    $parts = $full.Substring(3).Split('\'); $current = $full.Substring(0,3)
    for ($i=-1; $i -lt $parts.Count; $i++) {
        if ($i -ge 0) { $current = [IO.Path]::Combine($current,$parts[$i]) }
        $attr = [IO.File]::GetAttributes($current)
        $isDir = [bool]($attr -band [IO.FileAttributes]::Directory)
        if (($attr -band [IO.FileAttributes]::ReparsePoint) -or $isDir -ne !($File -and $i -eq $parts.Count-1)) {
            throw 'E 盘测试区含重解析点或非预期文件类型'
        }
    }
}

# 只比较导入后的持久文件；Activity 在每次调用中独立验证，其余 .bdtool 内容仍计入清单。
function Get-ProjectInventory([string]$Project) {
    Assert-IsolatedProbePath $Project
    $stack=[Collections.Generic.Stack[string]]::new(); $stack.Push($Project)
    while ($stack.Count) {
        foreach ($item in [IO.DirectoryInfo]::new($stack.Pop()).EnumerateFileSystemInfos()) {
            $relative=[IO.Path]::GetRelativePath($Project,$item.FullName).Replace('\','/')
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw '工程清单含重解析点' }
            # Unity/ 是本机批处理启动后生成的缓存/许可目录，不读取其中私有内容。
            if ($item -is [IO.DirectoryInfo]) {
                if ($relative -cnotin @('Library','Temp','Logs','Unity','.bdtool/state/activity')) { $stack.Push($item.FullName) }
            } else { $relative + '|' + (Get-FileHash -Algorithm SHA256 -LiteralPath $item.FullName).Hash }
        }
    }
}
