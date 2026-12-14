using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using BDTool.Contracts.Workbench;

namespace BDTool.Orchestration.Workbench;

internal static class OpenCodeProfileConfig
{
    internal static string Apply(ProcessStartInfo start, ModelProfile profile, string model, string? key)
    {
        if (!string.IsNullOrWhiteSpace(model) && model.StartsWith("agg::", StringComparison.Ordinal))
        {
            var parts = model.Split("::", 3, StringSplitOptions.None);
            if (parts.Length == 3 && !string.IsNullOrWhiteSpace(parts[2]))
            {
                model = parts[2].Trim();
            }
        }

        var (package, endpoint, suffix) = profile.ProviderKind switch
        {
            ModelProviderKind.OpenAiCompatible => ("@ai-sdk/openai-compatible", DirectLlmAgentRunner.BuildOpenAiCompatibleEndpoint(profile.BaseUrl), "/chat/completions"),
            ModelProviderKind.OpenAiResponses => ("@ai-sdk/openai", DirectLlmAgentRunner.BuildOpenAiResponsesEndpoint(profile.BaseUrl), "/responses"),
            ModelProviderKind.Anthropic => ("@ai-sdk/anthropic", DirectLlmAgentRunner.BuildAnthropicEndpoint(profile.BaseUrl), "/messages"),
            ModelProviderKind.Gemini => ("@ai-sdk/google", DirectLlmAgentRunner.BuildGeminiEndpoint(profile.BaseUrl, model), "/models/"),
            _ => throw new InvalidOperationException("该客户端配置不是 HTTP 模型服务。")
        };
        var suffixIndex = endpoint.LastIndexOf(suffix, StringComparison.OrdinalIgnoreCase);
        if (suffixIndex < 0 || string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException("客户端模型配置的地址或模型 ID 无效。");
        var baseUrl = endpoint[..suffixIndex];
        var providerId = "bdtool-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile.Id)))[..16];
        var options = new JsonObject { ["baseURL"] = baseUrl };
        start.Environment["BDTOOL_PROFILE_API_KEY"] = key ?? string.Empty;
        options["apiKey"] = "{env:BDTOOL_PROFILE_API_KEY}";
        if (!string.IsNullOrWhiteSpace(profile.ExtraHeadersJson) && JsonNode.Parse(profile.ExtraHeadersJson) is JsonObject headers)
        {
            var references = new JsonObject();
            foreach (var (name, value) in headers)
            {
                var variable = $"BDTOOL_PROFILE_HEADER_{references.Count}";
                start.Environment[variable] = value?.GetValue<string>() ?? string.Empty;
                references[name] = "{env:" + variable + "}";
            }
            options["headers"] = references;
        }
        start.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var inherited);
        var config = string.IsNullOrWhiteSpace(inherited) ? new JsonObject() : JsonNode.Parse(inherited)!.AsObject();
        var providers = (config["provider"] ??= new JsonObject()).AsObject();
        var wireModel = profile.ProviderKind == ModelProviderKind.Gemini && model.StartsWith("models/", StringComparison.Ordinal) ? model[7..] : model;
        providers[providerId] = new JsonObject
        {
            ["name"] = profile.DisplayName,
            ["npm"] = package,
            ["options"] = options,
            ["models"] = new JsonObject { [wireModel] = new JsonObject { ["name"] = model } }
        };
        var selected = $"{providerId}/{wireModel}";
        config["model"] = selected;
        config["small_model"] = selected;
        start.Environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
        return selected;
    }
}
