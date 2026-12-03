using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DbConvert.Ai
{
    public enum ChatRole
    {
        System,
        User,
        Assistant
    }

    public class ChatMessage
    {
        public ChatRole Role { get; set; }
        public string Content { get; set; } = "";

        public ChatMessage() { }

        public ChatMessage(ChatRole role, string content)
        {
            Role = role;
            Content = content ?? "";
        }

        public static ChatMessage System(string text) => new ChatMessage(ChatRole.System, text);
        public static ChatMessage User(string text) => new ChatMessage(ChatRole.User, text);
        public static ChatMessage Assistant(string text) => new ChatMessage(ChatRole.Assistant, text);

        internal string RoleName
        {
            get
            {
                switch (Role)
                {
                    case ChatRole.System: return "system";
                    case ChatRole.Assistant: return "assistant";
                    default: return "user";
                }
            }
        }
    }

    public class AiCallOptions
    {
        public double Temperature { get; set; } = 0.2;
        public int MaxTokens { get; set; } = 2048;
        public bool Stream { get; set; } = true;
        public int TimeoutSeconds { get; set; } = 180;
    }

    /// <summary>AI 调用失败：消息面向用户，Hint 给排查方向，不含密钥。</summary>
    public class AiException : Exception
    {
        public string Hint { get; private set; }

        public AiException(string message, string hint = "", Exception inner = null)
            : base(message, inner)
        {
            Hint = hint ?? "";
        }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Hint) ? Message : Message + Environment.NewLine + "提示：" + Hint;
        }
    }

    public interface IAiClient : IDisposable
    {
        string Name { get; }
        string Endpoint { get; }
        /// <summary>拉取可用模型名；服务端不支持时返回空列表而不是抛异常。</summary>
        Task<List<string>> ListModelsAsync(CancellationToken ct);
        Task<string> ChatAsync(IReadOnlyList<ChatMessage> messages, AiCallOptions opt, Action<string> onDelta, CancellationToken ct);
    }

    internal static class AiHttp
    {
        private static readonly HttpClient Client = Create();

        private static HttpClient Create()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch { }
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseProxy = false
            };
            var c = new HttpClient(handler);
            c.Timeout = Timeout.InfiniteTimeSpan; // 超时由每次调用的 CancellationToken 控制
            return c;
        }

        public static HttpClient Instance => Client;

        public static CancellationTokenSource CreateTimeout(AiCallOptions opt, CancellationToken ct, out int seconds)
        {
            seconds = opt.TimeoutSeconds <= 0 ? 180 : opt.TimeoutSeconds;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
            return cts;
        }

        public static AiException Fail(string provider, HttpStatusCode code, string body)
        {
            string snippet = (body ?? "").Trim();
            if (snippet.Length > 600) snippet = snippet.Substring(0, 600) + "...";
            int ic = (int)code;
            string hint;
            switch (ic)
            {
                case 401:
                case 403:
                    hint = "API Key 不对或没有该模型权限，检查 ai.json 的 apiKey / 环境变量 DBCONVERT_AI_KEY";
                    break;
                case 404:
                    hint = "接口路径或模型名不存在。BaseUrl 要填到 /v1（或 /api/v3）这一层，Model 填服务商真实的模型名/接入点 ID";
                    break;
                case 429:
                    hint = "被限流了，降并发或稍后重试";
                    break;
                case 400:
                    hint = "请求被拒绝，常见原因是模型名不存在、上下文超长或参数不被该模型支持";
                    break;
                default:
                    hint = ic >= 500 ? "服务端错误，稍后重试或换一个服务商" : "";
                    break;
            }
            return new AiException(provider + " 返回 HTTP " + ic + "：" + snippet, hint);
        }

        public static AiException Network(string provider, string url, Exception ex, bool isLocal)
        {
            string hint = isLocal
                ? "本地服务没起来或端口不对。Ollama 先执行 ollama serve；LM Studio 要打开 Local Server。当前地址：" + url
                : "网络不通或被防火墙拦截。内网环境请改用本地模型（Ollama / LM Studio / vLLM）。当前地址：" + url;
            return new AiException(provider + " 连接失败：" + ex.Message, hint, ex);
        }
    }

    /// <summary>OpenAI 兼容接口（豆包/火山方舟、DeepSeek、硅基流动、通义、智谱、LM Studio、vLLM、OpenAI）。</summary>
    public class OpenAiCompatibleClient : IAiClient
    {
        private readonly AiSettings _settings;
        private readonly string _baseUrl;
        private readonly string _apiKey;

        public OpenAiCompatibleClient(AiSettings settings)
        {
            _settings = settings;
            _baseUrl = settings.ResolveBaseUrl();
            _apiKey = settings.ResolveApiKey();
        }

        public string Name => _settings.Preset.Display;

        public string Endpoint => _baseUrl;

        private string ChatUrl
        {
            get
            {
                if (_baseUrl.IndexOf("/chat/completions", StringComparison.OrdinalIgnoreCase) >= 0) return _baseUrl;
                return _baseUrl + "/chat/completions";
            }
        }

        public async Task<List<string>> ListModelsAsync(CancellationToken ct)
        {
            string url = _baseUrl.IndexOf("/chat/completions", StringComparison.OrdinalIgnoreCase) >= 0
                ? _baseUrl.Substring(0, _baseUrl.IndexOf("/chat/completions", StringComparison.OrdinalIgnoreCase)) + "/models"
                : _baseUrl + "/models";
            using (var cts = AiHttp.CreateTimeout(new AiCallOptions { TimeoutSeconds = 20 }, ct, out _))
            {
                try
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                    {
                        if (!string.IsNullOrEmpty(_apiKey)) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);
                        using (var resp = await AiHttp.Instance.SendAsync(req, cts.Token).ConfigureAwait(false))
                        {
                            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (!resp.IsSuccessStatusCode) return new List<string>();
                            return ParseModelList(body);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw new AiException("获取模型列表超时", "服务商可能不开放 /models，直接手填模型名即可");
                }
                catch (Exception ex) when (!(ex is AiException))
                {
                    throw AiHttp.Network(Name, url, ex, _settings.IsLocal);
                }
            }
        }

        internal static List<string> ParseModelList(string body)
        {
            var list = new List<string>();
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(body))
                {
                    JsonElement data;
                    if (doc.RootElement.TryGetProperty("data", out data) && data.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement item in data.EnumerateArray())
                        {
                            JsonElement id;
                            if (item.TryGetProperty("id", out id)) list.Add(id.GetString());
                        }
                    }
                    else
                    {
                        JsonElement models;
                        if (doc.RootElement.TryGetProperty("models", out models) && models.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement item in models.EnumerateArray())
                            {
                                JsonElement id;
                                JsonElement name;
                                if (item.TryGetProperty("id", out id)) list.Add(id.GetString());
                                else if (item.TryGetProperty("name", out name)) list.Add(name.GetString());
                            }
                        }
                    }
                }
            }
            catch { }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        public async Task<string> ChatAsync(IReadOnlyList<ChatMessage> messages, AiCallOptions opt, Action<string> onDelta, CancellationToken ct)
        {
            string body = BuildBody(messages, opt);
            using (var cts = AiHttp.CreateTimeout(opt, ct, out int seconds))
            {
                try
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Post, ChatUrl))
                    {
                        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        if (!string.IsNullOrEmpty(_apiKey)) req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _apiKey);
                        using (var resp = await AiHttp.Instance.SendAsync(req,
                                   opt.Stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                                   cts.Token).ConfigureAwait(false))
                        {
                            if (!resp.IsSuccessStatusCode)
                            {
                                string err = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                throw AiHttp.Fail(Name, resp.StatusCode, err);
                            }

                            if (!opt.Stream)
                            {
                                string text = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                return ParseCompletion(text);
                            }

                            using (Stream stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var reader = new StreamReader(stream, Encoding.UTF8))
                            {
                                var sb = new StringBuilder();
                                string line;
                                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                                {
                                    if (cts.Token.IsCancellationRequested) break;
                                    if (line.Length == 0) continue;
                                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                                    string payload = line.Substring(5).Trim();
                                    if (payload.Length == 0) continue;
                                    if (payload == "[DONE]") break;

                                    string delta = ReadDelta(payload);
                                    if (delta == null) continue;
                                    if (delta.Length == 0) continue;
                                    sb.Append(delta);
                                    onDelta?.Invoke(delta);
                                }
                                return sb.ToString();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new AiException(Name + " 请求超时（" + seconds + " 秒）",
                        "本地小模型跑长脚本容易超时：调大 ai.json 的 timeoutSeconds，或换参数更小的模型");
                }
                catch (Exception ex) when (!(ex is AiException) && !(ex is OperationCanceledException) && !(ex is JsonException))
                {
                    throw AiHttp.Network(Name, ChatUrl, ex, _settings.IsLocal);
                }
            }
        }

        private static string ReadDelta(string payload)
        {
            try
            {
                using (JsonDocument doc = JsonDocument.Parse(payload))
                {
                    JsonElement error;
                    if (doc.RootElement.TryGetProperty("error", out error))
                    {
                        JsonElement msg;
                        string text = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out msg)
                            ? msg.GetString() : error.ToString();
                        throw new AiException("服务商返回错误：" + text);
                    }
                    JsonElement choices;
                    if (!doc.RootElement.TryGetProperty("choices", out choices)) return null;
                    if (choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return null;
                    JsonElement first = choices[0];
                    JsonElement delta;
                    if (first.TryGetProperty("delta", out delta))
                    {
                        JsonElement content;
                        if (delta.TryGetProperty("content", out content) && content.ValueKind == JsonValueKind.String)
                            return content.GetString();
                        return "";
                    }
                    JsonElement message;
                    if (first.TryGetProperty("message", out message))
                    {
                        JsonElement content;
                        if (message.TryGetProperty("content", out content) && content.ValueKind == JsonValueKind.String)
                            return content.GetString();
                    }
                    return null;
                }
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string ParseCompletion(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                throw new AiException("服务端返回了空内容", "检查 BaseUrl 是否指向 API（一般以 /v1 结尾），而不是网页地址");

            // 有些网关不管 stream 参数都按 SSE 返回，这里兼容一下
            string trimmed = body.TrimStart();
            if (trimmed.StartsWith("data:", StringComparison.Ordinal))
            {
                var sb = new StringBuilder();
                foreach (string raw in trimmed.Replace("\r", "").Split('\n'))
                {
                    string line = raw.Trim();
                    if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                    string payload = line.Substring(5).Trim();
                    if (payload.Length == 0 || payload == "[DONE]") continue;
                    string delta = ReadDelta(payload);
                    if (!string.IsNullOrEmpty(delta)) sb.Append(delta);
                }
                return sb.ToString();
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                throw new AiException("返回内容不是 JSON：" + Shorten(body),
                    "BaseUrl 可能指到了网页或错误的路径。OpenAI 兼容服务填到 /v1 这一层");
            }

            using (doc)
            {
                JsonElement choices;
                if (!doc.RootElement.TryGetProperty("choices", out choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    throw new AiException("返回内容里没有 choices：" + Shorten(body),
                        "确认 BaseUrl 和模型名对应的是 Chat Completions 接口");
                JsonElement message = choices[0].GetProperty("message");
                return message.GetProperty("content").GetString() ?? "";
            }
        }

        internal static string Shorten(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Trim();
            return s.Length <= 400 ? s : s.Substring(0, 400) + "...";
        }

        private string BuildBody(IReadOnlyList<ChatMessage> messages, AiCallOptions opt)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"model\":").Append(JsonSerializer.Serialize(_settings.ResolveModel()));
            sb.Append(",\"messages\":[");
            for (int i = 0; i < messages.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"role\":").Append(JsonSerializer.Serialize(messages[i].RoleName))
                  .Append(",\"content\":").Append(JsonSerializer.Serialize(messages[i].Content ?? "")).Append('}');
            }
            sb.Append(']');
            sb.Append(",\"temperature\":").Append(opt.Temperature.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append(",\"max_tokens\":").Append(opt.MaxTokens);
            sb.Append(",\"stream\":").Append(opt.Stream ? "true" : "false");
            sb.Append('}');
            return sb.ToString();
        }

        public void Dispose() { }
    }

    /// <summary>Ollama 原生接口 /api/chat，流式按行 JSON（NDJSON）。</summary>
    public class OllamaClient : IAiClient
    {
        private readonly AiSettings _settings;
        private readonly string _baseUrl;

        public OllamaClient(AiSettings settings)
        {
            _settings = settings;
            _baseUrl = settings.ResolveBaseUrl();
        }

        public string Name => "Ollama";

        public string Endpoint => _baseUrl;

        public async Task<List<string>> ListModelsAsync(CancellationToken ct)
        {
            string url = _baseUrl + "/api/tags";
            using (var cts = AiHttp.CreateTimeout(new AiCallOptions { TimeoutSeconds = 15 }, ct, out _))
            {
                try
                {
                    using (var resp = await AiHttp.Instance.GetAsync(url, cts.Token).ConfigureAwait(false))
                    {
                        string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!resp.IsSuccessStatusCode) return new List<string>();
                        return OpenAiCompatibleClient.ParseModelList(body);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw new AiException("Ollama 没有响应", "确认 ollama serve 已启动，地址默认 http://127.0.0.1:11434");
                }
                catch (Exception ex) when (!(ex is AiException))
                {
                    throw AiHttp.Network(Name, url, ex, true);
                }
            }
        }

        public async Task<string> ChatAsync(IReadOnlyList<ChatMessage> messages, AiCallOptions opt, Action<string> onDelta, CancellationToken ct)
        {
            string url = _baseUrl + "/api/chat";
            string body = BuildBody(messages, opt);
            using (var cts = AiHttp.CreateTimeout(opt, ct, out int seconds))
            {
                try
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Post, url))
                    {
                        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                        using (var resp = await AiHttp.Instance.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                        {
                            if (!resp.IsSuccessStatusCode)
                            {
                                string err = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                throw AiHttp.Fail(Name, resp.StatusCode, err);
                            }

                            using (Stream stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var reader = new StreamReader(stream, Encoding.UTF8))
                            {
                                var sb = new StringBuilder();
                                string line;
                                while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                                {
                                    if (cts.Token.IsCancellationRequested) break;
                                    if (line.Trim().Length == 0) continue;
                                    string piece = "";
                                    bool done = false;
                                    using (JsonDocument doc = JsonDocument.Parse(line))
                                    {
                                        JsonElement el;
                                        if (doc.RootElement.TryGetProperty("error", out el))
                                            throw new AiException("Ollama 返回错误：" + el.ToString());
                                        if (doc.RootElement.TryGetProperty("done", out el) && el.ValueKind == JsonValueKind.True) done = true;
                                        JsonElement msg;
                                        if (doc.RootElement.TryGetProperty("message", out msg))
                                        {
                                            JsonElement content;
                                            if (msg.TryGetProperty("content", out content) && content.ValueKind == JsonValueKind.String)
                                                piece = content.GetString() ?? "";
                                        }
                                    }
                                    if (piece.Length > 0)
                                    {
                                        sb.Append(piece);
                                        onDelta?.Invoke(piece);
                                    }
                                    if (done) break;
                                }
                                return sb.ToString();
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new AiException("Ollama 请求超时（" + seconds + " 秒）",
                        "本地模型首次加载慢或输出太长：调大 timeoutSeconds，或改用更小的模型（如 qwen2.5-coder:7b）");
                }
                catch (Exception ex) when (!(ex is AiException) && !(ex is OperationCanceledException) && !(ex is JsonException))
                {
                    throw AiHttp.Network(Name, url, ex, true);
                }
            }
        }

        private string BuildBody(IReadOnlyList<ChatMessage> messages, AiCallOptions opt)
        {
            var sb = new StringBuilder();
            sb.Append('{');
            sb.Append("\"model\":").Append(JsonSerializer.Serialize(_settings.ResolveModel()));
            sb.Append(",\"messages\":[");
            for (int i = 0; i < messages.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"role\":").Append(JsonSerializer.Serialize(messages[i].RoleName))
                  .Append(",\"content\":").Append(JsonSerializer.Serialize(messages[i].Content ?? "")).Append('}');
            }
            sb.Append(']');
            sb.Append(",\"stream\":").Append(opt.Stream ? "true" : "false");
            sb.Append(",\"options\":{\"temperature\":")
              .Append(opt.Temperature.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"num_predict\":").Append(opt.MaxTokens).Append('}');
            sb.Append('}');
            return sb.ToString();
        }

        public void Dispose() { }
    }

    public static class AiClientFactory
    {
        public static IAiClient Create(AiSettings settings)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            if (settings.Style == AiApiStyle.Ollama) return new OllamaClient(settings);
            return new OpenAiCompatibleClient(settings);
        }
    }
}