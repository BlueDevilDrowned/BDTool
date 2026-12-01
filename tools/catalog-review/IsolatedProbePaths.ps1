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
