using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GlassWeather.Core;

/// <summary>The two NVIDIA background capture switches that compete with the widget's capture protection.</summary>
public readonly record struct NvidiaOverlayState(bool? InstantReplayEnabled, bool? HighlightsEnabled)
{
    public bool HasStatus => InstantReplayEnabled is not null || HighlightsEnabled is not null;
    public bool IsCapturing => InstantReplayEnabled is true || HighlightsEnabled is true;
    public bool IsInactive => InstantReplayEnabled is false && HighlightsEnabled is false;
}

/// <summary>
/// Auto-avoid is a latch: either capture switch turns it on, both must be explicitly off to release it. Missing or
/// unavailable status keeps the previous state so a dropped connection cannot reveal the card during a capture.
/// </summary>
public sealed class NvidiaAutoHideLatch
{
    public bool Hidden { get; private set; }

    public bool Update(NvidiaOverlayState? status)
    {
        if (status is { } known)
        {
            if (known.IsCapturing) Hidden = true;
            else if (known.IsInactive) Hidden = false;
        }
        return Hidden;
    }

    public void Reset() => Hidden = false;
}

/// <summary>
/// NVIDIA Overlay writes its two background-capture switches here as soon as they change. The file is an internal
/// format, so it is only a fast local signal; the MCP status read remains the periodic authority and also covers
/// versions where the file is absent or the shape changed.
/// </summary>
public static class NvidiaOverlaySettings
{
    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NVIDIA Corporation", "NVIDIA Overlay", "ShareSettings.json");

    public static NvidiaOverlayState? ReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var settings = doc.RootElement.Get("settings");
            if (settings.ValueKind == JsonValueKind.String)
            {
                using var inner = JsonDocument.Parse(settings.GetString()!);
                return ReadSettings(inner.RootElement);
            }
            return settings.ValueKind == JsonValueKind.Object ? ReadSettings(settings) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    private static NvidiaOverlayState? ReadSettings(JsonElement settings)
    {
        var state = new NvidiaOverlayState(settings.Get("video").Boolean("irEnabled"),
            settings.Get("globalhighlights").Boolean("enabled"));
        return state.HasStatus ? state : null;
    }
}

/// <summary>
/// Reads the overlay status through NVIDIA App's local MCP server. The server is an optional loopback service;
/// normal absence, timeouts and restarts are reported as null, and the next call negotiates a new session.
/// </summary>
public sealed class NvidiaOverlayClient : IDisposable
{
    public static readonly Uri DefaultEndpoint = new("http://127.0.0.1:13508/mcp");
    public const string StatusTool = "nvapp_overlay_get_status";
    private const string RequestedProtocol = "2025-06-18";
    private const string SessionHeader = "Mcp-Session-Id";
    private const string ProtocolHeader = "MCP-Protocol-Version";

    private static readonly Regex TextStatus = new(@"(instantReplayEnabled|highlightsEnabled):\s*(true|false)", RegexOptions.CultureInvariant);

    private readonly HttpClient http;
    private readonly bool ownsHttp;
    private readonly TimeSpan timeout;
    private Uri endpoint;
    private string? sessionId;
    private string? negotiatedProtocol;
    private int nextId;

    /// <summary>The server's requested cooldown after a rate-limited reply; null when the last attempt was not limited.</summary>
    public TimeSpan? RetryAfter { get; private set; }

