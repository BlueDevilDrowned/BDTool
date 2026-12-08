using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BDTool.Contracts.Workbench;
using BDTool.Core.Workspace;

namespace BDTool.Core.Workbench;

/// <summary>
/// CC-Switch 风格模型配置档与加密密钥存储实现。
/// 非敏感配置元数据保存在用户级 <c>model-profiles.json</c>，加密后的 API Key 保存在独立的
/// <c>model-keys.json</c>，所有写入均采用同目录临时文件原子替换，绝不将明文密钥写入磁盘或 Unity 工程。
/// </summary>
public sealed class FileModelProfileStore : IModelProfileStore
{
    private const string ProfilesFileName = "model-profiles.json";
    private const string KeysFileName = "model-keys.json";
    private const string CodexConfigRelativePath = ".codex/config.toml";
    private const string ManagedCodexProviderId = "bdtool";
    private const string AnthropicApiVersion = "2023-06-01";
    private static readonly TimeSpan HttpProbeTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CliProbeTimeout = TimeSpan.FromSeconds(5);

    private static readonly UTF8Encoding s_strictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions s_hostJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Regex s_tomlSectionRegex = new(
        @"^\s*\[([^\[\]]+)\]\s*(?:#.*)?$",
        RegexOptions.Compiled);

    private static readonly Regex s_tomlArraySectionRegex = new(
        @"^\s*\[\[([^\[\]]+)\]\]\s*(?:#.*)?$",
        RegexOptions.Compiled);

    private static readonly Regex s_tomlKeyValueRegex = new(
        @"^\s*([A-Za-z0-9_-]+)\s*=",
        RegexOptions.Compiled);

    private readonly string _storeDirectory;
    private readonly string _profilesPath;
    private readonly string _keysPath;
    private readonly HttpMessageHandler? _httpHandler;
    private readonly object _syncRoot = new();

    public FileModelProfileStore(string? storeDirectory = null, HttpMessageHandler? httpHandler = null)
    {
        _storeDirectory = string.IsNullOrWhiteSpace(storeDirectory)
            ? ResolveDefaultStoreDirectory()
            : Path.GetFullPath(storeDirectory);
        _profilesPath = Path.Combine(_storeDirectory, ProfilesFileName);
        _keysPath = Path.Combine(_storeDirectory, KeysFileName);
        _httpHandler = httpHandler;
    }

    public IReadOnlyList<ModelProfile> ListProfiles()
    {
        lock (_syncRoot)
        {
            var store = LoadProfilesDocument();
            var keys = LoadKeysDocument();
            return store.Profiles
                .Select(entry => ToPublicProfile(entry, store.ActiveProfileId, keys))
                .ToList();
        }
    }

    public ModelProfile? GetActiveProfile()
    {
        lock (_syncRoot)
        {
            var store = LoadProfilesDocument();
            if (string.IsNullOrWhiteSpace(store.ActiveProfileId))
            {
                return null;
            }

            var active = store.Profiles.FirstOrDefault(
                p => string.Equals(p.Id, store.ActiveProfileId, StringComparison.Ordinal));
            if (active is null)
            {
                return null;
            }

            var keys = LoadKeysDocument();
            return ToPublicProfile(active, store.ActiveProfileId, keys);
        }
    }

    public ModelProfile SaveProfile(ModelProfileSaveRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        lock (_syncRoot)
        {
            var store = LoadProfilesDocument();
            var keys = LoadKeysDocument();
            var now = DateTimeOffset.UtcNow;

            string profileId = string.IsNullOrWhiteSpace(request.Id)
                ? GenerateUniqueProfileId(request.DisplayName, store.Profiles)
                : request.Id.Trim();

            var existing = store.Profiles.FirstOrDefault(
                p => string.Equals(p.Id, profileId, StringComparison.Ordinal));

            bool isFirstProfile = store.Profiles.Count == 0;
            bool keysChanged = false;

            StoredProfileEntry entry;
            if (existing is null)
            {
                entry = new StoredProfileEntry
                {
                    Id = profileId,
                    CreatedAtUtc = now
                };
                store.Profiles.Add(entry);
            }
            else
            {
                entry = existing;
            }

            entry.DisplayName = request.DisplayName?.Trim() ?? string.Empty;
            entry.ProviderKind = request.ProviderKind;
            entry.BaseUrl = request.BaseUrl?.Trim() ?? string.Empty;
            entry.ModelId = request.ModelId?.Trim() ?? string.Empty;
            entry.ReasoningEffort = string.IsNullOrWhiteSpace(request.ReasoningEffort)
                ? "medium"
                : request.ReasoningEffort.Trim();
            entry.CustomCliCommand = request.CustomCliCommand?.Trim() ?? string.Empty;
            entry.CustomCliArgs = request.CustomCliArgs?.Trim() ?? string.Empty;
            entry.ExtraHeadersJson = string.IsNullOrWhiteSpace(request.ExtraHeadersJson)
                ? "{}"
                : request.ExtraHeadersJson.Trim();
            entry.SystemPrompt = request.SystemPrompt ?? string.Empty;
            if (request.EnabledModels is not null)
            {
                entry.EnabledModels = NormalizeModelList(request.EnabledModels);
                entry.EnabledModelsConfigured = true;
            }
            else if (!entry.EnabledModelsConfigured && entry.EnabledModels.Count == 0 && !string.IsNullOrWhiteSpace(entry.ModelId))
            {
                entry.EnabledModels = new List<string> { entry.ModelId };
            }

            if (request.DiscoveredModels is not null)
            {
                entry.DiscoveredModels = NormalizeModelList(request.DiscoveredModels);
            }

            if (request.ModelContextLimits is not null)
            {
                entry.ModelContextLimits = NormalizeModelContextLimits(request.ModelContextLimits);
            }

            entry.UpdatedAtUtc = now;

            if (request.ApiKey is not null)
            {
                if (request.ApiKey.Length == 0)
                {
                    if (keys.Remove(profileId))
                    {
                        keysChanged = true;
                    }

                    entry.MaskedApiKey = string.Empty;
                }
                else
                {
                    keys[profileId] = SecretProtector.Protect(request.ApiKey);
                    keysChanged = true;
                    entry.MaskedApiKey = SecretProtector.MaskApiKey(request.ApiKey);
                }
            }
            else if (!keys.TryGetValue(profileId, out var existingProtected) || string.IsNullOrEmpty(existingProtected))
            {
                entry.MaskedApiKey = string.Empty;
            }

            if (request.SetActive
                || isFirstProfile
                || string.IsNullOrWhiteSpace(store.ActiveProfileId)
                || !store.Profiles.Any(p => string.Equals(p.Id, store.ActiveProfileId, StringComparison.Ordinal)))
            {
                store.ActiveProfileId = profileId;
            }

            if (keysChanged)
            {
                SaveKeysDocument(keys);
            }

            SaveProfilesDocument(store);
            return ToPublicProfile(entry, store.ActiveProfileId, keys);
        }
    }

