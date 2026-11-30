#requires -Version 7.0
<# 核对调用的两个入口确实共享同版产品程序集和目录，并用真实安装器验证项目级 Skill。只接受全新的 E 盘隔离案例，不连接 Editor。 #>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$CaseDirectory)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$casePath = [IO.Path]::GetFullPath($CaseDirectory)
$safeRoot = (Resolve-Path 'E:/AI/BDTools/M7TestArea').Path + [IO.Path]::DirectorySeparatorChar
if (!$casePath.StartsWith($safeRoot, [StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $casePath)) { throw '必须指定 M7TestArea 下尚不存在的新案例目录。' }
# 不允许已有父目录经 junction/symlink 重定向到原始项目或系统盘。
for ($dir = [IO.DirectoryInfo]::new($casePath).Parent; $dir; $dir = $dir.Parent) {
    if ($dir.Exists -and ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "拒绝重解析父目录：$dir" }
}
$cli = Join-Path $root 'src/BDTool.Cli/bin/Release/net10.0'
$mcp = Join-Path $root 'src/BDTool.Mcp/bin/Release/net10.0'

# 哈希一致证明本次比较的具体文件相同，不用程序集版本号代替字节核验。
function Get-MatchingHash([string[]]$Paths) {
    $hashes = @($Paths | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant() } | Sort-Object -Unique)
    if ($hashes.Count -ne 1) { throw "文件不一致：$($Paths -join ', ')" }
    $hashes[0]
}
$assemblies = [ordered]@{}
$cliNames = @(Get-ChildItem -LiteralPath $cli -Filter 'BDTool.*.dll' -File | Sort-Object Name | ForEach-Object Name)
$mcpNames = @(Get-ChildItem -LiteralPath $mcp -Filter 'BDTool.*.dll' -File | Sort-Object Name | ForEach-Object Name)
if (!$cliNames.Count -or !$mcpNames.Count -or (Compare-Object $cliNames $mcpNames)) { throw 'CLI/MCP 产品程序集集合不一致或为空。' }
foreach ($name in $cliNames) { $assemblies[$name] = Get-MatchingHash @("$cli/$name", "$mcp/$name") }
$catalog = Get-MatchingHash @("$root/catalog/operations.json", "$cli/catalog/operations.json", "$mcp/catalog/operations.json")
$null = New-Item -ItemType Directory -Path $casePath
$project = (New-Item -ItemType Directory -Path "$casePath/project").FullName
$installText = & dotnet "$cli/bdtool.dll" skills install --scope project --project $project --json
if ($LASTEXITCODE -ne 0) { throw "skills install 退出 $LASTEXITCODE" }
$install = ($installText -join "`n") | ConvertFrom-Json
$names = @('bdtool-overview', 'bdtool-unity-work')
if ($install.status -ne 'completed' -or $install.data.scope -ne 'project' -or @($install.data.conflicts).Count -or (Compare-Object $names @($install.data.skills.name))) { throw '安装范围或受管 Skill 集合不符合契约。' }
$docs = [ordered]@{}
foreach ($name in $names) {
    $dest = "$project/.agents/skills/$name"
    if (!(Test-Path -LiteralPath "$dest/.bdtool-managed" -PathType Leaf)) { throw "缺少受管标记：$name" }
    $source = (Resolve-Path "$root/skills/$name").Path
    foreach ($file in Get-ChildItem -LiteralPath $source -Recurse -File) {
        $rel = [IO.Path]::GetRelativePath($source, $file.FullName)
        $docs["$name/$($rel.Replace('\','/'))"] = Get-MatchingHash @($file.FullName, "$cli/skills/$name/$rel", "$dest/$rel")
    }
}
$receipt = [ordered]@{ revision = (& git -C $root rev-parse HEAD); catalogSha256 = $catalog; sharedAssemblies = $assemblies; installedDocuments = $docs; managedSkills = $names }
$receipt | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath "$casePath/build-install.json" -Encoding utf8NoBOM
Write-Output "通过：$($assemblies.Count) 个公共程序集，$($docs.Count) 份安装文件；收据 $casePath/build-install.json"
