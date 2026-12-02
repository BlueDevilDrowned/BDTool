#requires -Version 7.4

# 候选 Official 读通道：在进程内构造专用传输，不继承系统代理、重定向、Cookie 或解压设置。
function New-OfficialDirectStatusHandler {
    $handler = [Net.Http.SocketsHttpHandler]::new()
    $handler.UseProxy = $false
    $handler.AllowAutoRedirect = $false
    $handler.UseCookies = $false
    $handler.AutomaticDecompression = [Net.DecompressionMethods]::None
    $handler.MaxResponseHeadersLength = 16 # KiB
    # Dispose 不得为重用连接而在预算之外继续排空未经检查的正文。
    $handler.MaxResponseDrainSize = 0
    $handler.ResponseDrainTimeout = [TimeSpan]::Zero
    $handler
}

# 只投影用于分类的顶层字段；拒绝重复属性及隐式类型转换，不保留正文或未投影字段。
function Set-OfficialDirectStatusFromJson([Collections.IDictionary]$Sample, [ReadOnlyMemory[byte]]$Utf8) {
    $doc = $null
    try {
        $doc = [Text.Json.JsonDocument]::Parse($Utf8)
        if ($doc.RootElement.ValueKind -ne [Text.Json.JsonValueKind]::Object) { return }
        $fields = [Collections.Generic.Dictionary[string, Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
        foreach ($property in $doc.RootElement.EnumerateObject()) {
            $key = $property.Name
            # PowerShell 的属性读取可能把延迟解码异常变为 null；不能将其强转为空名称。
            if ($null -eq $key -or !$fields.TryAdd($key, $property.Value)) { return }
        }

        if ($Sample.httpStatus -eq 200) {
            if ($fields.ContainsKey('compiling') -and $fields['compiling'].ValueKind -in @(
                    [Text.Json.JsonValueKind]::True, [Text.Json.JsonValueKind]::False)) {
                $Sample.compiling = $fields['compiling'].GetBoolean()
                $Sample.kind = 'status'
            }
        } elseif ($fields.ContainsKey('error') -and $fields.ContainsKey('errorDetails') -and
            $fields['error'].ValueKind -eq [Text.Json.JsonValueKind]::String -and
            $fields['errorDetails'].ValueKind -eq [Text.Json.JsonValueKind]::String -and
            $fields['error'].GetString() -ceq 'Editor Status Error' -and
            $fields['errorDetails'].GetString() -ceq 'Failed to get editor status: Main thread operation timed out after 60000ms') {
            # 必须是该 package 的完整签名：路由包装 + Dispatcher + 默认 60 秒，不能按通用超时文本猜测。
            $Sample.kind = 'dispatcher_timeout'
        }
    } catch [Text.Json.JsonException], [InvalidOperationException] {
        # 延迟解码的 JSON 属性名或字符串（如孤立的 UTF-16 转义项）也属于正文协议错误。
        return
    } finally {
        if ($null -ne $doc) { $doc.Dispose() }
    }
}

# 仅检查 200/400 的 JSON；64 KiB 上限之外最多读取 1 个溢出探针字节，同一个令牌覆盖全部读取。
function Read-OfficialDirectStatusResponse([Net.Http.HttpResponseMessage]$Response,
    [Collections.IDictionary]$Sample, [Threading.CancellationToken]$CancellationToken) {
    $Sample.kind = 'http_error'
    if ($Sample.httpStatus -notin @(200, 400)) { return }
    if ($Sample.httpStatus -eq 200) { $Sample.kind = 'protocol_error' }

    $headers = $Response.Content.Headers
    $contentType = $headers.ContentType
    if ($null -eq $contentType -or $contentType.MediaType -ine 'application/json' -or
        ($contentType.CharSet -and $contentType.CharSet.Trim('"') -ine 'utf-8') -or $headers.ContentEncoding.Count) { return }

    $limit = 64KB
    if ($headers.ContentLength -gt $limit) { $Sample.kind = 'protocol_error'; return }
    $stream = $Response.Content.ReadAsStreamAsync($CancellationToken).GetAwaiter().GetResult()
    $bytes = [byte[]]::new($limit + 1)
    $used = 0
    while ($used -le $limit) {
        $count = $stream.ReadAsync($bytes, $used, $bytes.Length - $used, $CancellationToken).GetAwaiter().GetResult()
        if ($count -eq 0) { break }
        $used += $count
    }
    if ($used -gt $limit) { $Sample.kind = 'protocol_error'; return }
    # JsonDocument 可能推迟解码字符串；先验证整段 UTF-8，异常正文不能伪装成有效候选。
    try { [void][Text.UTF8Encoding]::new($false, $true).GetCharCount($bytes, 0, $used) }
    catch [Text.DecoderFallbackException] { return }
    Set-OfficialDirectStatusFromJson $Sample ([ReadOnlyMemory[byte]]::new($bytes, 0, $used))
}

# 内部测试接缝：生产入口固定传输；回归可在进程内提供完全不联网的 handler。
function Invoke-OfficialDirectStatusCore([int]$Port, [scriptblock]$AssertBinding, [int]$DeadlineMs,
    [securestring]$BearerToken, [Net.Http.HttpMessageHandler]$Handler) {
    $ErrorActionPreference = 'Stop'
    $sample = [ordered]@{ kind = 'binding_error'; httpStatus = $null; compiling = $null }
    $request = $null
    $client = $null
    $response = $null
    $deadline = $null
    try {
        $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, "http://127.0.0.1:$Port/api/editor_status")
        $request.Version = [Net.HttpVersion]::Version11
        $request.VersionPolicy = [Net.Http.HttpVersionPolicy]::RequestVersionExact
        # 只在内存中转换认证头所需的值。先约束 token68，避免无效输入进入可回显的 HTTP 异常。
        if ($BearerToken.Length -lt 1 -or $BearerToken.Length -gt 1024) { throw 'Official Bearer 凭据格式无效' }
        $bearer = [Net.NetworkCredential]::new('', $BearerToken).Password
        try {
            if (![regex]::IsMatch($bearer, '\A[A-Za-z0-9._~+/-]+=*\z')) { throw 'Official Bearer 凭据格式无效' }
            $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $bearer)
        } finally { $bearer = $null }

        $client = [Net.Http.HttpClient]::new($Handler, $false)
        $client.Timeout = [Threading.Timeout]::InfiniteTimeSpan
        try { & $AssertBinding *> $null }
        catch { return $sample }

        # HTTP 截止时间不含绑定校验；独立的前后断言由调用方证明同一 PID/项目/监听端口。
        $deadline = [Threading.CancellationTokenSource]::new($DeadlineMs)
        try {
            $response = $client.SendAsync($request, [Net.Http.HttpCompletionOption]::ResponseHeadersRead,
                $deadline.Token).GetAwaiter().GetResult()
            $sample.httpStatus = [int]$response.StatusCode
            Read-OfficialDirectStatusResponse $response $sample $deadline.Token
            $deadline.Token.ThrowIfCancellationRequested()
        } catch [OperationCanceledException] {
            $sample.kind = if ($deadline.IsCancellationRequested) { 'client_deadline' } else { 'transport_error' }
            $sample.compiling = $null
        } catch [Net.Http.HttpRequestException] {
            $sample.kind = if ($_.Exception.HttpRequestError -in @('InvalidResponse', 'ConfigurationLimitExceeded',
                    'VersionNegotiationError', 'HttpProtocolError')) { 'protocol_error' } else { 'transport_error' }
            $sample.compiling = $null
        } catch {
            $sample.kind = 'transport_error'
            $sample.compiling = $null
        } finally {
            try {
                if ($null -ne $response) { $response.Dispose() }
            } finally {
                # 传输失败和截止也要复验；复验失败时不保留来自此端口的任何采样结论。
                try { & $AssertBinding *> $null }
                catch { $sample = [ordered]@{ kind = 'binding_error'; httpStatus = $null; compiling = $null } }
            }
        }
        return $sample
    } finally {
        if ($null -ne $deadline) { $deadline.Dispose() }
        if ($null -ne $client) { $client.Dispose() }
        if ($null -ne $request) { $request.Dispose() }
    }
}

# 唯一公开入口。断言必须无 pipeline 输出、失败抛异常，并针对本次传入的端口复验预先固定的身份。
# 只返回 kind、httpStatus（若头已取得且后置断言成功）和 compiling（仅 status 时非空）。
function Invoke-OfficialDirectStatusSample {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateRange(1, 65535)][int]$Port,
        [Parameter(Mandatory)][scriptblock]$AssertBinding,
        [Parameter(Mandatory)][ValidateRange(1, 120000)][int]$DeadlineMs,
        [Parameter(Mandatory)][securestring]$BearerToken
    )

    $handler = New-OfficialDirectStatusHandler
    try { Invoke-OfficialDirectStatusCore $Port $AssertBinding $DeadlineMs $BearerToken $handler }
    finally { $handler.Dispose() }
}