    public bool DeleteProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return false;
        }

        string trimmedId = profileId.Trim();
        lock (_syncRoot)
        {
            var store = LoadProfilesDocument();
            int removedCount = store.Profiles.RemoveAll(
                p => string.Equals(p.Id, trimmedId, StringComparison.Ordinal));
            if (removedCount == 0)
            {
                return false;
            }

            var keys = LoadKeysDocument();
            if (keys.Remove(trimmedId))
            {
                SaveKeysDocument(keys);
            }

            if (string.Equals(store.ActiveProfileId, trimmedId, StringComparison.Ordinal))
            {
                store.ActiveProfileId = store.Profiles.Count > 0
                    ? store.Profiles[0].Id
                    : string.Empty;
            }

            SaveProfilesDocument(store);
            return true;
        }
    }

    public ModelProfile SetActiveProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            throw new ArgumentException("配置档 ID 不能为空。", nameof(profileId));
        }

        string trimmedId = profileId.Trim();
        lock (_syncRoot)
        {
            var store = LoadProfilesDocument();
            var target = store.Profiles.FirstOrDefault(
                p => string.Equals(p.Id, trimmedId, StringComparison.Ordinal));
            if (target is null)
            {
                throw new KeyNotFoundException($"未找到模型配置档 '{trimmedId}'。");
            }

            store.ActiveProfileId = target.Id;
            target.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveProfilesDocument(store);

            var keys = LoadKeysDocument();
            return ToPublicProfile(target, store.ActiveProfileId, keys);
        }
    }

    public string? ResolveDecryptedApiKey(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return null;
        }

        string trimmedId = profileId.Trim();
        string? protectedPayload;
        lock (_syncRoot)
        {
            var keys = LoadKeysDocument();
            if (!keys.TryGetValue(trimmedId, out protectedPayload) || string.IsNullOrEmpty(protectedPayload))
            {
                return null;
            }
        }

        return SecretProtector.Unprotect(protectedPayload);
    }

    public async Task<ModelProfileProbeResult> ProbeProfileAsync(
        string profileId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(profileId))
        {
            return new ModelProfileProbeResult
            {
                ProfileId = string.Empty,
                Reachable = false,
                Message = "配置档 ID 不能为空。"
            };
        }

        ModelProfile? profile;
        string? apiKey = null;
        lock (_syncRoot)
        {
            var store = LoadProfilesDocument();
            var keys = LoadKeysDocument();
            var entry = store.Profiles.FirstOrDefault(
                p => string.Equals(p.Id, profileId.Trim(), StringComparison.Ordinal));
            if (entry is null)
            {
                return new ModelProfileProbeResult
                {
                    ProfileId = profileId.Trim(),
                    Reachable = false,
                    Message = $"未找到模型配置档 '{profileId.Trim()}'。"
                };
            }

            profile = ToPublicProfile(entry, store.ActiveProfileId, keys);
            if (keys.TryGetValue(entry.Id, out var protectedPayload) && !string.IsNullOrEmpty(protectedPayload))
            {
                apiKey = SecretProtector.Unprotect(protectedPayload);
            }
        }

        var result = profile.ProviderKind switch
        {
            ModelProviderKind.CodexCli or ModelProviderKind.ClaudeCli or ModelProviderKind.AcpCli or ModelProviderKind.OpenCodeCli
                => await ProbeCliProfileAsync(profile, cancellationToken).ConfigureAwait(false),
            _ => await ProbeHttpProfileAsync(profile, apiKey, cancellationToken).ConfigureAwait(false)
        };

        if (result.Reachable && (result.DiscoveredModels.Count > 0 || result.DiscoveredModelContextLimits.Count > 0))
        {
            lock (_syncRoot)
            {
                var store = LoadProfilesDocument();
                var entry = store.Profiles.FirstOrDefault(
                    p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal));
                if (entry is not null)
                {
                    if (result.DiscoveredModels.Count > 0)
                    {
                        entry.DiscoveredModels = NormalizeModelList(result.DiscoveredModels);
                    }

                    if (result.DiscoveredModelContextLimits.Count > 0)
                    {
                        entry.ModelContextLimits ??= new Dictionary<string, int>(StringComparer.Ordinal);
                        foreach (var kv in result.DiscoveredModelContextLimits)
                        {
                            if (!entry.ModelContextLimits.ContainsKey(kv.Key) && kv.Value >= 1024)
                            {
                                entry.ModelContextLimits[kv.Key] = kv.Value;
                            }
                        }
                    }

                    if (!entry.EnabledModelsConfigured && entry.EnabledModels.Count == 0 && !string.IsNullOrWhiteSpace(entry.ModelId))
                    {
                        entry.EnabledModels = new List<string> { entry.ModelId };
                    }
                    entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
                    SaveProfilesDocument(store);
                }
            }
        }

        return result;
    }

    public CliHostSyncResult SyncToCliHost(
        string profileId,
        string targetHost,
        string? projectPath = null)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return new CliHostSyncResult
            {
                TargetHost = targetHost ?? string.Empty,
                Succeeded = false,
                Message = "配置档 ID 不能为空。"
            };
        }

        if (string.IsNullOrWhiteSpace(targetHost))
        {
            return new CliHostSyncResult
            {
                TargetHost = string.Empty,
                Succeeded = false,
                Message = "目标 CLI 宿主不能为空。"
            };
        }

        ModelProfile? profile;
        string? apiKey = null;
        lock (_syncRoot)
        {
            var store = LoadProfilesDocument();
            var keys = LoadKeysDocument();
            var entry = store.Profiles.FirstOrDefault(
                p => string.Equals(p.Id, profileId.Trim(), StringComparison.Ordinal));
            if (entry is null)
            {
                return new CliHostSyncResult
                {
                    TargetHost = targetHost.Trim(),
                    Succeeded = false,
                    Message = $"未找到模型配置档 '{profileId.Trim()}'。"
                };
            }

            profile = ToPublicProfile(entry, store.ActiveProfileId, keys);
            if (keys.TryGetValue(entry.Id, out var protectedPayload) && !string.IsNullOrEmpty(protectedPayload))
            {
                apiKey = SecretProtector.Unprotect(protectedPayload);
            }
        }

        string normalizedHost = targetHost.Trim().ToLowerInvariant();
        return normalizedHost switch
        {
            "project-codex" => SyncToProjectCodex(profile, projectPath),
            "codex" => SyncToUserCodex(profile),
            "claude" => SyncToUserClaude(profile, apiKey),
            _ => new CliHostSyncResult
            {
                TargetHost = targetHost.Trim(),
                Succeeded = false,
                Message = $"不支持的 CLI 宿主目标 '{targetHost.Trim()}'。"
            }
        };
    }

    private async Task<ModelProfileProbeResult> ProbeHttpProfileAsync(
        ModelProfile profile,
        string? apiKey,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();

        if (!TryBuildProbeUri(profile, apiKey, out var targetUri, out var errorMessage))
        {
            stopwatch.Stop();
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Message = errorMessage
            };
        }

        try
        {
            using var client = _httpHandler is not null
                ? new HttpClient(_httpHandler, disposeHandler: false)
                : new HttpClient();
            client.Timeout = HttpProbeTimeout;

            using var request = new HttpRequestMessage(HttpMethod.Get, targetUri);
            ApplyProviderAuthHeaders(request, profile.ProviderKind, apiKey);
            ApplyExtraHeaders(request, profile.ExtraHeadersJson);

            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();

            int statusCode = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return new ModelProfileProbeResult
                {
                    ProfileId = profile.Id,
                    Reachable = false,
                    LatencyMs = stopwatch.ElapsedMilliseconds,
                    StatusCode = statusCode,
                    Message = $"探测失败：HTTP {statusCode} {response.ReasonPhrase}".Trim()
                };
            }

            var (models, modelLimits) = ExtractDiscoveredModelsAndLimits(profile.ProviderKind, body);
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = true,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                StatusCode = statusCode,
                DiscoveredModels = models,
                DiscoveredModelContextLimits = modelLimits,
                Message = models.Count > 0
                    ? $"连接成功，发现 {models.Count} 个可用模型。"
                    : "连接成功。"
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Message = "请求超时。"
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            stopwatch.Stop();
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Message = $"探测请求失败：{SanitizeExceptionMessage(ex.Message, apiKey)}"
            };
        }
    }

    private static async Task<ModelProfileProbeResult> ProbeCliProfileAsync(
        ModelProfile profile,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        string rawCommand = !string.IsNullOrWhiteSpace(profile.CustomCliCommand)
            ? profile.CustomCliCommand.Trim()
            : profile.ProviderKind switch
            {
                ModelProviderKind.CodexCli => "codex",
                ModelProviderKind.ClaudeCli => "claude",
                ModelProviderKind.OpenCodeCli => "opencode",
                _ => string.Empty
            };

        if (string.IsNullOrWhiteSpace(rawCommand))
        {
            stopwatch.Stop();
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Message = "未配置 CLI 可执行命令。"
            };
        }

        string? resolvedExecutable = ResolveExecutablePath(rawCommand);
        if (string.IsNullOrEmpty(resolvedExecutable))
        {
            stopwatch.Stop();
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Message = $"未在 PATH 中找到可执行文件 '{rawCommand}'。"
            };
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = resolvedExecutable,
            Arguments = "--version",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        try
        {
            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                stopwatch.Stop();
                return new ModelProfileProbeResult
                {
                    ProfileId = profile.Id,
                    Reachable = false,
                    LatencyMs = stopwatch.ElapsedMilliseconds,
                    Message = $"无法启动 CLI 进程 '{resolvedExecutable}'。"
                };
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(CliProbeTimeout);

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);

            string stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            string stderr = (await stderrTask.ConfigureAwait(false)).Trim();
            stopwatch.Stop();

            string versionText = !string.IsNullOrWhiteSpace(stdout) ? stdout : stderr;
            string firstLine = versionText
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault()?.Trim() ?? string.Empty;

            if (process.ExitCode == 0)
            {
                return new ModelProfileProbeResult
                {
                    ProfileId = profile.Id,
                    Reachable = true,
                    LatencyMs = stopwatch.ElapsedMilliseconds,
                    StatusCode = 0,
                    Message = string.IsNullOrWhiteSpace(firstLine)
                        ? $"CLI 可用：{resolvedExecutable}"
                        : firstLine
                };
            }

            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                StatusCode = process.ExitCode,
                Message = string.IsNullOrWhiteSpace(firstLine)
                    ? $"CLI 退出码 {process.ExitCode}。"
                    : firstLine
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Message = "CLI 版本探测超时。"
            };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            stopwatch.Stop();
            return new ModelProfileProbeResult
            {
                ProfileId = profile.Id,
                Reachable = false,
                LatencyMs = stopwatch.ElapsedMilliseconds,
                Message = $"CLI 启动失败：{ex.Message}"
            };
        }
    }

    private static bool TryBuildProbeUri(
        ModelProfile profile,
        string? apiKey,
        out Uri? uri,
        out string errorMessage)
    {
        uri = null;
        errorMessage = string.Empty;

        if (string.IsNullOrWhiteSpace(profile.BaseUrl))
        {
            errorMessage = "未配置 BaseUrl。";
            return false;
        }

        string trimmed = profile.BaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsedBase)
            || (parsedBase.Scheme != Uri.UriSchemeHttp && parsedBase.Scheme != Uri.UriSchemeHttps))
        {
            errorMessage = "BaseUrl 不是合法的 HTTP/HTTPS 地址。";
            return false;
        }

        string endpoint;
        if (profile.ProviderKind == ModelProviderKind.Gemini)
        {
            if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = trimmed;
            }
            else if (trimmed.EndsWith("/v1beta", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                || trimmed.EndsWith("/v1alpha", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = trimmed + "/models";
            }
            else
            {
                endpoint = trimmed + "/v1beta/models";
            }

            if (!string.IsNullOrEmpty(apiKey))
            {
                string separator = endpoint.Contains('?') ? "&" : "?";
                endpoint += $"{separator}key={Uri.EscapeDataString(apiKey)}";
            }
        }
        else
        {
            if (trimmed.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = trimmed;
            }
            else if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                endpoint = trimmed + "/models";
            }
            else
            {
                endpoint = trimmed + "/v1/models";
            }
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out uri))
        {
            errorMessage = "无法构造合法的模型探测地址。";
            return false;
        }

        return true;
    }

    private static void ApplyProviderAuthHeaders(
        HttpRequestMessage request,
        ModelProviderKind providerKind,
        string? apiKey)
    {
        switch (providerKind)
        {
            case ModelProviderKind.OpenAiCompatible:
            case ModelProviderKind.OpenAiResponses:
                if (!string.IsNullOrEmpty(apiKey))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }
                break;

            case ModelProviderKind.Anthropic:
                if (!string.IsNullOrEmpty(apiKey))
                {
                    request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                }

                request.Headers.TryAddWithoutValidation("anthropic-version", AnthropicApiVersion);
                break;
        }
    }

    private static void ApplyExtraHeaders(HttpRequestMessage request, string? extraHeadersJson)
    {
        if (string.IsNullOrWhiteSpace(extraHeadersJson))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(extraHeadersJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(property.Name))
                {
                    continue;
                }

                string? value = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => property.Value.ToString(),
                    _ => null
                };

                if (value is not null)
                {
                    request.Headers.TryAddWithoutValidation(property.Name, value);
                }
            }
        }
        catch (JsonException)
        {
            // ExtraHeadersJson 无效时不阻断探测流程，也不泄露内容。
        }
    }

    private static (List<string> Models, Dictionary<string, int> ContextLimits) ExtractDiscoveredModelsAndLimits(
        ModelProviderKind providerKind,
        string responseBody)
    {
        var models = new List<string>();
        var limits = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return (models, limits);
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (models, limits);
            }

            if (providerKind == ModelProviderKind.Gemini
                && doc.RootElement.TryGetProperty("models", out var geminiModels)
                && geminiModels.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in geminiModels.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (item.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String)
                    {
                        string? rawName = nameProp.GetString();
                        if (!string.IsNullOrWhiteSpace(rawName))
                        {
                            const string prefix = "models/";
                            string normalized = rawName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                ? rawName[prefix.Length..]
                                : rawName;
                            models.Add(normalized);
                            if (TryExtractModelContextLimit(item, out var limit))
                            {
                                limits[normalized] = limit;
                            }
                        }
                    }
                }
            }

            if (models.Count == 0
                && doc.RootElement.TryGetProperty("data", out var dataArray)
                && dataArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in dataArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    if (item.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                    {
                        string? id = idProp.GetString();
                        if (!string.IsNullOrWhiteSpace(id))
                        {
                            models.Add(id);
                            if (TryExtractModelContextLimit(item, out var limit))
                            {
                                limits[id] = limit;
                            }
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
            // 非标准 JSON 响应仍保留可达状态，仅返回空模型列表。
        }

        return (models, limits);
    }

    private static bool TryExtractModelContextLimit(JsonElement item, out int limit)
    {
        limit = 0;
        foreach (var field in new[]
        {
            "context_length",
            "max_context_length",
            "context_window",
            "input_token_limit",
            "inputTokenLimit",
            "max_input_tokens"
        })
        {
            if (item.TryGetProperty(field, out var prop)
                && prop.ValueKind == JsonValueKind.Number
                && prop.TryGetInt32(out var parsed)
                && parsed >= 1024)
            {
                limit = parsed;
                return true;
            }
        }

        if (item.TryGetProperty("top_provider", out var topProvider)
            && topProvider.ValueKind == JsonValueKind.Object
            && topProvider.TryGetProperty("context_length", out var tpCtx)
            && tpCtx.ValueKind == JsonValueKind.Number
            && tpCtx.TryGetInt32(out var tpParsed)
            && tpParsed >= 1024)
        {
            limit = tpParsed;
            return true;
        }

        return false;
    }

    private static string SanitizeExceptionMessage(string message, string? apiKey)
    {
        if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(apiKey))
        {
            return message;
        }

        string escaped = Uri.EscapeDataString(apiKey);
        return message
            .Replace(apiKey, "***", StringComparison.Ordinal)
            .Replace(escaped, "***", StringComparison.Ordinal);
    }

    private static string? ResolveExecutablePath(string command)
    {
        bool hasSeparator = command.IndexOf(Path.DirectorySeparatorChar) >= 0
            || command.IndexOf(Path.AltDirectorySeparatorChar) >= 0
            || Path.IsPathRooted(command);

        if (hasSeparator)
        {
            return ResolveFileWithExtensions(command);
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            string candidate = Path.Combine(dir, command);
            string? resolved = ResolveFileWithExtensions(candidate);
            if (resolved is not null)
            {
                return resolved;
            }
        }

        return null;
    }

    private static string? ResolveFileWithExtensions(string basePath)
    {
        if (File.Exists(basePath))
        {
            return Path.GetFullPath(basePath);
        }

        if (OperatingSystem.IsWindows() && !Path.HasExtension(basePath))
        {
            string pathExtRaw = Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD";
            foreach (string ext in pathExtRaw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmedExt = ext.Trim();
                if (string.IsNullOrEmpty(trimmedExt))
                {
                    continue;
                }

                string withExt = basePath + trimmedExt;
                if (File.Exists(withExt))
                {
                    return Path.GetFullPath(withExt);
                }
            }
        }

        return null;
    }

    private static CliHostSyncResult SyncToProjectCodex(ModelProfile profile, string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            return new CliHostSyncResult
            {
                TargetHost = "project-codex",
                Succeeded = false,
                Message = "同步到 project-codex 需要提供有效的项目路径。"
            };
        }

        string projectRoot;
        string configPath;
        try
        {
            projectRoot = PathPolicy.NormalizeProjectRoot(projectPath);
            if (!Directory.Exists(projectRoot))
            {
                return new CliHostSyncResult
                {
                    TargetHost = "project-codex",
                    Succeeded = false,
                    Message = $"项目目录不存在：{projectRoot}"
                };
            }

            configPath = PathPolicy.ResolveRelativePath(projectRoot, CodexConfigRelativePath);
            string codexDir = Path.GetDirectoryName(configPath)
                ?? throw new PathPolicyException(PathPolicyViolation.InvalidPath, "Codex 配置缺少父目录。");

            if (File.Exists(codexDir) && !Directory.Exists(codexDir))
            {
                throw new PathPolicyException(PathPolicyViolation.InvalidPath, "Codex 目录被文件占据。");
            }

            PathPolicy.EnsureNoReparsePoint(projectRoot, codexDir);
            PathPolicy.EnsureNoReparsePoint(projectRoot, configPath);
        }
        catch (PathPolicyException ex)
        {
            return new CliHostSyncResult
            {
                TargetHost = "project-codex",
                Succeeded = false,
                Message = ex.Message
            };
        }

        return WriteCodexConfigFile("project-codex", configPath, profile, projectRoot);
    }

    private static CliHostSyncResult SyncToUserCodex(ModelProfile profile)
    {
        string userProfile = ResolveUserProfileDirectory();
        string configPath = Path.Combine(userProfile, ".codex", "config.toml");
        return WriteCodexConfigFile("codex", configPath, profile, projectRootForSafety: null);
    }

    private static CliHostSyncResult WriteCodexConfigFile(
        string targetHost,
        string configPath,
        ModelProfile profile,
        string? projectRootForSafety)
    {
        try
        {
            string? directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (projectRootForSafety is not null)
            {
                PathPolicy.EnsureNoReparsePoint(projectRootForSafety, configPath);
            }

            string existingText = string.Empty;
            bool hasBom = false;
            string backedUpPath = string.Empty;

            if (File.Exists(configPath))
            {
                byte[] originalBytes = File.ReadAllBytes(configPath);
                backedUpPath = CreateTimestampedBackup(configPath, originalBytes);
                existingText = DecodeUtf8(originalBytes, out hasBom);
            }

            string updatedToml = MergeCodexToml(existingText, profile);
            byte[] updatedBytes = EncodeUtf8(updatedToml, hasBom);

            if (projectRootForSafety is not null)
            {
                PathPolicy.EnsureNoReparsePoint(projectRootForSafety, configPath);
            }

            WriteBytesAtomic(configPath, updatedBytes);

            return new CliHostSyncResult
            {
                TargetHost = targetHost,
                Succeeded = true,
                TargetConfigPath = configPath,
                BackedUpPath = backedUpPath,
                Message = $"已将模型配置档 '{profile.DisplayName}' 同步到 {configPath}。"
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or PathPolicyException or InvalidDataException)
        {
            return new CliHostSyncResult
            {
                TargetHost = targetHost,
                Succeeded = false,
                TargetConfigPath = configPath,
                Message = $"同步 Codex 配置失败：{ex.Message}"
            };
        }
    }

    private static CliHostSyncResult SyncToUserClaude(ModelProfile profile, string? decryptedApiKey)
    {
        string userProfile = ResolveUserProfileDirectory();
        string settingsPath = Path.Combine(userProfile, ".claude", "settings.json");

        try
        {
            string? directory = Path.GetDirectoryName(settingsPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            JsonObject rootObject;
            string backedUpPath = string.Empty;

            if (File.Exists(settingsPath))
            {
                byte[] originalBytes = File.ReadAllBytes(settingsPath);
                if (originalBytes.Length > 0)
                {
                    var parsed = JsonNode.Parse(originalBytes) as JsonObject;
                    if (parsed is null)
                    {
                        return new CliHostSyncResult
                        {
                            TargetHost = "claude",
                            Succeeded = false,
                            TargetConfigPath = settingsPath,
                            Message = "现有 Claude settings.json 根节点不是 JSON 对象，已放弃写入。"
                        };
                    }

                    rootObject = parsed;
                }
                else
                {
                    rootObject = new JsonObject();
                }

                backedUpPath = CreateTimestampedBackup(settingsPath, originalBytes);
            }
            else
            {
                rootObject = new JsonObject();
            }

            JsonObject envObject;
            if (rootObject["env"] is JsonObject existingEnv)
            {
                envObject = existingEnv;
            }
            else
            {
                envObject = new JsonObject();
                rootObject["env"] = envObject;
            }

            if (!string.IsNullOrWhiteSpace(profile.BaseUrl))
            {
                envObject["ANTHROPIC_BASE_URL"] = profile.BaseUrl.Trim();
            }

            if (!string.IsNullOrEmpty(decryptedApiKey))
            {
                envObject["ANTHROPIC_AUTH_TOKEN"] = decryptedApiKey;
            }

            if (!string.IsNullOrWhiteSpace(profile.ModelId))
            {
                envObject["ANTHROPIC_MODEL"] = profile.ModelId.Trim();
            }

            string jsonText = rootObject.ToJsonString(s_hostJsonOptions) + "\n";
            WriteBytesAtomic(settingsPath, s_strictUtf8.GetBytes(jsonText));

            return new CliHostSyncResult
            {
                TargetHost = "claude",
                Succeeded = true,
                TargetConfigPath = settingsPath,
                BackedUpPath = backedUpPath,
                Message = $"已将模型配置档 '{profile.DisplayName}' 同步到 {settingsPath}。"
            };
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new CliHostSyncResult
            {
                TargetHost = "claude",
                Succeeded = false,
                TargetConfigPath = settingsPath,
                Message = $"同步 Claude 配置失败：{ex.Message}"
            };
        }
    }

    private static string MergeCodexToml(string existingText, ModelProfile profile)
    {
        var lines = SplitLines(existingText);
        string newline = lines.FirstOrDefault(l => l.Ending.Length > 0)?.Ending ?? "\n";

        var topLevelUpdates = new List<(string Key, string QuotedValue)>();
        if (!string.IsNullOrWhiteSpace(profile.ModelId))
        {
            topLevelUpdates.Add(("model", QuoteTomlString(profile.ModelId.Trim())));
        }

        if (!string.IsNullOrWhiteSpace(profile.ReasoningEffort))
        {
            topLevelUpdates.Add(("model_reasoning_effort", QuoteTomlString(profile.ReasoningEffort.Trim())));
        }

        bool hasCustomBaseUrl = !string.IsNullOrWhiteSpace(profile.BaseUrl);
        if (hasCustomBaseUrl)
        {
            topLevelUpdates.Add(("model_provider", QuoteTomlString(ManagedCodexProviderId)));
        }

        int firstSectionIndex = lines.FindIndex(l => IsSectionHeader(l.Content, out _));
        int rootEndIndex = firstSectionIndex >= 0 ? firstSectionIndex : lines.Count;

        ApplyKeyUpdatesInRange(lines, 0, rootEndIndex, topLevelUpdates, newline, preserveTrailingBlankLine: firstSectionIndex >= 0);

        if (hasCustomBaseUrl)
        {
            string providerSectionName = $"model_providers.{ManagedCodexProviderId}";
            string providerDisplayName = string.IsNullOrWhiteSpace(profile.DisplayName)
                ? profile.Id
                : profile.DisplayName.Trim();
            string wireApi = profile.ProviderKind == ModelProviderKind.OpenAiResponses
                ? "responses"
                : "chat";

            var providerUpdates = new List<(string Key, string QuotedValue)>
            {
                ("name", QuoteTomlString(providerDisplayName)),
                ("base_url", QuoteTomlString(profile.BaseUrl.Trim())),
                ("wire_api", QuoteTomlString(wireApi))
            };

            int sectionStart = -1;
            int sectionEnd = lines.Count;
            for (int index = 0; index < lines.Count; index++)
            {
                if (IsSectionHeader(lines[index].Content, out string sectionName))
                {
                    if (sectionStart < 0 && string.Equals(sectionName, providerSectionName, StringComparison.Ordinal))
                    {
                        sectionStart = index;
                    }
                    else if (sectionStart >= 0)
                    {
                        sectionEnd = index;
                        break;
                    }
                }
            }

            if (sectionStart >= 0)
            {
                ApplyKeyUpdatesInRange(lines, sectionStart + 1, sectionEnd, providerUpdates, newline, preserveTrailingBlankLine: sectionEnd < lines.Count);
            }
            else
            {
                if (lines.Count > 0)
                {
                    var last = lines[^1];
                    if (last.Ending.Length == 0)
                    {
                        last.Ending = newline;
                    }

                    if (!string.IsNullOrWhiteSpace(last.Content))
                    {
                        lines.Add(new TomlLine(string.Empty, newline));
                    }
                }

                lines.Add(new TomlLine($"[{providerSectionName}]", newline));
                foreach (var (key, quotedValue) in providerUpdates)
                {
                    lines.Add(new TomlLine($"{key} = {quotedValue}", newline));
                }
            }
        }

        return string.Concat(lines.Select(l => l.Content + l.Ending));
    }

    private static void ApplyKeyUpdatesInRange(
        List<TomlLine> lines,
        int rangeStart,
        int rangeEnd,
        IReadOnlyList<(string Key, string QuotedValue)> updates,
        string newline,
        bool preserveTrailingBlankLine)
    {
        if (updates.Count == 0)
        {
            return;
        }

        var remaining = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in updates)
        {
            remaining[key] = value;
        }

        for (int index = rangeStart; index < rangeEnd; index++)
        {
            string content = lines[index].Content;
            if (content.TrimStart().StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var match = s_tomlKeyValueRegex.Match(content);
            if (!match.Success)
            {
                continue;
            }

            string key = match.Groups[1].Value;
            if (remaining.TryGetValue(key, out string? newValue))
            {
                lines[index].Content = $"{key} = {newValue}";
                remaining.Remove(key);
            }
        }

        if (remaining.Count == 0)
        {
            return;
        }

        int insertAt = rangeEnd;
        if (preserveTrailingBlankLine)
        {
            while (insertAt > rangeStart && string.IsNullOrWhiteSpace(lines[insertAt - 1].Content))
            {
                insertAt--;
            }
        }

        if (insertAt > 0 && lines[insertAt - 1].Ending.Length == 0)
        {
            lines[insertAt - 1].Ending = newline;
        }

        var insertions = new List<TomlLine>(remaining.Count);
        foreach (var (key, _) in updates)
        {
            if (remaining.TryGetValue(key, out string? newValue))
            {
                insertions.Add(new TomlLine($"{key} = {newValue}", newline));
            }
        }

        lines.InsertRange(insertAt, insertions);
    }

    private static bool IsSectionHeader(string lineContent, out string sectionName)
    {
        sectionName = string.Empty;
        string trimmed = lineContent.Trim();
        if (trimmed.StartsWith("#", StringComparison.Ordinal))
        {
            return false;
        }

        var arrayMatch = s_tomlArraySectionRegex.Match(trimmed);
        if (arrayMatch.Success)
        {
            sectionName = arrayMatch.Groups[1].Value.Trim();
            return true;
        }

        var sectionMatch = s_tomlSectionRegex.Match(trimmed);
        if (sectionMatch.Success)
        {
            sectionName = sectionMatch.Groups[1].Value.Trim();
            return true;
        }

        return false;
    }

    private static List<TomlLine> SplitLines(string text)
    {
        var lines = new List<TomlLine>();
        if (text.Length == 0)
        {
            return lines;
        }

        int start = 0;
        for (int index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            int end = index > start && text[index - 1] == '\r' ? index - 1 : index;
            string ending = index > start && text[index - 1] == '\r' ? "\r\n" : "\n";
            lines.Add(new TomlLine(text[start..end], ending));
            start = index + 1;
        }

        if (start < text.Length)
        {
            lines.Add(new TomlLine(text[start..], string.Empty));
        }

        return lines;
    }

    private static string QuoteTomlString(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        foreach (char character in value)
        {
            switch (character)
            {
                case '\\': builder.Append("\\\\"); break;
                case '"': builder.Append("\\\""); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (character < 0x20 || character == 0x7f)
                    {
                        builder.Append("\\u");
                        builder.Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }
                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    private static string DecodeUtf8(byte[] bytes, out bool hasBom)
    {
        hasBom = bytes.Length >= 3
            && bytes[0] == 0xEF
            && bytes[1] == 0xBB
            && bytes[2] == 0xBF;
        int offset = hasBom ? 3 : 0;
        return s_strictUtf8.GetString(bytes, offset, bytes.Length - offset);
    }

    private static byte[] EncodeUtf8(string text, bool hasBom)
    {
        byte[] body = s_strictUtf8.GetBytes(text);
        if (!hasBom)
        {
            return body;
        }

        byte[] result = new byte[body.Length + 3];
        result[0] = 0xEF;
        result[1] = 0xBB;
        result[2] = 0xBF;
        Buffer.BlockCopy(body, 0, result, 3, body.Length);
        return result;
    }

    private static string CreateTimestampedBackup(string targetPath, byte[] originalBytes)
    {
        string timestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
        string backupPath = $"{targetPath}.bak.{timestamp}";
        if (File.Exists(backupPath))
        {
            backupPath = $"{backupPath}.{Guid.NewGuid():N}";
        }

        WriteBytesAtomic(backupPath, originalBytes);
        return backupPath;
    }

    private ProfilesDocument LoadProfilesDocument()
    {
        if (!File.Exists(_profilesPath))
        {
            return new ProfilesDocument();
        }

        string json = File.ReadAllText(_profilesPath, s_strictUtf8);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ProfilesDocument();
        }

        return JsonSerializer.Deserialize<ProfilesDocument>(json, s_jsonOptions) ?? new ProfilesDocument();
    }

    private Dictionary<string, string> LoadKeysDocument()
    {
        if (!File.Exists(_keysPath))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        string json = File.ReadAllText(_keysPath, s_strictUtf8);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json, s_jsonOptions);
        return parsed is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
    }

    private void SaveProfilesDocument(ProfilesDocument document)
    {
        string json = JsonSerializer.Serialize(document, s_jsonOptions) + "\n";
        WriteBytesAtomic(_profilesPath, s_strictUtf8.GetBytes(json));
    }

    private void SaveKeysDocument(Dictionary<string, string> keys)
    {
        string json = JsonSerializer.Serialize(keys, s_jsonOptions) + "\n";
        WriteBytesAtomic(_keysPath, s_strictUtf8.GetBytes(json));
    }

    private static void WriteBytesAtomic(string destinationPath, ReadOnlySpan<byte> content)
    {
        string directory = Path.GetDirectoryName(destinationPath)
            ?? throw new ArgumentException("目标路径缺少目录部分。", nameof(destinationPath));
        Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(
            directory,
            $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                FileOptions.SequentialScan))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static ModelProfile ToPublicProfile(
        StoredProfileEntry entry,
        string activeProfileId,
        IReadOnlyDictionary<string, string> keys)
    {
        bool hasKey = keys.TryGetValue(entry.Id, out string? encrypted) && !string.IsNullOrEmpty(encrypted);
        return new ModelProfile
        {
            Id = entry.Id,
            DisplayName = entry.DisplayName,
            ProviderKind = entry.ProviderKind,
            BaseUrl = entry.BaseUrl,
            ModelId = entry.ModelId,
            ReasoningEffort = entry.ReasoningEffort,
            CustomCliCommand = entry.CustomCliCommand,
            CustomCliArgs = entry.CustomCliArgs,
            ExtraHeadersJson = entry.ExtraHeadersJson,
            SystemPrompt = entry.SystemPrompt,
            HasApiKey = hasKey,
            MaskedApiKey = hasKey ? entry.MaskedApiKey : string.Empty,
            EnabledModels = entry.EnabledModelsConfigured || entry.EnabledModels.Count > 0
                ? NormalizeModelList(entry.EnabledModels)
                : (!string.IsNullOrWhiteSpace(entry.ModelId) ? new List<string> { entry.ModelId } : new List<string>()),
            EnabledModelsConfigured = entry.EnabledModelsConfigured,
            DiscoveredModels = NormalizeModelList(entry.DiscoveredModels),
            ModelContextLimits = NormalizeModelContextLimits(entry.ModelContextLimits),
            IsActive = string.Equals(entry.Id, activeProfileId, StringComparison.Ordinal),
            CreatedAtUtc = entry.CreatedAtUtc,
            UpdatedAtUtc = entry.UpdatedAtUtc
        };
    }

    private static Dictionary<string, int> NormalizeModelContextLimits(IReadOnlyDictionary<string, int>? limits)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (limits is null)
        {
            return result;
        }

        foreach (var kv in limits)
        {
            var key = kv.Key?.Trim();
            if (!string.IsNullOrWhiteSpace(key) && kv.Value >= 1024)
            {
                result[key] = kv.Value;
            }
        }

        return result;
    }

    private static List<string> NormalizeModelList(IEnumerable<string>? models)
    {
        if (models is null)
        {
            return new List<string>();
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in models)
        {
            var trimmed = item?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        return result;
    }

    private static string GenerateUniqueProfileId(
        string? displayName,
        IReadOnlyCollection<StoredProfileEntry> existingProfiles)
    {
        var slugBuilder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            bool lastWasHyphen = false;
            foreach (char ch in displayName.Trim().ToLowerInvariant())
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                {
                    slugBuilder.Append(ch);
                    lastWasHyphen = false;
                }
                else if (!lastWasHyphen && slugBuilder.Length > 0)
                {
                    slugBuilder.Append('-');
                    lastWasHyphen = true;
                }

                if (slugBuilder.Length >= 24)
                {
                    break;
                }
            }
        }

        string prefix = slugBuilder.ToString().Trim('-');
        if (string.IsNullOrEmpty(prefix))
        {
            prefix = "profile";
        }

        while (true)
        {
            string candidate = $"{prefix}-{Guid.NewGuid().ToString("N")[..8]}";
            if (!existingProfiles.Any(p => string.Equals(p.Id, candidate, StringComparison.Ordinal)))
            {
                return candidate;
            }
        }
    }

    private static string ResolveDefaultStoreDirectory() =>
        BDToolDataPaths.ResolveDefaultDataDirectory();

    private static string ResolveUserProfileDirectory()
    {
        string? userProfile = Environment.GetEnvironmentVariable("USERPROFILE");
        if (string.IsNullOrWhiteSpace(userProfile))
        {
            userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        if (string.IsNullOrWhiteSpace(userProfile))
        {
            userProfile = Environment.GetEnvironmentVariable("HOME");
        }

        return string.IsNullOrWhiteSpace(userProfile)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(userProfile);
    }

    private sealed class TomlLine
    {
        public TomlLine(string content, string ending)
        {
            Content = content;
            Ending = ending;
        }

        public string Content { get; set; }
        public string Ending { get; set; }
    }

    private sealed class ProfilesDocument
    {
        public string ActiveProfileId { get; set; } = string.Empty;
        public List<StoredProfileEntry> Profiles { get; set; } = new();
    }

    private sealed class StoredProfileEntry
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public ModelProviderKind ProviderKind { get; set; } = ModelProviderKind.OpenAiCompatible;
        public string BaseUrl { get; set; } = string.Empty;
        public string ModelId { get; set; } = string.Empty;
        public string ReasoningEffort { get; set; } = "medium";
        public string CustomCliCommand { get; set; } = string.Empty;
        public string CustomCliArgs { get; set; } = string.Empty;
        public string ExtraHeadersJson { get; set; } = "{}";
        public string SystemPrompt { get; set; } = string.Empty;
        public string MaskedApiKey { get; set; } = string.Empty;
        public List<string> EnabledModels { get; set; } = new();
        public bool EnabledModelsConfigured { get; set; }
        public List<string> DiscoveredModels { get; set; } = new();
        public Dictionary<string, int> ModelContextLimits { get; set; } = new(StringComparer.Ordinal);
        public DateTimeOffset CreatedAtUtc { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }
}
