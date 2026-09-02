using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using LingoCaption.Models;
using LingoCaption.Translation;

namespace LingoCaption.Tests;

public sealed class AliyunBatchSpeechTranscriptionServiceTests
{
    [Fact]
    public async Task TranscribeAsync_UploadsPollsAndDownloadsTimestampedSentences()
    {
        var handler = new QueuedHttpHandler(
            Json(HttpStatusCode.OK, """
                {"data":{"policy":"policy","signature":"signature","upload_dir":"dashscope-instant/test","upload_host":"https://upload.example.com","oss_access_key_id":"access","x_oss_object_acl":"private","x_oss_forbid_overwrite":"true"}}
                """),
            Json(HttpStatusCode.OK, "{}"),
            Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"PENDING"}}
                """),
            Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"RUNNING"}}
                """),
            Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"SUCCEEDED","result":{"transcription_url":"https://result.example.com/transcript.json"}}}
                """),
            Json(HttpStatusCode.OK, """
                {"transcripts":[{"channel_id":0,"sentences":[{"begin_time":1000,"end_time":2500,"language":"zh","text":"第一句话。"},{"begin_time":3000,"end_time":4200,"language":"en","text":"Second sentence."}]}]}
                """));
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(
            CreateOptions(),
            client,
            TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1, 2, 3, 4]);
            var segments = await service.TranscribeAsync(audioPath);

            Assert.Collection(
                segments,
                segment =>
                {
                    Assert.Equal(TimeSpan.FromSeconds(1), segment.Start);
                    Assert.Equal(TimeSpan.FromSeconds(2.5), segment.End);
                    Assert.Equal("第一句话。", segment.Text);
                },
                segment => Assert.Equal("Second sentence.", segment.Text));
            Assert.Equal(6, handler.Requests.Count);
            Assert.Contains(handler.Requests, request =>
                request.Method == HttpMethod.Post
                && request.Uri.Host == "upload.example.com"
                && request.ContentType?.StartsWith("multipart/form-data", StringComparison.Ordinal) == true
                && request.Version == HttpVersion.Version11
                && request.ExpectContinue == true);
            Assert.Contains(handler.Requests, request =>
                request.Uri.AbsolutePath.EndsWith("/transcription", StringComparison.Ordinal)
                && request.Headers.TryGetValue("X-DashScope-OssResourceResolve", out var value)
                && value.Contains("enable", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public async Task TranscribeAsync_ReturnsEmptyWhenCompletedAudioContainsNoSpeech()
    {
        var handler = new QueuedHttpHandler(
            Json(HttpStatusCode.OK, """
                {"data":{"policy":"policy","signature":"signature","upload_dir":"dashscope-instant/test","upload_host":"https://upload.example.com","oss_access_key_id":"access","x_oss_object_acl":"private","x_oss_forbid_overwrite":"true"}}
                """),
            Json(HttpStatusCode.OK, "{}"),
            Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"PENDING"}}
                """),
            Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"SUCCEEDED","result":{"transcription_url":"https://result.example.com/transcript.json"}}}
                """),
            Json(HttpStatusCode.OK, """
                {"transcripts":[{"channel_id":0,"sentences":[]}]}
                """));
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(
            CreateOptions(),
            client,
            TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1]);

            var segments = await service.TranscribeAsync(audioPath);

            Assert.Empty(segments);
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public void ParseTranscript_SortsAndDropsEmptySentences()
    {
        const string json = """
            {"transcripts":[{"sentences":[
              {"begin_time":2000,"end_time":2500,"language":"zh","text":"后"},
              {"begin_time":0,"end_time":1000,"language":"zh","text":"先"},
              {"begin_time":3000,"end_time":3500,"language":"zh","text":"  "}
            ]}]}
            """;

        var segments = AliyunBatchSpeechTranscriptionService.ParseTranscript(json);

        Assert.Equal(["先", "后"], segments.Select(segment => segment.Text));
    }

    [Fact]
    public async Task TranscribeAsync_RetriesPolicyRequestAfterRateLimit()
    {
        var rateLimited = Json(HttpStatusCode.TooManyRequests, "{}");
        rateLimited.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
        var handler = new QueuedHttpHandler(
            rateLimited,
            Json(HttpStatusCode.OK, """
                {"data":{"policy":"policy","signature":"signature","upload_dir":"dashscope-instant/test","upload_host":"https://upload.example.com","oss_access_key_id":"access","x_oss_object_acl":"private","x_oss_forbid_overwrite":"true"}}
                """),
            Json(HttpStatusCode.OK, "{}"),
            Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"PENDING"}}
                """),
            Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"SUCCEEDED","result":{"transcription_url":"https://result.example.com/transcript.json"}}}
                """),
            Json(HttpStatusCode.OK, """
                {"transcripts":[{"sentences":[{"begin_time":0,"end_time":1000,"language":"zh","text":"内容"}]}]}
                """));
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(CreateOptions(), client, TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1]);

            var segments = await service.TranscribeAsync(audioPath);

            Assert.Single(segments);
            Assert.Equal(6, handler.Requests.Count);
            Assert.Equal(handler.Requests[0].Uri, handler.Requests[1].Uri);
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public async Task TranscribeAsync_DoesNotRetryRejectedSubmission()
    {
        var handler = new QueuedHttpHandler(
            Json(HttpStatusCode.OK, """
                {"data":{"policy":"policy","signature":"signature","upload_dir":"dashscope-instant/test","upload_host":"https://upload.example.com","oss_access_key_id":"access","x_oss_object_acl":"private","x_oss_forbid_overwrite":"true"}}
                """),
            Json(HttpStatusCode.OK, "{}"),
            Json(HttpStatusCode.Unauthorized, "{\"message\":\"unauthorized\"}"));
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(CreateOptions(), client, TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1]);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.TranscribeAsync(audioPath));

            Assert.Contains("HTTP 401", error.Message, StringComparison.Ordinal);
            Assert.Equal(3, handler.Requests.Count);
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public async Task TranscribeAsync_RenewsPolicyAndRetriesInterruptedUpload()
    {
        var handler = new ScriptedHttpHandler(
            Respond(UploadPolicy("dashscope-instant/first")),
            InterruptUpload("远程主机强迫关闭了一个现有的连接。"),
            Respond(UploadPolicy("dashscope-instant/second")),
            AcceptUpload(),
            Respond(Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"PENDING"}}
                """)),
            Respond(Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"SUCCEEDED","result":{"transcription_url":"https://result.example.com/transcript.json"}}}
                """)),
            Respond(Json(HttpStatusCode.OK, """
                {"transcripts":[{"sentences":[{"begin_time":0,"end_time":1000,"language":"zh","text":"内容"}]}]}
                """)));
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(
            CreateOptions(),
            client,
            TimeSpan.Zero,
            TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1, 2, 3, 4]);

            var segments = await service.TranscribeAsync(audioPath);

            Assert.Single(segments);
            Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Get
                && request.Uri.AbsolutePath.EndsWith("/uploads", StringComparison.Ordinal)));
            Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Post
                && request.Uri.Host == "upload.example.com"));
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public async Task TranscribeAsync_ExplainsTransportFailureAfterUploadRetriesExhausted()
    {
        var handler = new ScriptedHttpHandler(
            Respond(UploadPolicy("dashscope-instant/first")),
            InterruptUpload("远程主机强迫关闭了一个现有的连接。"),
            Respond(UploadPolicy("dashscope-instant/second")),
            InterruptUpload("远程主机强迫关闭了一个现有的连接。"),
            Respond(UploadPolicy("dashscope-instant/third")),
            InterruptUpload("远程主机强迫关闭了一个现有的连接。"));
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(
            CreateOptions(),
            client,
            TimeSpan.Zero,
            TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1, 2, 3, 4]);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.TranscribeAsync(audioPath));

            Assert.Contains("网络连接中断", error.Message, StringComparison.Ordinal);
            Assert.Contains("自动重试 2 次", error.Message, StringComparison.Ordinal);
            Assert.Contains("远程主机强迫关闭", error.Message, StringComparison.Ordinal);
            Assert.Equal(6, handler.Requests.Count);
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public async Task TranscribeAsync_RenewsExpiredUploadPolicy()
    {
        var handler = new ScriptedHttpHandler(
            Respond(UploadPolicy("dashscope-instant/expired")),
            Respond(Json(HttpStatusCode.Forbidden, """
                <Error><Code>AccessDenied</Code><Message>Invalid according to Policy: Policy expired.</Message></Error>
                """)),
            Respond(UploadPolicy("dashscope-instant/fresh")),
            AcceptUpload(),
            Respond(Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"PENDING"}}
                """)),
            Respond(Json(HttpStatusCode.OK, """
                {"output":{"task_id":"task-1","task_status":"SUCCEEDED","result":{"transcription_url":"https://result.example.com/transcript.json"}}}
                """)),
            Respond(Json(HttpStatusCode.OK, """
                {"transcripts":[{"sentences":[{"begin_time":0,"end_time":1000,"language":"zh","text":"内容"}]}]}
                """)));
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(
            CreateOptions(),
            client,
            TimeSpan.Zero,
            TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1, 2, 3, 4]);

            var segments = await service.TranscribeAsync(audioPath);

            Assert.Single(segments);
            Assert.Equal(2, handler.Requests.Count(request => request.Method == HttpMethod.Get
                && request.Uri.AbsolutePath.EndsWith("/uploads", StringComparison.Ordinal)));
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public async Task TranscribeAsync_CancellationDoesNotRetryUpload()
    {
        var uploadStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptedHttpHandler(
            Respond(UploadPolicy("dashscope-instant/cancel")),
            async (_, cancellationToken) =>
            {
                uploadStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return Json(HttpStatusCode.OK, "{}");
            });
        using var client = new HttpClient(handler);
        var service = new AliyunBatchSpeechTranscriptionService(
            CreateOptions(),
            client,
            TimeSpan.Zero,
            TimeSpan.Zero);
        var audioPath = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(audioPath, [1, 2, 3, 4]);
            using var cancellation = new CancellationTokenSource();
            var task = service.TranscribeAsync(audioPath, cancellationToken: cancellation.Token);
            await uploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(2, handler.Requests.Count);
        }
        finally
        {
            File.Delete(audioPath);
        }
    }

    [Fact]
    public void ParseCurlOutput_ReturnsFinalStatusAndPreservesProviderBody()
    {
        const string output = "<Error>Policy expired.</Error>\r\n__LINGOCAPTION_HTTP_STATUS__:403";

        var result = AliyunBatchSpeechTranscriptionService.ParseCurlOutput(output);

        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("<Error>Policy expired.</Error>", result.Body);
    }

    [Fact]
    public async Task ReadCurlStandardErrorAsync_ReportsProgressAndPreservesErrors()
    {
        using var reader = new StringReader(
            "\r#=#=# 0.0%\r######## 12.5%\r################################ 50.0%"
            + "\r######################################################################## 100.0%\n"
            + "curl: (56) connection reset\r\n");
        var reported = new List<double>();

        var detail = await AliyunBatchSpeechTranscriptionService.ReadCurlStandardErrorAsync(
            reader,
            reported.Add,
            CancellationToken.None);

        Assert.Equal([0, 0.125, 0.5, 1], reported);
        Assert.Equal("curl: (56) connection reset", detail);
    }

    [Fact]
    public void EscapeCurlConfigurationValue_EscapesPathsQuotesAndLineBreaks()
    {
        var escaped = AliyunBatchSpeechTranscriptionService.EscapeCurlConfigurationValue(
            "C:\\临时目录\\\"音频\"\r\n.m4a");

        Assert.Equal("C:\\\\临时目录\\\\\\\"音频\\\"\\r\\n.m4a", escaped);
    }

    private static AliyunVideoSummaryOptions CreateOptions()
    {
        return new AliyunVideoSummaryOptions
        {
            ApiKey = "test-key",
            WorkspaceId = "test-workspace",
            Region = "cn-beijing",
            TranscriptionModel = "qwen3-asr-flash-filetrans",
            SummaryModel = "qwen3.7-flash"
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string content)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage UploadPolicy(string uploadDirectory)
    {
        return Json(HttpStatusCode.OK, $$$"""
            {"data":{"policy":"policy","signature":"signature","upload_dir":"{{{uploadDirectory}}}","upload_host":"https://upload.example.com","oss_access_key_id":"access","x_oss_object_acl":"private","x_oss_forbid_overwrite":"true","max_file_size_mb":1024}}
            """);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond(
        HttpResponseMessage response)
    {
        return (_, _) => Task.FromResult(response);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> AcceptUpload()
    {
        return async (request, cancellationToken) =>
        {
            _ = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            return Json(HttpStatusCode.OK, "{}");
        };
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> InterruptUpload(
        string message)
    {
        return async (request, cancellationToken) =>
        {
            _ = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            throw new HttpRequestException(
                "Error while copying content to a stream.",
                new IOException(message));
        };
    }

    private sealed class QueuedHttpHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);

        public List<RequestSnapshot> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(
                pair => pair.Key,
                pair => string.Join(",", pair.Value),
                StringComparer.OrdinalIgnoreCase);
            Requests.Add(new RequestSnapshot(
                request.Method,
                request.RequestUri!,
                request.Content?.Headers.ContentType?.ToString(),
                headers,
                request.Version,
                request.Headers.ExpectContinue));
            if (request.Content is not null)
            {
                _ = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            }

            return _responses.Dequeue();
        }
    }

    private sealed record RequestSnapshot(
        HttpMethod Method,
        Uri Uri,
        string? ContentType,
        IReadOnlyDictionary<string, string> Headers,
        Version Version,
        bool? ExpectContinue);

    private sealed class ScriptedHttpHandler(
        params Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>[] steps)
        : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _steps =
            new(steps);

        public List<RequestSnapshot> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var headers = request.Headers.ToDictionary(
                pair => pair.Key,
                pair => string.Join(",", pair.Value),
                StringComparer.OrdinalIgnoreCase);
            Requests.Add(new RequestSnapshot(
                request.Method,
                request.RequestUri!,
                request.Content?.Headers.ContentType?.ToString(),
                headers,
                request.Version,
                request.Headers.ExpectContinue));
            return _steps.Dequeue()(request, cancellationToken);
        }
    }
}
