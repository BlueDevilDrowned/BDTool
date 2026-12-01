#requires -Version 7.4

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. "$PSScriptRoot/OfficialDirectStatusSample.ps1"

# 所有响应、延迟和异常仅在进程内产生；handler 不实例化任何网络传输。
if (-not ('OfficialDirectStatusFake' -as [type])) {
    Add-Type -ReferencedAssemblies @('System.Net.Http', 'System.Net.Primitives', 'System.Runtime', 'System.IO', 'System.Threading') -TypeDefinition @"
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

public sealed class OfficialDirectStatusFake : HttpMessageHandler
{
    public readonly int Status;
    public readonly BodyStream Body;
    public string Mode = "normal";
    public string MediaType = "application/json";
    public long? Length;
    public int Sends;
    public bool RequestMatches;

    public OfficialDirectStatusFake(int status, byte[] body)
    {
        Status = status;
        Body = new BodyStream(body);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Sends++;
        RequestMatches = request.Method == HttpMethod.Get && request.Content == null &&
            request.RequestUri.AbsoluteUri == "http://127.0.0.1:49231/api/editor_status" &&
            request.Version == new Version(1, 1) && request.VersionPolicy == HttpVersionPolicy.RequestVersionExact &&
            request.Headers.Authorization?.Scheme == "Bearer" && request.Headers.Authorization?.Parameter == "offline-token=";
        if (Mode == "delay-headers") await Task.Delay(Timeout.Infinite, token);
        if (Mode == "foreign-cancel") throw new OperationCanceledException("private-synthetic-detail");
        if (Mode == "connection-error") throw new HttpRequestException(HttpRequestError.ConnectionError, "private-synthetic-detail", null, null);
        if (Mode == "invalid-http") throw new HttpRequestException(HttpRequestError.InvalidResponse, "private-synthetic-detail", null, null);
        var response = new HttpResponseMessage((HttpStatusCode)Status) { Content = new StreamContent(Body) };
        if (!String.IsNullOrEmpty(MediaType)) response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaType);
        if (Length != null) response.Content.Headers.ContentLength = Length;
        if (Status == 302) response.Headers.Location = new Uri("http://different.invalid/forbidden");
        return response;
    }

    // 模拟未声明长度的正文，并记录读取字节数和取消是否进入实际读取阶段。
    public sealed class BodyStream : MemoryStream
    {
        public int ReadCalls;
        public int BytesRead;
        public bool Delay;
        public bool Fail;
        public BodyStream(byte[] body) : base(body, false) { }
        public override bool CanSeek => false;
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token)
        {
            ReadCalls++;
            if (Delay) await Task.Delay(Timeout.Infinite, token);
            if (Fail) throw new IOException("private-synthetic-detail");
            token.ThrowIfCancellationRequested();
            int read = base.Read(buffer, offset, Math.Min(count, 4096));
            BytesRead += read;
            return read;
        }
    }
}
"@
}

# 断言失败时只显示测试名和失败点，不回显测试载荷或凭据。
function Confirm-OfflineStatusFact([bool]$Condition, [string]$Case, [string]$Check) {
    if (!$Condition) { throw "离线测试失败：$Case / $Check" }
}

