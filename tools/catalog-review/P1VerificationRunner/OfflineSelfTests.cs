using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace BDTool.Tools.P1VerificationRunner;

internal static class OfflineSelfTests
{
    public static int RunAll()
    {
        var handler = DirectStatusSampler.CreateProductionHandler();
        try
        {
            AssertFact(
                !handler.UseProxy &&
                !handler.AllowAutoRedirect &&
                !handler.UseCookies &&
                handler.AutomaticDecompression == DecompressionMethods.None &&
                handler.MaxResponseHeadersLength == 16 &&
                handler.MaxResponseDrainSize == 0 &&
                handler.ResponseDrainTimeout == TimeSpan.Zero,
                "production handler",
                "network and drain constraints");
        }
        finally
        {
            handler.Dispose();
        }

        var caseCount = RunClassificationCases();
        var (windowCases, invalidStreamCases) = RunCompilationWindowCases();
        var gateCases = RunProcessGateCases();

        Console.WriteLine(
            $"PASS: {caseCount} classification cases, {windowCases} window decisions, {invalidStreamCases} invalid streams, {gateCases} process-gate cases (offline, no sockets, no Unity).");
        return 0;
    }

    private static int RunClassificationCases()
    {
        const string signature = """{"message":null,"error":"Editor Status Error","errorDetails":"Failed to get editor status: Main thread operation timed out after 60000ms","executedAt":"2026-12-01T00:00:00Z"}""";
        var count = 0;

        void Check(string name, string expectedKind, int? expectedStatus, Action<FakeStatusHandler>? configure = null,
            bool? expectedCompiling = null, int deadlineMs = 5000, int? failBindingAt = null,
            int? expectedBytesRead = null, bool expectReadCalled = false)
        {
            using var fake = new FakeStatusHandler();
            configure?.Invoke(fake);
            var bindingCalls = new List<int>();
            var sample = DirectStatusSampler.SampleCore(
                49231,
                () =>
                {
                    bindingCalls.Add(fake.Sends);
                    if (failBindingAt == bindingCalls.Count)
                    {
                        throw new InvalidOperationException("private-synthetic-detail");
                    }
                },
                deadlineMs,
                "offline-token=",
                fake);

            AssertFact(sample.Kind == expectedKind, name, $"kind expected {expectedKind}, got {sample.Kind}");
            AssertFact(sample.HttpStatus == expectedStatus, name, $"httpStatus expected {expectedStatus}, got {sample.HttpStatus}");
            if (expectedKind == "status")
            {
                AssertFact(sample.Compiling == (expectedCompiling ?? false), name, "compiling boolean mismatch");
            }
            else
            {
                AssertFact(sample.Compiling is null, name, "non-status must keep compiling null");
            }

            if (failBindingAt == 1)
            {
                AssertFact(fake.Sends == 0 && bindingCalls.SequenceEqual([0]), name, "pre-binding failure must not send");
            }
            else
            {
                AssertFact(fake.Sends == 1 && fake.RequestMatches && bindingCalls.SequenceEqual([0, 1]),
                    name, "GET /api/editor_status + Bearer + pre/post binding assertions");
            }

            if (expectedBytesRead is not null)
            {
                AssertFact(fake.Body.BytesRead == expectedBytesRead.Value, name, $"bytesRead expected {expectedBytesRead}, got {fake.Body.BytesRead}");
            }

            if (expectReadCalled)
            {
                AssertFact(fake.Body.ReadCalls == 1, name, "expected body read failure stage");
            }

            count++;
        }

        Check("boolean true", "status", 200,
            f => f.SetBody("""{"compiling":true,"projectPath":"private-synthetic-detail"}"""),
            expectedCompiling: true);
        Check("boolean false", "status", 200,
            f => { f.MediaType = """application/json; charset="UTF-8" """; });
        Check("real dispatcher signature", "dispatcher_timeout", 400,
            f => { f.WireStatus = 400; f.SetBody(signature); });
        Check("wrong duration", "http_error", 400,
            f => { f.WireStatus = 400; f.SetBody(signature.Replace("60000ms", "5000ms")); });
        Check("substring is not a signature", "http_error", 400,
            f => { f.WireStatus = 400; f.SetBody(signature.Replace("60000ms", "60000ms (spoof)")); });
        Check("wrong error", "http_error", 400,
            f => { f.WireStatus = 400; f.SetBody(signature.Replace("Editor Status Error", "Bad Request")); });
        Check("missing error", "http_error", 400,
            f => { f.WireStatus = 400; f.SetBody("""{"errorDetails":"Failed to get editor status: Main thread operation timed out after 60000ms"}"""); });
        Check("duplicate error", "http_error", 400,
            f => { f.WireStatus = 400; f.SetBody(signature.Replace("\"message\":null", "\"error\":\"Editor Status Error\"")); });
        Check("status code required for timeout", "protocol_error", 200,
            f => f.SetBody(signature));
        Check("auth rejected", "http_error", 401,
            f => { f.WireStatus = 401; f.SetBody(signature); }, expectedBytesRead: 0);
        Check("redirect not followed", "http_error", 302,
            f => { f.WireStatus = 302; f.SetBody(signature); }, expectedBytesRead: 0);
        Check("generic 400 with non-JSON", "http_error", 400,
            f => { f.WireStatus = 400; f.MediaType = "text/html"; f.SetBody(signature); }, expectedBytesRead: 0);
        Check("unexpected server error", "http_error", 500,
            f => { f.WireStatus = 500; }, expectedBytesRead: 0);
        Check("malformed 400 JSON", "http_error", 400,
            f => { f.WireStatus = 400; f.SetBody("{"); });

        string[] invalid200Shapes =
        [
            "{}", "{\"Compiling\":true}", "{\"compiling\":null}", "{\"compiling\":\"true\"}",
            "{\"compiling\":1}", "{\"data\":{\"compiling\":true}}", "[{\"compiling\":true}]",
            "{\"compiling\":true,\"compiling\":false}", "{\"compiling\":", ""
        ];
        foreach (var invalid in invalid200Shapes)
        {
            Check("invalid 200 shape", "protocol_error", 200, f => f.SetBody(invalid));
        }

        var invalidUtf8 = Encoding.UTF8.GetBytes("{\"compiling\":true,\"ignored\":\"")
            .Concat([(byte)0xff, (byte)'"', (byte)'}']).ToArray();
        Check("invalid UTF-8", "protocol_error", 200, f => f.SetBytes(invalidUtf8));
        Check("invalid escaped key", "protocol_error", 200, f => f.SetBody("""{"\uD800":0,"compiling":true}"""));
        Check("invalid escaped error details", "http_error", 400,
            f => { f.WireStatus = 400; f.SetBody(signature.Replace("60000ms", "\\uD800")); });
        Check("missing media type", "protocol_error", 200,
            f => { f.MediaType = null; }, expectedBytesRead: 0);
        Check("wrong media", "protocol_error", 200,
            f => { f.MediaType = "text/plain"; }, expectedBytesRead: 0);
        Check("wrong charset", "protocol_error", 200,
            f => { f.MediaType = "application/json; charset=utf-16"; }, expectedBytesRead: 0);
        Check("declared oversize", "protocol_error", 200,
            f => { f.ContentLength = 64 * 1024 + 1; }, expectedBytesRead: 0);

        const string baseJson = "{\"compiling\":false}";
        Check("at stream limit", "status", 200,
            f => f.SetBody(baseJson.PadRight(64 * 1024)), expectedBytesRead: 64 * 1024);
        Check("stream oversize", "protocol_error", 200,
            f => f.SetBody(baseJson.PadRight(65 * 1024)), expectedBytesRead: 64 * 1024 + 1);
        Check("header deadline", "client_deadline", null,
            f => { f.Mode = "delay-headers"; }, deadlineMs: 150, expectedBytesRead: 0);
        Check("body deadline", "client_deadline", 200,
            f => { f.DelayBody = true; }, deadlineMs: 150, expectReadCalled: true);
        Check("unrelated cancellation", "transport_error", null,
            f => { f.Mode = "foreign-cancel"; });
        Check("connection error", "transport_error", null,
            f => { f.Mode = "connection-error"; });
        Check("invalid HTTP", "protocol_error", null,
            f => { f.Mode = "invalid-http"; });
        Check("failed body read", "transport_error", 200,
            f => { f.FailBody = true; }, expectReadCalled: true);
        Check("pre-binding failure", "binding_error", null, failBindingAt: 1);
        Check("post-binding failure supersedes 200", "binding_error", null, failBindingAt: 2);
        Check("post-binding failure supersedes 400", "binding_error", null,
            f => { f.WireStatus = 400; f.SetBody(signature); }, failBindingAt: 2);
        Check("post-binding failure supersedes deadline", "binding_error", null,
            f => { f.Mode = "delay-headers"; }, deadlineMs: 150, failBindingAt: 2);

        return count;
    }