    public NvidiaOverlayClient(HttpClient? client = null, TimeSpan? timeout = null)
    {
        http = client ?? new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All,
        });
        ownsHttp = client == null;
        this.timeout = timeout ?? TimeSpan.FromSeconds(2);
        endpoint = DiscoverEndpoint();
    }

    /// <summary>
    /// NVIDIA App writes the actual loopback URL here when HTTP starts. It may be absent even while the default port
    /// works, so a missing or invalid file falls back to the documented default. Only loopback HTTP is accepted.
    /// </summary>
    internal static Uri DiscoverEndpoint(string? localAppData = null)
    {
        var root = localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var path = Path.Combine(root, "NVIDIA Corporation", "NvAppMcpServer", "server.json");
        try
        {
            if (!File.Exists(path)) return DefaultEndpoint;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (Uri.TryCreate(doc.RootElement.Text("http"), UriKind.Absolute, out var candidate) &&
                candidate.Scheme == Uri.UriSchemeHttp && candidate.IsLoopback &&
                candidate.AbsolutePath.TrimEnd('/') == "/mcp")
                return candidate;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
        return DefaultEndpoint;
    }

    /// <summary>Returns the current capture flags, or null when the MCP service is unavailable or has no usable status.</summary>
    public async Task<NvidiaOverlayState?> ReadAsync(CancellationToken cancellationToken = default)
    {
        RetryAfter = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            if (sessionId == null)
            {
                endpoint = DiscoverEndpoint();
                var initialize = await PostAsync("initialize", new Dictionary<string, object?>
                {
                    ["protocolVersion"] = RequestedProtocol,
                    ["capabilities"] = new Dictionary<string, object?>(),
                    ["clientInfo"] = new Dictionary<string, object?> { ["name"] = "glass-weather", ["version"] = "1.0.0" },
                }, ++nextId, false, token).ConfigureAwait(false);
                RequireSuccess(initialize.Status);
                if (initialize.Body.ValueKind != JsonValueKind.Object)
                    throw new HttpRequestException("NVIDIA MCP did not answer initialize.");
                var result = initialize.Body.Get("result");
                sessionId = initialize.SessionId ?? throw new HttpRequestException("NVIDIA MCP did not return a session id.");
                negotiatedProtocol = result.Text("protocolVersion");

                var initialized = await PostAsync("notifications/initialized", new Dictionary<string, object?>(), null, true, token)
                    .ConfigureAwait(false);
                RequireSuccess(initialized.Status);
            }

            var call = await PostAsync("tools/call", new Dictionary<string, object?>
            {
                ["name"] = StatusTool,
                ["arguments"] = new Dictionary<string, object?>(),
            }, ++nextId, true, token).ConfigureAwait(false);
            RequireSuccess(call.Status);
            var body = call.Body;
            var error = body.Get("error");
            if (error.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            {
                if (error.Get("data").Num("retryAfter") is { } seconds && seconds > 0)
                    RetryAfter = TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 3600));
                return null;
            }
            var status = body.Get("result");
            if (status.Flag("isError")) return null;
            if (status.Get("structuredContent").ValueKind == JsonValueKind.Object)
                return ReadFields(status.Get("structuredContent"));
            return ReadText(status.Get("content"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Reset();
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException or FormatException)
        {
            Reset();
            return null;
        }
    }

    private static NvidiaOverlayState? ReadFields(JsonElement fields)
    {
        var state = new NvidiaOverlayState(fields.Boolean("instantReplayEnabled"), fields.Boolean("highlightsEnabled"));
        return state.HasStatus ? state : null;
    }

    // Older NVIDIA App builds did not include structuredContent. Keep the same optional-field rules for their text form.
    private static NvidiaOverlayState? ReadText(JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Array) return null;
        foreach (var block in content.EnumerateArray())
        {
            if (block.Text("type") != "text" || block.Text("text") is not { } text) continue;
            bool? replay = null, highlights = null;
            foreach (Match match in TextStatus.Matches(text))
            {
                var value = match.Groups[2].Value == "true";
                if (match.Groups[1].Value == "instantReplayEnabled") replay = value;
                else highlights = value;
            }
            var state = new NvidiaOverlayState(replay, highlights);
            if (state.HasStatus) return state;
        }
        return null;
    }

    private async Task<RpcReply> PostAsync(string method, Dictionary<string, object?> parameters, int? id, bool withSession,
        CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["method"] = method };
        if (id is { } requestId) payload["id"] = requestId;
        if (parameters.Count > 0) payload["params"] = parameters;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (withSession)
        {
            if (sessionId != null) request.Headers.TryAddWithoutValidation(SessionHeader, sessionId);
            if (negotiatedProtocol != null) request.Headers.TryAddWithoutValidation(ProtocolHeader, negotiatedProtocol);
        }
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Content = content;

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        string? session = null;
        if (response.Headers.TryGetValues(SessionHeader, out var values)) session = values.FirstOrDefault();
        // A notification has no response document. On HTTP errors the caller needs only the status.
        if (id == null || !response.IsSuccessStatusCode)
            return new(response.StatusCode, default, session);
        var body = await ReadRpcBodyAsync(response, id.Value, cancellationToken).ConfigureAwait(false);
        return new(response.StatusCode, body, session);
    }

    private static async Task<JsonElement> ReadRpcBodyAsync(HttpResponseMessage response, int requestId, CancellationToken cancellationToken)
    {
        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
            var data = new StringBuilder();
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line == null || line.Length == 0)
                {
                    if (data.Length > 0)
                    {
                        if (TryReadResponse(data.ToString(), requestId, out var found)) return found;
                        data.Clear();
                    }
                    if (line == null) return default;
                    continue;
                }
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart());
                }
            }
        }

        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(body, cancellationToken: cancellationToken).ConfigureAwait(false);
        return TryReadResponse(doc.RootElement, requestId, out var reply) ? reply.Clone() : default;
    }

    private static bool TryReadResponse(string json, int requestId, out JsonElement response)
    {
        using var doc = JsonDocument.Parse(json);
        if (TryReadResponse(doc.RootElement, requestId, out response))
        {
            response = response.Clone();
            return true;
        }
        return false;
    }

    private static bool TryReadResponse(JsonElement root, int requestId, out JsonElement response)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
                if (TryReadResponse(item, requestId, out response)) return true;
        }
        else if (root.ValueKind == JsonValueKind.Object && root.Get("id").ValueKind == JsonValueKind.Number &&
                 root.Get("id").TryGetInt32(out var id) && id == requestId)
        {
            response = root;
            return true;
        }
        response = default;
        return false;
    }

    private static void RequireSuccess(HttpStatusCode status)
    {
        if ((int)status is < 200 or >= 300) throw new HttpRequestException($"NVIDIA MCP returned HTTP {(int)status}.");
    }

    private void Reset()
    {
        sessionId = null;
        negotiatedProtocol = null;
    }

    public void Dispose()
    {
        if (ownsHttp) http.Dispose();
    }

    private readonly record struct RpcReply(HttpStatusCode Status, JsonElement Body, string? SessionId);
}
