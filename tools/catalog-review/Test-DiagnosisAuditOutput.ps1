#requires -Version 7.5
# 合成审计与即时结果只校验关联层；完整业务形状由调用方的公共结果检查先验收。
$ErrorActionPreference='Stop'; Set-StrictMode -Version Latest
. "$PSScriptRoot/IsolatedEditorDiagnosisChecks.ps1"
$wire=Read-JsonObject '{"status":"partial","errors":[{"code":"FIRST"},{"code":"SECOND"}],"data":{"console":null}}'
$reordered='{"errors":[{"code":"FIRST"},{"code":"SECOND"}],"data":{"console":null},"status":"partial"}'
$record=@{output=@{artifact=$null;previewJson=$reordered};error=@{code='FIRST'}}
Assert-DiagnosisAuditOutput $record $wire
$ok=Read-JsonObject '{"status":"completed","errors":[]}'
Assert-DiagnosisAuditOutput @{output=@{previewJson='{"errors":[],"status":"completed"}'};error=$null} $ok
# 即使 status、source 都看似正确，历史摘要里的值、错误顺序和首错也必须与这次响应一致。
$cases=@(
    @{preview=$reordered.Replace('null','false');error=@{code='FIRST'}}
    @{preview=$reordered.Replace('FIRST','SWAP').Replace('SECOND','FIRST').Replace('SWAP','SECOND');error=@{code='FIRST'}}
    @{preview=$reordered;error=@{code='SECOND'}}
    @{preview=$reordered.Replace('"status":','"status":"partial","status":');error=@{code='FIRST'}}
    @{preview=$reordered;error=@{code='FIRST'};artifact='synthetic-ref'}
)
foreach ($case in $cases) {
    $invalid=@{output=@{previewJson=$case.preview;artifact=$case['artifact']};error=$case.error}
    $rejected=$false; try { Assert-DiagnosisAuditOutput $invalid $wire } catch { $rejected=$true }
    if (!$rejected) { throw '诊断审计接受了不匹配的合成记录' }
}
'PASS: 2 matching outputs, 5 rejected audit mismatches (synthetic, no hosts).'