# 对每个场景验证三个安全字段、传输请求的形状和前后断言的真实调用顺序。
function Test-OfflineStatusCase([string]$Name, [string]$Kind, $HttpStatus, [hashtable]$Fixture = @{}) {
    $wireStatus = $Fixture['wireStatus'] ?? $HttpStatus ?? 200
    $body = $Fixture['bytes'] ?? [Text.Encoding]::UTF8.GetBytes($Fixture['body'] ?? '{"compiling":false}')
    $fake = [OfficialDirectStatusFake]::new($wireStatus, $body)
    $fake.Mode = $Fixture['mode'] ?? 'normal'
    if ($Fixture.ContainsKey('media')) { $fake.MediaType = $Fixture['media'] }
    if ($Fixture.ContainsKey('length')) { $fake.Length = $Fixture['length'] }
    $fake.Body.Delay = $Fixture['delayBody'] -eq $true
    $fake.Body.Fail = $Fixture['failBody'] -eq $true
    $bindingCalls = [Collections.Generic.List[int]]::new()
    try {
        $sample = Invoke-OfficialDirectStatusCore 49231 {
            $bindingCalls.Add($fake.Sends)
            if ($Fixture['failBindingAt'] -eq $bindingCalls.Count) { throw 'private-synthetic-detail' }
        } ($Fixture['deadline'] ?? 5000) $testToken $fake

        Confirm-OfflineStatusFact ($sample.Count -eq 3 -and ($sample.Keys -join ',') -ceq 'kind,httpStatus,compiling') $Name '仅安全字段'
        Confirm-OfflineStatusFact ($sample.kind -ceq $Kind) $Name "kind（期望 $Kind；得到 $($sample.kind)）"
        Confirm-OfflineStatusFact ($HttpStatus -eq $sample.httpStatus) $Name 'httpStatus'
        if ($Kind -ceq 'status') {
            Confirm-OfflineStatusFact ($sample.compiling -is [bool] -and $sample.compiling -eq ($Fixture['compiling'] ?? $false)) $Name '保留真实布尔'
        } else { Confirm-OfflineStatusFact ($null -eq $sample.compiling) $Name '非成功不保留 compiling' }
        if ($Fixture['failBindingAt'] -eq 1) {
            Confirm-OfflineStatusFact ($fake.Sends -eq 0 -and ($bindingCalls -join ',') -ceq '0') $Name '前置失败未发送'
        } else {
            Confirm-OfflineStatusFact ($fake.Sends -eq 1 -and $fake.RequestMatches -and ($bindingCalls -join ',') -ceq '0,1') $Name 'GET/固定 URI/Bearer/前后复验'
        }
        if ($Fixture.ContainsKey('bytesRead')) {
            Confirm-OfflineStatusFact ($fake.Body.BytesRead -eq $Fixture['bytesRead']) $Name '读取字节上限'
        }
        if ($Fixture['delayBody'] -or $Fixture['failBody']) {
            Confirm-OfflineStatusFact ($fake.Body.ReadCalls -eq 1) $Name '在正文阶段触发失败'
        }
        $script:caseCount++
    } finally { $fake.Dispose() }
}

