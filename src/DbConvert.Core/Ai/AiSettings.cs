using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DbConvert.Ai
{
    /// <summary>调用协议风格。绝大多数服务商兼容 OpenAI，本地 Ollama 走原生接口。</summary>
    public enum AiApiStyle
    {
        OpenAiCompatible = 0,
        Ollama = 1
    }

    /// <summary>内置服务商预设：本地优先，云端可选。</summary>
    public class AiPreset
    {
        public string Key { get; set; } = "";
        public string Display { get; set; } = "";
        /// <summary>API 前缀，OpenAI 兼容时程序会自动追加 /chat/completions。</summary>
        public string BaseUrl { get; set; } = "";
        public string DefaultModel { get; set; } = "";
        public AiApiStyle Style { get; set; } = AiApiStyle.OpenAiCompatible;
        public bool IsLocal { get; set; }
        public string Note { get; set; } = "";

        public override string ToString()
        {
            return IsLocal ? Display + "（本地）" : Display;
        }

        private static readonly List<AiPreset> _all = new List<AiPreset>
        {
            new AiPreset
            {
                Key = "ollama", Display = "Ollama", Style = AiApiStyle.Ollama, IsLocal = true,
                BaseUrl = "http://127.0.0.1:11434", DefaultModel = "qwen2.5-coder:7b",
                Note = "离线首选。先 ollama pull qwen2.5-coder:7b"
            },
            new AiPreset
            {
                Key = "lmstudio", Display = "LM Studio", IsLocal = true,
                BaseUrl = "http://127.0.0.1:1234/v1", DefaultModel = "qwen2.5-coder-7b-instruct",
                Note = "LM Studio 打开 Local Server，端口 1234"
            },
            new AiPreset
            {
                Key = "vllm", Display = "vLLM / Xinference", IsLocal = true,
                BaseUrl = "http://127.0.0.1:8000/v1", DefaultModel = "Qwen2.5-Coder-7B-Instruct",
                Note = "自建推理服务，OpenAI 兼容"
            },
            new AiPreset
            {
                Key = "ark", Display = "豆包（火山方舟）", BaseUrl = "https://ark.cn-beijing.volces.com/api/v3",
                DefaultModel = "doubao-seed-1-6-250615",
                Note = "模型名填方舟的接入点 ID（ep-xxx）或模型名，需要 API Key"
            },
            new AiPreset
            {
                Key = "deepseek", Display = "DeepSeek", BaseUrl = "https://api.deepseek.com/v1",
                DefaultModel = "deepseek-chat", Note = "中文 SQL 改写效果不错，价格低"
            },
            new AiPreset
            {
                Key = "siliconflow", Display = "硅基流动", BaseUrl = "https://api.siliconflow.cn/v1",
                DefaultModel = "Qwen/Qwen2.5-Coder-32B-Instruct", Note = "国内中转，可跑开源大模型"
            },
            new AiPreset
            {
                Key = "dashscope", Display = "通义千问", BaseUrl = "https://dashscope.aliyuncs.com/compatible-mode/v1",
                DefaultModel = "qwen-plus", Note = "阿里云百炼，OpenAI 兼容模式"
            },
            new AiPreset
            {
                Key = "zhipu", Display = "智谱 GLM", BaseUrl = "https://open.bigmodel.cn/api/paas/v4",
                DefaultModel = "glm-4-flash", Note = "glm-4-flash 有免费额度"
            },
            new AiPreset
            {
                Key = "openai", Display = "OpenAI", BaseUrl = "https://api.openai.com/v1",
                DefaultModel = "gpt-4o-mini", Note = "需要外网和 API Key"
            },
            new AiPreset
            {
                Key = "custom", Display = "自定义（OpenAI 兼容）", BaseUrl = "", DefaultModel = "",
                Note = "BaseUrl 填到 /v1 这一层，程序自动拼 /chat/completions"
            }
        };

        public static IReadOnlyList<AiPreset> All => _all;

        public static AiPreset Find(string key)
        {
            if (!string.IsNullOrWhiteSpace(key))
            {
                foreach (AiPreset p in _all)
                {
                    if (string.Equals(p.Key, key.Trim(), StringComparison.OrdinalIgnoreCase)) return p;
                }
            }
            return _all[0];
        }
    }

    /// <summary>AI 相关设置；默认存放在 %APPDATA%\DBConvertDB\ai.json，API Key 默认用 DPAPI 加密。</summary>
    public class AiSettings
    {
        /// <summary>预设 key，见 AiPreset.All。</summary>
        public string Provider { get; set; } = "ollama";
        /// <summary>留空则用预设地址。</summary>
        public string BaseUrl { get; set; } = "";
        /// <summary>明文 Key（可手填）；保存时若 ProtectKey=true 会自动转成 ApiKeyProtected。</summary>
        public string ApiKey { get; set; } = "";
        /// <summary>DPAPI 加密后的 Key（Base64）。</summary>
        public string ApiKeyProtected { get; set; } = "";
        /// <summary>留空则用预设默认模型。</summary>
        public string Model { get; set; } = "";
        public decimal Temperature { get; set; } = 0.2m;
        public int MaxTokens { get; set; } = 2048;
        public int TimeoutSeconds { get; set; } = 180;
        public bool Stream { get; set; } = true;
        /// <summary>额外追加到系统提示词的团队规范，例如“表名统一大写”“注释用中文”。</summary>
        public string SystemExtra { get; set; } = "";
        public bool ProtectKey { get; set; } = true;

        [JsonIgnore]
        public AiPreset Preset => AiPreset.Find(Provider);

        [JsonIgnore]
        public AiApiStyle Style => Preset.Style;

        [JsonIgnore]
        public bool IsLocal => Preset.IsLocal;

        public string ResolveBaseUrl()
        {
            string url = string.IsNullOrWhiteSpace(BaseUrl) ? Preset.BaseUrl : BaseUrl.Trim();
            return url.TrimEnd('/');
        }

        public string ResolveModel()
        {
            return string.IsNullOrWhiteSpace(Model) ? Preset.DefaultModel : Model.Trim();
        }

        /// <summary>取 Key：加密字段优先，其次明文，最后环境变量 DBCONVERT_AI_KEY。</summary>
        public string ResolveApiKey()
        {
            if (!string.IsNullOrEmpty(ApiKeyProtected))
            {
                string plain = TryUnprotect(ApiKeyProtected);
                if (!string.IsNullOrEmpty(plain)) return plain;
            }
            if (!string.IsNullOrWhiteSpace(ApiKey)) return ApiKey.Trim();
            return (Environment.GetEnvironmentVariable("DBCONVERT_AI_KEY") ?? "").Trim();
        }

        public AiSettings Clone()
        {
            return (AiSettings)MemberwiseClone();
        }

        /// <summary>换服务商时同步地址和默认模型（保留用户已填的 Key）。</summary>
        public void ApplyPreset(string key)
        {
            AiPreset p = AiPreset.Find(key);
            Provider = p.Key;
            BaseUrl = p.BaseUrl;
            Model = p.DefaultModel;
        }

        /// <summary>用于日志输出，绝不包含 Key。</summary>
        public string Describe()
        {
            string key = ResolveApiKey();
            return string.Format("{0} / {1} / {2}{3}", Preset.Display, ResolveModel(), ResolveBaseUrl(),
                string.IsNullOrEmpty(key) ? "（未配置 Key）" : "（Key 已配置）");
        }

        public static string DefaultPath
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DBConvertDB");
                return Path.Combine(dir, "ai.json");
            }
        }

        private static readonly JsonSerializerOptions ReadOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly JsonSerializerOptions WriteOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>读取设置：文件 → 缺失则给默认值 → 环境变量覆盖。</summary>
        public static AiSettings Load(string path = null)
        {
            string file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
            AiSettings s = null;
            try
            {
                if (File.Exists(file))
                {
                    string json = File.ReadAllText(file, Encoding.UTF8);
                    s = JsonSerializer.Deserialize<AiSettings>(json, ReadOptions);
                }
            }
            catch
            {
                // 配置损坏时退回默认值，不阻塞迁移主流程
                s = null;
            }
            if (s == null) s = new AiSettings();

            string envProvider = Environment.GetEnvironmentVariable("DBCONVERT_AI_PROVIDER");
            if (!string.IsNullOrWhiteSpace(envProvider)) s.Provider = envProvider.Trim();
            string envUrl = Environment.GetEnvironmentVariable("DBCONVERT_AI_BASE_URL");
            if (!string.IsNullOrWhiteSpace(envUrl)) s.BaseUrl = envUrl.Trim();
            string envModel = Environment.GetEnvironmentVariable("DBCONVERT_AI_MODEL");
            if (!string.IsNullOrWhiteSpace(envModel)) s.Model = envModel.Trim();
            return s;
        }

        public void Save(string path = null)
        {
            string file = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
            AiSettings copy = Clone();
            if (ProtectKey && !string.IsNullOrWhiteSpace(ApiKey))
            {
                string enc = TryProtect(ApiKey.Trim());
                if (!string.IsNullOrEmpty(enc))
                {
                    copy.ApiKeyProtected = enc;
                    copy.ApiKey = "";
                }
            }
            string dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(file, JsonSerializer.Serialize(copy, WriteOptions), new UTF8Encoding(true));
        }

        public static string TryProtect(string plain)
        {
            try
            {
                byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), null, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(data);
            }
            catch
            {
                return "";
            }
        }

        public static string TryUnprotect(string encrypted)
        {
            try
            {
                byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(data);
            }
            catch
            {
                return "";
            }
        }
    }
}