    private static (int WindowCases, int InvalidStreams) RunCompilationWindowCases()
    {
        const string id = "00000000000000000000000000000001";
        const string other = "00000000000000000000000000000002";
        var r = $"2026-12-01T00:00:00.0000000Z\t{id}\trequested\n";
        var b = $"2026-12-01T00:00:01.0000000Z\t{id}\tbegin\n";
        var e = $"2026-12-01T00:00:02.0000000Z\t{id}\tend\n";

        var req = CompilationWindowValidator.ParseEvents(r);
        var open = CompilationWindowValidator.ParseEvents(r + b);
        var end = CompilationWindowValidator.ParseEvents(r + b + e);
        var otherEnd = CompilationWindowValidator.ParseEvents((r + b + e).Replace(id, other));

        var yes = new DirectStatusSample("status", 200, true);
        var no = new DirectStatusSample("status", 200, false);
        var deadline = new DirectStatusSample("client_deadline", null, null);

        (bool Expected, CompilationEventPrefix Before, DirectStatusSample Sample, CompilationEventPrefix After, CompilationEventPrefix Final)[] cases =
        [
            (true, open, yes, open, end),
            (false, req, yes, open, end),
            (false, open, yes, end, end),
            (false, open, no, open, end),
            (false, open, yes, open, open),
            (false, open, yes, open, otherEnd),
            (false, open, deadline, open, end)
        ];

        for (var i = 0; i < cases.Length; i++)
        {
            var c = cases[i];
            var actual = CompilationWindowValidator.IsValidWindowSample(c.Before, c.Sample, c.After, c.Final);
            AssertFact(actual == c.Expected, $"window case {i}", $"expected {c.Expected}, got {actual}");
        }

        string[] bad =
        [
            r + b + e.TrimEnd(),
            r + e,
            r + b + e.Replace(id, other),
            r + b + e + e,
            r + b.Replace("00:00:01", "00:00:02") + e.Replace("00:00:02", "00:00:01")
        ];

        foreach (var text in bad)
        {
            var rejected = false;
            try
            {
                _ = CompilationWindowValidator.ParseEvents(text);
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }

            AssertFact(rejected, "invalid event stream", "expected rejection");
        }

        return (cases.Length, bad.Length);
    }