$caseCount = 0
$testToken = ConvertTo-SecureString 'offline-token=' -AsPlainText -Force
try {
    # 只检查公开入口参数与默认 handler 属性；构造及释放 handler 不发送请求。
    $parameters = (Get-Command Invoke-OfficialDirectStatusSample).Parameters
    Confirm-OfflineStatusFact (!$parameters.ContainsKey('Uri') -and !$parameters.ContainsKey('Url') -and
        !$parameters.ContainsKey('Handler') -and $parameters.BearerToken.ParameterType -eq [securestring]) 'public' '无网络接缝或 URI 参数'
    $handler = New-OfficialDirectStatusHandler
    try {
        Confirm-OfflineStatusFact (!$handler.UseProxy -and !$handler.AllowAutoRedirect -and !$handler.UseCookies -and
            $handler.AutomaticDecompression -eq [Net.DecompressionMethods]::None -and $handler.MaxResponseHeadersLength -eq 16 -and
            $handler.MaxResponseDrainSize -eq 0 -and $handler.ResponseDrainTimeout -eq [TimeSpan]::Zero) 'production handler' '网络与读取约束'
    } finally { $handler.Dispose() }

    $signature = '{"message":null,"error":"Editor Status Error","errorDetails":"Failed to get editor status: Main thread operation timed out after 60000ms","executedAt":"2026-12-01T00:00:00Z"}'
    Test-OfflineStatusCase 'boolean true' status 200 @{ body = '{"compiling":true,"projectPath":"private-synthetic-detail"}'; compiling = $true }
    Test-OfflineStatusCase 'boolean false' status 200 @{ media = 'application/json; charset="UTF-8"' }
    Test-OfflineStatusCase 'real dispatcher signature' dispatcher_timeout 400 @{ body = $signature }
    Test-OfflineStatusCase 'wrong duration' http_error 400 @{ body = $signature.Replace('60000ms','5000ms') }
    Test-OfflineStatusCase 'substring is not a signature' http_error 400 @{ body = $signature.Replace('60000ms','60000ms (spoof)') }
    Test-OfflineStatusCase 'wrong error' http_error 400 @{ body = $signature.Replace('Editor Status Error','Bad Request') }
    Test-OfflineStatusCase 'missing error' http_error 400 @{ body = '{"errorDetails":"Failed to get editor status: Main thread operation timed out after 60000ms"}' }
    Test-OfflineStatusCase 'duplicate error' http_error 400 @{ body = $signature.Replace('"message":null','"error":"Editor Status Error"') }
    Test-OfflineStatusCase 'status code required for timeout' protocol_error 200 @{ body = $signature }
    Test-OfflineStatusCase 'auth rejected' http_error 401 @{ body = $signature; bytesRead = 0 }
    Test-OfflineStatusCase 'redirect not followed' http_error 302 @{ body = $signature; bytesRead = 0 }
    Test-OfflineStatusCase 'generic 400 with non-JSON' http_error 400 @{ media = 'text/html'; body = $signature; bytesRead = 0 }
    Test-OfflineStatusCase 'unexpected server error' http_error 500 @{ bytesRead = 0 }
    Test-OfflineStatusCase 'malformed 400 JSON' http_error 400 @{ body = '{' }
    foreach ($invalid in '{}', '{"Compiling":true}', '{"compiling":null}', '{"compiling":"true"}', '{"compiling":1}',
        '{"data":{"compiling":true}}', '[{"compiling":true}]', '{"compiling":true,"compiling":false}', '{"compiling":', '') {
        Test-OfflineStatusCase 'invalid 200 shape' protocol_error 200 @{ body = $invalid }
    }
    Test-OfflineStatusCase 'invalid UTF-8' protocol_error 200 @{
        bytes = [Text.Encoding]::UTF8.GetBytes('{"compiling":true,"ignored":"') + [byte]0xff + [byte[]](34, 125)
    }
    Test-OfflineStatusCase 'invalid escaped key' protocol_error 200 @{ body = '{"\uD800":0,"compiling":true}' }
    Test-OfflineStatusCase 'invalid escaped error details' http_error 400 @{ body = $signature.Replace('60000ms','\uD800') }
    Test-OfflineStatusCase 'missing media type' protocol_error 200 @{ media = $null; bytesRead = 0 }
    Test-OfflineStatusCase 'wrong media' protocol_error 200 @{ media = 'text/plain'; bytesRead = 0 }
    Test-OfflineStatusCase 'wrong charset' protocol_error 200 @{ media = 'application/json; charset=utf-16'; bytesRead = 0 }
    Test-OfflineStatusCase 'declared oversize' protocol_error 200 @{ length = 64KB + 1; bytesRead = 0 }
    $json = '{"compiling":false}'
    Test-OfflineStatusCase 'at stream limit' status 200 @{ body = $json.PadRight(64KB); bytesRead = 64KB }
    Test-OfflineStatusCase 'stream oversize' protocol_error 200 @{ body = $json.PadRight(65KB); bytesRead = 64KB + 1 }
    Test-OfflineStatusCase 'header deadline' client_deadline $null @{ deadline = 300; mode = 'delay-headers'; bytesRead = 0 }
    Test-OfflineStatusCase 'body deadline' client_deadline 200 @{ deadline = 300; delayBody = $true }
    Test-OfflineStatusCase 'unrelated cancellation' transport_error $null @{ mode = 'foreign-cancel' }
    Test-OfflineStatusCase 'connection error' transport_error $null @{ mode = 'connection-error' }
    Test-OfflineStatusCase 'invalid HTTP' protocol_error $null @{ mode = 'invalid-http' }
    Test-OfflineStatusCase 'failed body read' transport_error 200 @{ failBody = $true }
    Test-OfflineStatusCase 'pre-binding failure' binding_error $null @{ failBindingAt = 1 }
    Test-OfflineStatusCase 'post-binding failure supersedes 200' binding_error $null @{ failBindingAt = 2 }
    Test-OfflineStatusCase 'post-binding failure supersedes 400' binding_error $null @{ wireStatus = 400; body = $signature; failBindingAt = 2 }
    Test-OfflineStatusCase 'post-binding failure supersedes deadline' binding_error $null @{ deadline = 300; mode = 'delay-headers'; failBindingAt = 2 }
} finally { $testToken.Dispose() }

Write-Output "PASS: $caseCount offline classification cases; no socket opened."
