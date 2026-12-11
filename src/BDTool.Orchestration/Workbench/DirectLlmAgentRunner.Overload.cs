using System.Text.Json;
using BDTool.Contracts.Workbench;

namespace BDTool.Orchestration.Workbench;

public sealed partial class DirectLlmAgentRunner
{
    internal const string OverloadedBeforeOutput = "provider_overloaded_before_output";

    private sealed class ProviderHttpFailure(string message, System.Net.HttpStatusCode status) : HttpRequestException(message, null, status);

    private sealed class ProviderStreamFailure(string message, int? status, string stage = "stream_error", Exception? innerException = null)
        : InvalidOperationException(message, innerException)
    {
        public int? Status { get; } = status;
        public string Stage { get; } = stage;
    }

    private sealed class ProviderOverload(string stage, int? status) : Exception("Model provider reported overload.")
    {
        public string Stage { get; } = stage;
        public int? Status { get; } = status;
    }

    // One instance per turn, shared across tool rounds, context recovery and HTTP retries.
    private sealed class ProviderProgress(ModelProviderKind kind)
    {
        public int Requests { get; set; }
        public int? Status { get; set; }
        private bool _outputPossible;
        public bool OutputPossible => _outputPossible;
        private ProviderOverload OverloadFailure() => new(_outputPossible ? "overload_output_possible" :
            Requests == 1 ? "overload_before_output" : "overload_after_prior_request", Status);
        public ProviderStreamFailure StreamFailure(string message, Exception? innerException = null) => new(
            message,
            Status,
            _outputPossible ? "stream_error_after_output" :
            Requests <= 1 ? "stream_error_before_output" : "stream_error_after_prior_request",
            innerException);

        public void CheckError(JsonElement error)
        {
            static bool Overload(string value) => value is "overloaded_error" or "model_overloaded" or "engine_overloaded" or "server_is_overloaded" or "overloaded";
            if (TryGetString(error, "code", out var code) && Overload(code) || TryGetString(error, "type", out var type) && Overload(type))
                throw OverloadFailure();
        }

        public void CheckStatus(int statusCode)
        {
            // Anthropic documents 529 as overloaded_error. Generic 429/502/503 are ambiguous.
            if (kind == ModelProviderKind.Anthropic && statusCode == 529)
                throw OverloadFailure();
        }

        public void Observe(JsonElement root, string eventName)
        {
            ObserveUsage(root);
            var type = TryGetString(root, "type", out var t) ? t : eventName;
            if (kind == ModelProviderKind.OpenAiCompatible)
            {
                if (root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array)
                {
                    foreach (var choice in choices.EnumerateArray())
                    {
                        if (TryGetString(choice, "finish_reason", out _) || !choice.TryGetProperty("delta", out var delta) ||
                            delta.ValueKind != JsonValueKind.Object || delta.EnumerateObject().Any(IsChatOutput))
                            _outputPossible = true;
                    }
                }
                if (root.TryGetProperty("error", out var error)) CheckError(error);
            }
            else if (kind == ModelProviderKind.OpenAiResponses)
            {
                if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
                {
                    if (response.TryGetProperty("output", out var output) &&
                        !(output.ValueKind == JsonValueKind.Array && output.GetArrayLength() == 0)) _outputPossible = true;
                    if (type == "response.failed" && response.TryGetProperty("error", out var failure)) CheckError(failure);
                }
                if (type is "error" or "response.failed")
                {
                    if (root.TryGetProperty("error", out var error)) CheckError(error);
                    CheckError(root);
                }
                else if (type is not ("response.created" or "response.in_progress" or "response.queued")) _outputPossible = true;
            }
            else if (kind == ModelProviderKind.Gemini)
            {
                if (root.TryGetProperty("error", out var error)) CheckError(error);
                if (root.TryGetProperty("candidates", out var candidates) && candidates.ValueKind == JsonValueKind.Array)
                {
                    foreach (var candidate in candidates.EnumerateArray())
                    {
                        if (TryGetString(candidate, "finishReason", out _) ||
                            candidate.TryGetProperty("content", out var content) &&
                            content.TryGetProperty("parts", out var parts) &&
                            parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() > 0)
                            _outputPossible = true;
                    }
                }
            }
            else if (type == "error")
            {
                if (root.TryGetProperty("error", out var error)) CheckError(error);
                CheckError(root);
            }
            else if (type == "message_start")
            {
                if (root.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content) &&
                    !(content.ValueKind == JsonValueKind.Array && content.GetArrayLength() == 0)) _outputPossible = true;
            }
            else if (type != "ping") _outputPossible = true;
        }

        public void ObserveUsage(JsonElement root)
        {
            if (HasUsage(root) ||
                kind == ModelProviderKind.OpenAiResponses && root.TryGetProperty("response", out var response) && HasUsage(response) ||
                kind == ModelProviderKind.Anthropic && root.TryGetProperty("message", out var message) && HasUsage(message) ||
                kind == ModelProviderKind.Gemini && root.TryGetProperty("usageMetadata", out var meta) && ContainsPositiveMeasurement(meta))
                _outputPossible = true;
        }

        private static bool HasUsage(JsonElement envelope) => envelope.ValueKind == JsonValueKind.Object &&
            envelope.TryGetProperty("usage", out var usage) && ContainsPositiveMeasurement(usage);

        // Input/cache usage, tool counters and fractional charges can precede the first visible delta.
        // Inspect only the provider's usage envelope, never model text or tool arguments.
        private static bool ContainsPositiveMeasurement(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().Any(p => ContainsPositiveMeasurement(p.Value)),
            JsonValueKind.Array => value.EnumerateArray().Any(ContainsPositiveMeasurement),
            JsonValueKind.Number => value.TryGetDouble(out var number) && number > 0,
            _ => false
        };

        private static bool IsChatOutput(JsonProperty property) => property.Name != "role" &&
            property.Value.ValueKind != JsonValueKind.Null &&
            (property.Value.ValueKind != JsonValueKind.String || property.Value.GetString() != "");
    }
}
