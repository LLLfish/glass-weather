using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace GlassWeather.Core.Tests;

public sealed class NvidiaOverlayTests
{
    [Fact]
    public void AutoHideLatchesOnEitherFlagAndOnlyReleasesWhenBothAreFalse()
    {
        var latch = new NvidiaAutoHideLatch();
        Assert.True(latch.Update(new NvidiaOverlayState(false, true)));
        Assert.True(latch.Update(null));
        Assert.True(latch.Update(new NvidiaOverlayState(false, null)));
        Assert.False(latch.Update(new NvidiaOverlayState(false, false)));
        Assert.False(latch.Hidden);
        Assert.True(latch.Update(new NvidiaOverlayState(true, false)));
        Assert.True(latch.Update(new NvidiaOverlayState(null, null)));   // no status is not "off"
        Assert.True(latch.Hidden);
        latch.Reset();
        Assert.False(latch.Hidden);
    }

    [Fact]
    public async Task ReadsTheTwoCaptureFlagsAndNegotiatesTheSession()
    {
        var handler = new NvidiaMcpHandler
        {
            Structured = """{"instantReplayEnabled":false,"highlightsEnabled":true,"desktopCapture":true,"overlayView":"closed"}""",
        };
        using var client = new NvidiaOverlayClient(new HttpClient(handler));

        var state = await client.ReadAsync();

        Assert.NotNull(state);
        Assert.False(state!.Value.InstantReplayEnabled);
        Assert.True(state.Value.HighlightsEnabled);
        Assert.True(state.Value.IsCapturing);
        Assert.False(state.Value.IsInactive);
        Assert.Equal(["initialize", "notifications/initialized", "tools/call"], handler.Methods);
        Assert.Equal("session-1", handler.CallSession);
        Assert.Equal("2025-11-25", handler.CallProtocol);
        Assert.Equal("nvapp_overlay_get_status", handler.CalledTool);
    }

    [Theory]
    [InlineData("""{"instantReplayEnabled":false,"highlightsEnabled":false}""", false, false, true)]
    [InlineData("""{"highlightsEnabled":true}""", null, true, false)]
    [InlineData("""{"instantReplayEnabled":true}""", true, null, false)]
    [InlineData("""{"instantReplayEnabled":false}""", false, null, false)]
    public async Task MissingFieldsAreNotMistakenForFalse(string fields, bool? replay, bool? highlights, bool inactive)
    {
        var handler = new NvidiaMcpHandler { Structured = fields };
        using var client = new NvidiaOverlayClient(new HttpClient(handler));

        var state = await client.ReadAsync();

        Assert.NotNull(state);
        Assert.Equal(replay, state!.Value.InstantReplayEnabled);
        Assert.Equal(highlights, state.Value.HighlightsEnabled);
        Assert.True(state.Value.HasStatus);
        Assert.Equal(inactive, state.Value.IsInactive);
    }

    [Fact]
    public async Task MissingBothFieldsOrAnErrorIsNotUsableStatus()
    {
        var handler = new NvidiaMcpHandler { Structured = """{"desktopCapture":true,"overlayView":"closed"}""" };
        using var client = new NvidiaOverlayClient(new HttpClient(handler));
        Assert.Null(await client.ReadAsync());

        handler.Structured = """{"instantReplayEnabled":false,"highlightsEnabled":false}""";
        handler.IsError = true;
        Assert.Null(await client.ReadAsync());
        Assert.Single(handler.Methods, m => m == "initialize");
    }

    [Fact]
    public async Task ReadsStatusFromOlderTextOnlyReply()
    {
        var handler = new NvidiaMcpHandler
        {
            Structured = null,
            Text = "Here's the NVIDIA Overlay status:\nhighlightsEnabled: false, instantReplayEnabled: true, overlayView: \"closed\"",
        };
        using var client = new NvidiaOverlayClient(new HttpClient(handler));

        var state = await client.ReadAsync();

        Assert.NotNull(state);
        Assert.True(state!.Value.InstantReplayEnabled);
        Assert.False(state.Value.HighlightsEnabled);
    }