    private static int RunProcessGateCases()
    {
        const string editorExe = @"D:\Unity文件夹\6000.6.0f1\Editor\Unity.exe";
        const string project = @"E:\AI\BDTools\unity-verification\00000000000000000000000000000001\UnityProject";
        const string otherProject = @"E:\AI\BDTools\unity-verification\00000000000000000000000000000002\UnityProject";
        var start = DateTimeOffset.UtcNow;

        var hubHelper = new UnityProcessSnapshot(
            34152, 14384, @"D:\UnityHub\Unity Hub\resources\unity.exe",
            "\"D:\\UnityHub\\Unity Hub\\resources\\unity.exe\" serve", start);
        var mainEditor = new UnityProcessSnapshot(
            20001, 1000, editorExe,
            $"\"{editorExe}\" -batchmode -nographics -projectPath \"{project}\"", start);
        var ownedWorker = new UnityProcessSnapshot(
            20002, 20001, editorExe,
            $"\"{editorExe}\" -adb2 -batchMode -name AssetImportWorkerHW0 -projectPath \"{project}\" -parentPid 20001", start);
        var foreignWorker = new UnityProcessSnapshot(
            20003, 99999, editorExe,
            $"\"{editorExe}\" -adb2 -batchMode -name AssetImportWorkerHW0 -projectPath \"{project}\" -parentPid 99999", start);
        var externalEditor = new UnityProcessSnapshot(
            20004, 1000, editorExe,
            $"\"{editorExe}\" -batchmode -projectPath \"{otherProject}\"", start);

        var (workers0, hubs0) = IsolatedEditorGate.EvaluateUnityProcessGate([hubHelper], null, null, null, null);
        AssertFact(workers0 == 0 && hubs0 == 1, "pre-run ignores Hub helper", "expected 0 editors, 1 hub");

        var (workers1, hubs1) = IsolatedEditorGate.EvaluateUnityProcessGate(
            [hubHelper, mainEditor, ownedWorker], 20001, editorExe, project, start);
        AssertFact(workers1 == 1 && hubs1 == 1, "online accepts strictly owned worker", "expected 1 owned worker");

        AssertThrows(() => IsolatedEditorGate.EvaluateUnityProcessGate([externalEditor], null, null, null, null),
            "pre-run rejects external Editor");
        AssertThrows(() => IsolatedEditorGate.EvaluateUnityProcessGate(
            [mainEditor, foreignWorker], 20001, editorExe, project, start),
            "online rejects foreign worker");
        AssertThrows(() => IsolatedEditorGate.EvaluateUnityProcessGate(
            [mainEditor, externalEditor], 20001, editorExe, project, start),
            "online rejects second external Editor");

        return 5;
    }

