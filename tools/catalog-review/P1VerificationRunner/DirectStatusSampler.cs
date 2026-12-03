using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BDTool.Tools.P1VerificationRunner;

internal sealed record DirectStatusSample(string Kind, int? HttpStatus, bool? Compiling);

/// <summary>
/// Candidate non-blocking Official direct status sampler for GET /api/editor_status.
/// Isolates proxy/redirect/cookie/decompression behavior, enforces bounded UTF-8 JSON parsing,
/// and validates Editor binding both before and after the HTTP exchange.
/// </summary>
internal static class DirectStatusSampler
{
    private const string DispatcherTimeoutError = "Editor Status Error";
    private const string DispatcherTimeoutDetails = "Failed to get editor status: Main thread operation timed out after 60000ms";
    private const int MaxBodyBytes = 64 * 1024;
    private static readonly Regex Token68Pattern = new(@"\A[A-Za-z0-9._~+/-]+=*\z", RegexOptions.CultureInvariant);

    public static SocketsHttpHandler CreateProductionHandler() => new()
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0,
        ResponseDrainTimeout = TimeSpan.Zero
    };

    public static DirectStatusSample Sample(
        int port,
        Action assertBinding,
        int deadlineMs,
        string bearerToken)
    {
        using var handler = CreateProductionHandler();
        return SampleCore(port, assertBinding, deadlineMs, bearerToken, handler);
    }

    internal static DirectStatusSample SampleCore(
        int port,
        Action assertBinding,
        int deadlineMs,
        string bearerToken,
        HttpMessageHandler handler)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentOutOfRangeException.ThrowIfLessThan(deadlineMs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(deadlineMs, 120_000);
        ArgumentNullException.ThrowIfNull(assertBinding);
        ArgumentNullException.ThrowIfNull(handler);

        if (string.IsNullOrEmpty(bearerToken) || bearerToken.Length > 1024 || !Token68Pattern.IsMatch(bearerToken))
        {
            throw new ArgumentException("Official Bearer token format is invalid.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/api/editor_status")
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        using var client = new HttpClient(handler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        try
        {
            assertBinding();
        }
        catch
        {
            return new DirectStatusSample("binding_error", null, null);
        }

        var kind = "binding_error";
        int? httpStatus = null;
        bool? compiling = null;
        using var deadline = new CancellationTokenSource(deadlineMs);
        HttpResponseMessage? response = null;
        try
        {
            response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .GetAwaiter().GetResult();
            httpStatus = (int)response.StatusCode;
            (kind, compiling) = ReadResponse(response, httpStatus.Value, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            kind = deadline.IsCancellationRequested ? "client_deadline" : "transport_error";
            compiling = null;
        }
        catch (HttpRequestException ex)
        {
            kind = ex.HttpRequestError is HttpRequestError.InvalidResponse
                or HttpRequestError.ConfigurationLimitExceeded
                or HttpRequestError.VersionNegotiationError
                or HttpRequestError.HttpProtocolError
                ? "protocol_error"
                : "transport_error";
            compiling = null;
        }
        catch
        {
            kind = "transport_error";
            compiling = null;
        }
        finally
        {
            try
            {
                response?.Dispose();
            }
            finally
            {
                try
                {
                    assertBinding();
                }
                catch
                {
                    kind = "binding_error";
                    httpStatus = null;
                    compiling = null;
                }
            }
        }

        return new DirectStatusSample(kind, httpStatus, compiling);
    }

    private static (string Kind, bool? Compiling) ReadResponse(
        HttpResponseMessage response,
        int httpStatus,
        CancellationToken cancellationToken)
    {
        var defaultKind = httpStatus == 200 ? "protocol_error" : "http_error";
        if (httpStatus is not (200 or 400))
        {
            return ("http_error", null);
        }

        var headers = response.Content.Headers;
        var contentType = headers.ContentType;
        if (contentType is null ||
            !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            (contentType.CharSet is not null &&
             !string.Equals(contentType.CharSet.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)) ||
            headers.ContentEncoding.Count > 0)
        {
            return (defaultKind, null);
        }

        if (headers.ContentLength > MaxBodyBytes)
        {
            return (defaultKind, null);
        }

        using var stream = response.Content.ReadAsStreamAsync(cancellationToken).GetAwaiter().GetResult();
        var buffer = new byte[MaxBodyBytes + 1];
        var used = 0;
        while (used <= MaxBodyBytes)
        {
            var read = stream.ReadAsync(buffer.AsMemory(used, buffer.Length - used), cancellationToken)
                .GetAwaiter().GetResult();
            if (read == 0)
            {
                break;
            }

            used += read;
        }

        if (used > MaxBodyBytes)
        {
            return (defaultKind, null);
        }

        try
        {
            _ = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetCharCount(buffer, 0, used);
        }
        catch (DecoderFallbackException)
        {
            return (defaultKind, null);
        }

        return ParseClassificationJson(buffer.AsMemory(0, used), httpStatus, defaultKind);
    }

    private static (string Kind, bool? Compiling) ParseClassificationJson(
        ReadOnlyMemory<byte> utf8,
        int httpStatus,
        string defaultKind)
    {
        try
        {
            using var document = JsonDocument.Parse(utf8);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (defaultKind, null);
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!fields.TryAdd(property.Name, property.Value))
                {
                    return (defaultKind, null);
                }
            }

            if (httpStatus == 200)
            {
                if (fields.TryGetValue("compiling", out var compilingElement) &&
                    compilingElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return ("status", compilingElement.GetBoolean());
                }

                return ("protocol_error", null);
            }

            if (fields.TryGetValue("error", out var errorElement) &&
                fields.TryGetValue("errorDetails", out var detailsElement) &&
                errorElement.ValueKind == JsonValueKind.String &&
                detailsElement.ValueKind == JsonValueKind.String &&
                string.Equals(errorElement.GetString(), DispatcherTimeoutError, StringComparison.Ordinal) &&
                string.Equals(detailsElement.GetString(), DispatcherTimeoutDetails, StringComparison.Ordinal))
            {
                return ("dispatcher_timeout", null);
            }

            return ("http_error", null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (defaultKind, null);
        }
    }
}