    [Fact]
    public async Task ReadsTheStatusFromAnEventStreamAndIgnoresOtherMessages()
    {
        var handler = new NvidiaMcpHandler
        {
            EventStream = true,
            Structured = """{"instantReplayEnabled":true,"highlightsEnabled":false}""",
        };
        using var client = new NvidiaOverlayClient(new HttpClient(handler));

        var state = await client.ReadAsync();

        Assert.NotNull(state);
        Assert.True(state!.Value.IsCapturing);
    }

    [Fact]
    public async Task ReconnectsWithANewSessionAfterTheServerRestarts()
    {
        var handler = new NvidiaMcpHandler
        {
            Structured = """{"instantReplayEnabled":false,"highlightsEnabled":false}""",
        };
        using var client = new NvidiaOverlayClient(new HttpClient(handler));
        Assert.NotNull(await client.ReadAsync());

        handler.DropNextCall = true;
        Assert.Null(await client.ReadAsync());
        handler.Structured = """{"instantReplayEnabled":true,"highlightsEnabled":false}""";
        var state = await client.ReadAsync();

        Assert.NotNull(state);
        Assert.True(state!.Value.InstantReplayEnabled);
        Assert.Equal(2, handler.Methods.Count(m => m == "initialize"));
        Assert.Equal("session-2", handler.CallSession);
    }

    [Fact]
    public async Task KeepsTheSessionAndReadsRetryAfterWhenRateLimited()
    {
        var handler = new NvidiaMcpHandler();
        using var client = new NvidiaOverlayClient(new HttpClient(handler));
        Assert.NotNull(await client.ReadAsync());

        handler.RateLimitSeconds = 51;
        Assert.Null(await client.ReadAsync());
        Assert.Equal(TimeSpan.FromSeconds(51), client.RetryAfter);

        handler.RateLimitSeconds = null;
        handler.Structured = """{"instantReplayEnabled":true,"highlightsEnabled":false}""";
        var state = await client.ReadAsync();
        Assert.NotNull(state);
        Assert.True(state!.Value.IsCapturing);
        Assert.Null(client.RetryAfter);
        Assert.Single(handler.Methods, m => m == "initialize");
    }