    private static void AssertThrows(Action action, string name)
    {
        var threw = false;
        try
        {
            action();
        }
        catch (InvalidOperationException)
        {
            threw = true;
        }

        AssertFact(threw, name, "expected InvalidOperationException");
    }

    private static void AssertFact(bool condition, string testCase, string check)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Offline test failed: {testCase} / {check}");
        }
    }

    private sealed class FakeStatusHandler : HttpMessageHandler
    {
        private byte[] _bodyBytes = Encoding.UTF8.GetBytes("{\"compiling\":false}");
        public int WireStatus { get; set; } = 200;
        public string Mode { get; set; } = "normal";
        public string? MediaType { get; set; } = "application/json";
        public long? ContentLength { get; set; }
        public bool DelayBody { get; set; }
        public bool FailBody { get; set; }
        public int Sends { get; private set; }
        public bool RequestMatches { get; private set; }
        public BodyStream Body { get; private set; } = new([]);

        public void SetBody(string text) => _bodyBytes = Encoding.UTF8.GetBytes(text);
        public void SetBytes(byte[] bytes) => _bodyBytes = bytes;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sends++;
            RequestMatches =
                request.Method == HttpMethod.Get &&
                request.Content is null &&
                request.RequestUri?.AbsoluteUri == "http://127.0.0.1:49231/api/editor_status" &&
                request.Version == HttpVersion.Version11 &&
                request.VersionPolicy == HttpVersionPolicy.RequestVersionExact &&
                request.Headers.Authorization?.Scheme == "Bearer" &&
                request.Headers.Authorization?.Parameter == "offline-token=";

            if (Mode == "delay-headers")
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Mode == "foreign-cancel")
            {
                throw new OperationCanceledException("private-synthetic-detail");
            }

            if (Mode == "connection-error")
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "private-synthetic-detail");
            }

            if (Mode == "invalid-http")
            {
                throw new HttpRequestException(HttpRequestError.InvalidResponse, "private-synthetic-detail");
            }

            Body = new BodyStream(_bodyBytes) { Delay = DelayBody, Fail = FailBody };
            var response = new HttpResponseMessage((HttpStatusCode)WireStatus)
            {
                Content = new StreamContent(Body)
            };

            if (!string.IsNullOrEmpty(MediaType))
            {
                response.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(MediaType.Trim());
            }

            if (ContentLength is not null)
            {
                response.Content.Headers.ContentLength = ContentLength.Value;
            }

            if (WireStatus == 302)
            {
                response.Headers.Location = new Uri("http://different.invalid/forbidden");
            }

            return response;
        }
    }

    private sealed class BodyStream(byte[] body) : MemoryStream(body, writable: false)
    {
        public int ReadCalls { get; private set; }
        public int BytesRead { get; private set; }
        public bool Delay { get; init; }
        public bool Fail { get; init; }
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            if (Delay)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            if (Fail)
            {
                throw new IOException("private-synthetic-detail");
            }

            cancellationToken.ThrowIfCancellationRequested();
            var toRead = Math.Min(buffer.Length, 4096);
            var read = base.Read(buffer.Span[..toRead]);
            BytesRead += read;
            return read;
        }
    }
}