    [Fact]
    public void ReadsBothSwitchesFromTheNvidiaOverlaySettingsSignal()
    {
        var root = Path.Combine(Path.GetTempPath(), "gw-nvidia-settings-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var file = Path.Combine(root, "ShareSettings.json");
        try
        {
            var inner = """{"shortcuts":{},"globalhighlights":{"enabled":true},"video":{"irEnabled":false,"irBufferLength":300}}""";
            File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<string, object?> { ["settings"] = inner }));
            var state = NvidiaOverlaySettings.ReadFile(file);
            Assert.NotNull(state);
            Assert.False(state!.Value.InstantReplayEnabled);
            Assert.True(state.Value.HighlightsEnabled);
            Assert.True(state.Value.IsCapturing);

            inner = """{"globalhighlights":{"enabled":false},"video":{"irEnabled":true}}""";
            File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<string, object?> { ["settings"] = inner }));
            state = NvidiaOverlaySettings.ReadFile(file);
            Assert.NotNull(state);
            Assert.True(state!.Value.InstantReplayEnabled);
            Assert.False(state.Value.HighlightsEnabled);

            File.WriteAllText(file, """{"settings":{"globalhighlights":{"enabled":false},"video":{"irEnabled":false}}}""");
            Assert.True(NvidiaOverlaySettings.ReadFile(file)!.Value.IsInactive);
            File.WriteAllText(file, """{"settings":"{\"globalhighlights\":{}}"}""");
            Assert.Null(NvidiaOverlaySettings.ReadFile(file));
            File.WriteAllText(file, "partial write");
            Assert.Null(NvidiaOverlaySettings.ReadFile(file));
            Assert.Null(NvidiaOverlaySettings.ReadFile(Path.Combine(root, "missing.json")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void DiscoversTheFallbackPortAndRejectsNonLoopbackFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "gw-nvidia-mcp-" + Guid.NewGuid().ToString("N"));
        var dir = Path.Combine(root, "NVIDIA Corporation", "NvAppMcpServer");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "server.json");
        try
        {
            Assert.Equal(NvidiaOverlayClient.DefaultEndpoint, NvidiaOverlayClient.DiscoverEndpoint(root));
            File.WriteAllText(file, """{"http":"http://127.0.0.1:13517/mcp/"}""");
            Assert.Equal("http://127.0.0.1:13517/mcp/", NvidiaOverlayClient.DiscoverEndpoint(root).ToString());
            File.WriteAllText(file, """{"http":"http://192.168.1.20:13508/mcp"}""");
            Assert.Equal(NvidiaOverlayClient.DefaultEndpoint, NvidiaOverlayClient.DiscoverEndpoint(root));
            File.WriteAllText(file, """{"http":"https://127.0.0.1:13508/mcp"}""");
            Assert.Equal(NvidiaOverlayClient.DefaultEndpoint, NvidiaOverlayClient.DiscoverEndpoint(root));
            File.WriteAllText(file, "not json");
            Assert.Equal(NvidiaOverlayClient.DefaultEndpoint, NvidiaOverlayClient.DiscoverEndpoint(root));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed class NvidiaMcpHandler : HttpMessageHandler
    {
        public string? Structured { get; set; } = """{"instantReplayEnabled":false,"highlightsEnabled":false}""";
        public string? Text { get; set; }
        public bool IsError { get; set; }
        public bool EventStream { get; set; }
        public bool DropNextCall { get; set; }
        public int? RateLimitSeconds { get; set; }
        public List<string> Methods { get; } = [];
        public string? CallSession { get; private set; }
        public string? CallProtocol { get; private set; }
        public string? CalledTool { get; private set; }
        private int sessions;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var root = body.RootElement;
            var method = root.GetProperty("method").GetString()!;
            Methods.Add(method);
            if (method == "initialize")
            {
                var session = "session-" + ++sessions;
                var reply = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["jsonrpc"] = "2.0", ["id"] = root.GetProperty("id").GetInt32(),
                    ["result"] = new Dictionary<string, object?>
                    {
                        ["protocolVersion"] = "2025-11-25",
                        ["capabilities"] = new Dictionary<string, object?> { ["tools"] = new Dictionary<string, object?> { ["listChanged"] = false } },
                        ["serverInfo"] = new Dictionary<string, object?> { ["name"] = "nvidia-app", ["version"] = "1.0.0" },
                    },
                });
                var init = Json(reply);
                init.Headers.TryAddWithoutValidation("Mcp-Session-Id", session);
                return init;
            }
            if (method == "notifications/initialized")
                return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("", Encoding.UTF8, "text/plain") };

            Assert.Equal("tools/call", method);
            var parameters = root.GetProperty("params");
            CalledTool = parameters.GetProperty("name").GetString();
            CallSession = request.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues) ? sessionValues.Single() : null;
            CallProtocol = request.Headers.TryGetValues("MCP-Protocol-Version", out var protocolValues) ? protocolValues.Single() : null;
            if (DropNextCall)
            {
                DropNextCall = false;
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("session ended") };
            }
            if (RateLimitSeconds is { } retryAfter)
            {
                var limited = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["jsonrpc"] = "2.0", ["id"] = root.GetProperty("id").GetInt32(),
                    ["error"] = new Dictionary<string, object?>
                    {
                        ["code"] = -32029,
                        ["message"] = $"Rate limited: too many tool calls. Try again in {retryAfter}s.",
                        ["data"] = new Dictionary<string, object?> { ["retryAfter"] = retryAfter },
                    },
                });
                return Json(limited);
            }
            object? structured = Structured == null ? null : JsonDocument.Parse(Structured).RootElement.Clone();
            var result = new Dictionary<string, object?>
            {
                ["content"] = Text == null
                    ? new[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = "status" } }
                    : new[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = Text } },
                ["structuredContent"] = structured,
                ["isError"] = IsError,
            };
            var json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0", ["id"] = root.GetProperty("id").GetInt32(), ["result"] = result,
            });
            if (!EventStream) return Json(json);
            var id = root.GetProperty("id").GetInt32();
            var events = ": keepalive\n\n" +
                "event: message\ndata: {\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{}}\n\n" +
                $"event: message\ndata: {{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"content\":[{{\"type\":\"text\",\"text\":\"status\"}}],\"structuredContent\":{Structured}}}}}\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }
}
