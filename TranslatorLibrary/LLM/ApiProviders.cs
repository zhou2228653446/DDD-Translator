#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Headers;

namespace TranslatorLibrary.LLM
{
    public enum ApiWire
    {
        OpenAiChat,
        AnthropicMessages,
    }

    public enum ApiAuth
    {
        Bearer,
        XApiKey,
        ApiKeyHeader,
    }

    public sealed class ProviderPreset
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Group { get; set; } = "";
        public ApiWire Wire { get; set; }
        public ApiAuth Auth { get; set; }
        public string Endpoint { get; set; } = "";
        public string DefaultModel { get; set; } = "";
        public IReadOnlyList<string> Models { get; set; } = Array.Empty<string>();
        public string ModelsEndpoint { get; set; } = "";
        public string ConsoleUrl { get; set; } = "";
        public string Note { get; set; } = "";
        public IReadOnlyDictionary<string, string> ExtraHeaders { get; set; } = new Dictionary<string, string>();

        public bool IsCustom => Id == ApiProviders.IdCustom;
        public string WireLabel => ApiProviders.WireLabel(Wire);
        public string AuthLabel => ApiProviders.AuthLabel(Auth);
        public override string ToString() => Name;
    }

    public static class ApiProviders
    {
        public const string IdCustom = "custom";
        public const string IdOpenAi = "openai";

        public const string GroupDomestic = "国内主流";
        public const string GroupGlobal = "国际主流";
        public const string GroupRelay = "聚合中转";
        public const string GroupLocal = "本地部署";
        public const string GroupCustom = "自定义";

        public static readonly string[] GroupOrder =
        {
            GroupDomestic, GroupGlobal, GroupRelay, GroupLocal, GroupCustom,
        };

        private static IReadOnlyList<ProviderPreset>? _all;
        public static IReadOnlyList<ProviderPreset> All => _all ??= Build();
        public static ProviderPreset Custom => Find(IdCustom)!;

        public static ProviderPreset? Find(string? idOrName)
        {
            if (string.IsNullOrWhiteSpace(idOrName)) return null;
            var key = idOrName!.Trim();
            var list = All;

            foreach (var p in list)
                if (string.Equals(p.Id, key, StringComparison.OrdinalIgnoreCase)) return p;

            foreach (var p in list)
                if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)) return p;

            return null;
        }

        public static string WireLabel(ApiWire wire) => wire switch
        {
            ApiWire.AnthropicMessages => "Anthropic Messages（/v1/messages）",
            _ => "OpenAI 兼容（/v1/chat/completions）",
        };

        public static string AuthLabel(ApiAuth auth) => auth switch
        {
            ApiAuth.XApiKey => "x-api-key + anthropic-version",
            ApiAuth.ApiKeyHeader => "api-key",
            _ => "Authorization: Bearer",
        };

        private static readonly string[] AnthropicBaseSuffixes =
        {
            "/api/plan/v1",
            "/api/plan",
            "/api/coding/v1",
            "/api/coding",
            "/anthropic/v1",
            "/anthropic",
        };

        public static bool LooksAnthropic(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (url!.IndexOf("/messages", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            var path = StripQueryAndTrailingSlash(url);
            foreach (var suffix in AnthropicBaseSuffixes)
                if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        public static bool LooksOpenAi(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (url!.IndexOf("/completions", StringComparison.OrdinalIgnoreCase) >= 0) return true;

            var path = StripQueryAndTrailingSlash(url);
            return path.EndsWith("/api/plan/v3", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/api/coding/v3", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/api/v3", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsVolcesPreset(string? id) =>
            string.Equals(id, "volces", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, "volces-plan", StringComparison.OrdinalIgnoreCase);

        private static bool IsVolcesUrl(string? url) =>
            !string.IsNullOrWhiteSpace(url) &&
            url!.IndexOf(".volces.com", StringComparison.OrdinalIgnoreCase) >= 0;

        public static ApiWire ResolveWire(LlmConfig? config)
        {
            var preset = Find(config?.Provider);
            if (preset != null && !preset.IsCustom)
            {
                if (IsVolcesPreset(preset.Id) && LooksAnthropic(config?.ApiUrl))
                    return ApiWire.AnthropicMessages;
                return preset.Wire;
            }

            if (LooksAnthropic(config?.ApiUrl)) return ApiWire.AnthropicMessages;
            if (LooksOpenAi(config?.ApiUrl)) return ApiWire.OpenAiChat;
            return ApiWire.OpenAiChat;
        }

        public static string ResolveEndpoint(LlmConfig? config) =>
            NormalizeEndpoint(config?.ApiUrl, ResolveWire(config));

        public static string NormalizeEndpoint(string? url, ApiWire wire)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";

            var raw = url!.Trim();
            var query = "";
            var q = raw.IndexOf('?');
            if (q >= 0)
            {
                query = raw.Substring(q);
                raw = raw.Substring(0, q);
            }
            raw = raw.TrimEnd('/');

            if (raw.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/text/chatcompletion_v2", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/completions", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/messages", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                return raw + query;
            }

            if (raw.EndsWith("/api/plan", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/api/coding", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/anthropic", StringComparison.OrdinalIgnoreCase))
            {
                return raw + "/v1/messages" + query;
            }

            if (raw.EndsWith("/api/plan/v1", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/api/coding/v1", StringComparison.OrdinalIgnoreCase) ||
                raw.EndsWith("/anthropic/v1", StringComparison.OrdinalIgnoreCase))
            {
                return raw + "/messages" + query;
            }

            if (EndsWithVersionSegment(raw))
            {
                var tail = wire == ApiWire.AnthropicMessages ? "/messages" : "/chat/completions";
                return raw + tail + query;
            }

            return url.Trim();
        }

        private static string StripQueryAndTrailingSlash(string url)
        {
            var raw = url.Trim();
            var q = raw.IndexOf('?');
            if (q >= 0) raw = raw.Substring(0, q);
            return raw.TrimEnd('/');
        }

        private static bool EndsWithVersionSegment(string rawUrlWithoutQuery)
        {
            var schemeEnd = rawUrlWithoutQuery.IndexOf("://", StringComparison.Ordinal);
            var searchFrom = schemeEnd < 0 ? 0 : schemeEnd + 3;
            var slash = rawUrlWithoutQuery.IndexOf('/', searchFrom);
            if (slash < 0) return false;

            var last = rawUrlWithoutQuery.Substring(rawUrlWithoutQuery.LastIndexOf('/') + 1);
            if (last.Length < 2 || (last[0] != 'v' && last[0] != 'V')) return false;

            var i = 1;
            while (i < last.Length && char.IsDigit(last[i])) i++;
            if (i == 1) return false;
            while (i < last.Length && char.IsLetter(last[i])) i++;
            return i == last.Length;
        }

        public static ApiAuth ResolveAuth(LlmConfig? config)
        {
            var ov = config?.AuthOverride?.Trim();
            if (!string.IsNullOrEmpty(ov))
            {
                if (string.Equals(ov, nameof(ApiAuth.XApiKey), StringComparison.OrdinalIgnoreCase))
                    return ApiAuth.XApiKey;
                if (string.Equals(ov, nameof(ApiAuth.ApiKeyHeader), StringComparison.OrdinalIgnoreCase))
                    return ApiAuth.ApiKeyHeader;
                if (string.Equals(ov, nameof(ApiAuth.Bearer), StringComparison.OrdinalIgnoreCase))
                    return ApiAuth.Bearer;
            }

            var preset = Find(config?.Provider);
            if (preset != null && !preset.IsCustom)
                return preset.Auth;

            if (IsVolcesUrl(config?.ApiUrl))
                return ApiAuth.Bearer;

            return ResolveWire(config) == ApiWire.AnthropicMessages
                ? ApiAuth.XApiKey
                : ApiAuth.Bearer;
        }

        public static void ApplyHeaders(HttpRequestHeaders headers, LlmConfig config, string? keyOverride = null)
        {
            var key = keyOverride ?? config.ApiKey;
            var auth = ResolveAuth(config);

            switch (auth)
            {
                case ApiAuth.XApiKey:
                    headers.TryAddWithoutValidation("x-api-key", key);
                    headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                    break;
                case ApiAuth.ApiKeyHeader:
                    headers.TryAddWithoutValidation("api-key", key);
                    break;
                default:
                    headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    break;
            }

            var preset = Find(config.Provider);
            if (preset != null)
            {
                foreach (var kv in preset.ExtraHeaders)
                    headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        public static string? WireWarning(LlmConfig? config)
        {
            var preset = Find(config?.Provider);
            if (preset == null || preset.IsCustom) return null;
            var url = config?.ApiUrl;
            if (string.IsNullOrWhiteSpace(url)) return null;

            if (string.Equals(preset.Id, "volces-plan", StringComparison.OrdinalIgnoreCase) &&
                url!.IndexOf("/api/v3", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "当前地址是火山方舟普通按量端点（/api/v3），Agent Plan 专属 Key 需使用 /api/plan/v3/chat/completions。";
            }

            if (string.Equals(preset.Id, "volces", StringComparison.OrdinalIgnoreCase) &&
                (url!.IndexOf("/api/plan", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 url.IndexOf("/api/coding", StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return "当前地址是火山方舟 Agent/Coding Plan 端点，建议将服务商切换为「火山方舟（Agent Plan）」。";
            }

            if (IsVolcesPreset(preset.Id)) return null;

            if (preset.Wire == ApiWire.OpenAiChat && LooksAnthropic(url))
                return $"当前所选「{preset.Name}」走 OpenAI 兼容协议，但地址看起来像 Anthropic（/messages），请求可能失败。";

            if (preset.Wire == ApiWire.AnthropicMessages && LooksOpenAi(url))
                return $"当前所选「{preset.Name}」走 Anthropic 协议，但地址看起来像 OpenAI（/completions），请求可能失败。";

            return null;
        }

        private static ProviderPreset Preset(
            string id, string name, string group, ApiWire wire, ApiAuth auth,
            string endpoint, string defaultModel, string[] models,
            string consoleUrl, string note = "",
            (string k, string v)[]? extraHeaders = null,
            string modelsEndpoint = "")
        {
            var headers = new Dictionary<string, string>();
            if (extraHeaders != null)
                foreach (var (k, v) in extraHeaders)
                    headers[k] = v;

            return new ProviderPreset
            {
                Id = id,
                Name = name,
                Group = group,
                Wire = wire,
                Auth = auth,
                Endpoint = endpoint,
                DefaultModel = defaultModel,
                Models = models,
                ModelsEndpoint = modelsEndpoint,
                ConsoleUrl = consoleUrl,
                Note = note,
                ExtraHeaders = headers
            };
        }

        private static IReadOnlyList<ProviderPreset> Build() => new[]
        {
            // 国内主流
            Preset("deepseek", "DeepSeek", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.deepseek.com/v1/chat/completions",
                "deepseek-chat",
                new[] { "deepseek-chat", "deepseek-reasoner" },
                "https://platform.deepseek.com/api_keys"),

            Preset("moonshot", "月之暗面 Kimi", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.moonshot.cn/v1/chat/completions",
                "moonshot-v1-8k",
                new[] { "moonshot-v1-8k", "moonshot-v1-32k", "moonshot-v1-128k", "kimi-latest" },
                "https://platform.moonshot.cn/console/api-keys"),

            Preset("zhipu", "智谱 GLM", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://open.bigmodel.cn/api/paas/v4/chat/completions",
                "glm-4-flash",
                new[] { "glm-4-flash", "glm-4-air", "glm-4-plus", "glm-4-long" },
                "https://bigmodel.cn/usercenter/apikeys",
                "注意地址是 /api/paas/v4，不是常见的 /v1。"),

            Preset("dashscope", "阿里通义千问", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://dashscope.aliyuncs.com/compatible-mode/v1/chat/completions",
                "qwen-plus",
                new[] { "qwen-plus", "qwen-turbo", "qwen-max", "qwen-long" },
                "https://bailian.console.aliyun.com/",
                "走 DashScope OpenAI 兼容模式端点。"),

            Preset("volces", "火山方舟 · 豆包", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://ark.cn-beijing.volces.com/api/v3/chat/completions",
                "doubao-1-5-pro-32k-250115",
                new[] { "doubao-1-5-pro-32k-250115", "doubao-seed-1-6-250615" },
                "https://console.volcengine.com/ark",
                "按量计费端点（/api/v3），模型名可填模型 ID 或推理接入点 ID（ep- 开头）。"),

            Preset("volces-plan", "火山方舟（Agent Plan）", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://ark.cn-beijing.volces.com/api/plan/v3/chat/completions",
                "ark-code-latest",
                new[] { "ark-code-latest", "deepseek-v4-flash", "glm-latest" },
                "https://console.volcengine.com/ark",
                "需用 Agent Plan 专属 API Key，支持 OpenAI（/api/plan/v3）或 Anthropic（/api/plan）。"),

            Preset("hunyuan", "腾讯混元", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.hunyuan.cloud.tencent.com/v1/chat/completions",
                "hunyuan-turbos-latest",
                new[] { "hunyuan-turbos-latest", "hunyuan-lite" },
                "https://console.cloud.tencent.com/hunyuan/api-key"),

            Preset("qianfan", "百度文心", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://qianfan.baidubce.com/v2/chat/completions",
                "ernie-4.5-turbo-128k",
                new[] { "ernie-4.5-turbo-128k", "ernie-speed-128k" },
                "https://console.bce.baidu.com/iam/#/iam/apikey/list",
                "使用千帆 v2 接口。"),

            Preset("minimax", "MiniMax", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.minimax.chat/v1/chat/completions",
                "MiniMax-Text-01",
                new[] { "MiniMax-Text-01", "MiniMax-M1" },
                "https://platform.minimaxi.com/user-center/basic-information/interface-key",
                "模型名区分大小写，请勿改成全小写。"),

            Preset("stepfun", "阶跃星辰 StepFun", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.stepfun.com/v1/chat/completions",
                "step-2-16k",
                new[] { "step-2-16k", "step-1-8k", "step-1-flash" },
                "https://platform.stepfun.com/interface-key"),

            Preset("lingyiwanwu", "零一万物 Yi", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.lingyiwanwu.com/v1/chat/completions",
                "yi-lightning",
                new[] { "yi-lightning", "yi-large", "yi-medium" },
                "https://platform.lingyiwanwu.com/apikeys"),

            Preset("siliconflow", "硅基流动 SiliconFlow", GroupDomestic, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.siliconflow.cn/v1/chat/completions",
                "deepseek-ai/DeepSeek-V3",
                new[] { "deepseek-ai/DeepSeek-V3", "deepseek-ai/DeepSeek-R1", "Qwen/Qwen2.5-72B-Instruct" },
                "https://cloud.siliconflow.cn/account/ak",
                "模型名形如 组织/模型 且区分大小写。"),

            Preset("mimo", "小米 Mimo（Token Plan）", GroupDomestic, ApiWire.AnthropicMessages, ApiAuth.ApiKeyHeader,
                "https://token-plan-cn.xiaomimimo.com/anthropic/v1/messages",
                "mimo-v2.5-pro",
                new[] { "mimo-v2.5-pro" },
                "https://xiaomimimo.com",
                "Anthropic 格式，但认证头走 api-key。"),

            // 国际主流
            Preset("openai", "OpenAI", GroupGlobal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.openai.com/v1/chat/completions",
                "gpt-4o-mini",
                new[] { "gpt-4o-mini", "gpt-4o", "gpt-4.1-mini", "gpt-4.1" },
                "https://platform.openai.com/api-keys"),

            Preset("anthropic", "Claude（Anthropic）", GroupGlobal, ApiWire.AnthropicMessages, ApiAuth.XApiKey,
                "https://api.anthropic.com/v1/messages",
                "claude-sonnet-4-5",
                new[] { "claude-sonnet-4-5", "claude-haiku-4-5", "claude-opus-4-1" },
                "https://console.anthropic.com/settings/keys",
                "Anthropic 格式：认证走 x-api-key，system 为顶层字段。",
                modelsEndpoint: "https://api.anthropic.com/v1/models?limit=1000"),

            Preset("gemini", "Google Gemini", GroupGlobal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://generativelanguage.googleapis.com/v1beta/openai/chat/completions",
                "gemini-2.0-flash",
                new[] { "gemini-2.0-flash", "gemini-2.5-flash", "gemini-2.5-pro" },
                "https://aistudio.google.com/apikey",
                "走 Gemini 的 OpenAI 兼容端点。"),

            Preset("xai", "xAI Grok", GroupGlobal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.x.ai/v1/chat/completions",
                "grok-3-mini",
                new[] { "grok-3", "grok-3-mini" },
                "https://console.x.ai"),

            Preset("mistral", "Mistral", GroupGlobal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.mistral.ai/v1/chat/completions",
                "mistral-large-latest",
                new[] { "mistral-large-latest", "mistral-small-latest" },
                "https://console.mistral.ai/api-keys"),

            Preset("groq", "Groq", GroupGlobal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://api.groq.com/openai/v1/chat/completions",
                "llama-3.3-70b-versatile",
                new[] { "llama-3.3-70b-versatile", "llama-3.1-8b-instant" },
                "https://console.groq.com/keys"),

            // 聚合中转
            Preset("openrouter", "OpenRouter", GroupRelay, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "https://openrouter.ai/api/v1/chat/completions",
                "openai/gpt-4o-mini",
                new[] { "openai/gpt-4o-mini", "anthropic/claude-sonnet-4.5", "google/gemini-2.5-flash", "deepseek/deepseek-chat" },
                "https://openrouter.ai/keys",
                "一个 Key 通吃多家模型，模型名形如 厂商/型号。",
                new[] { ("HTTP-Referer", "https://github.com/hanmin0822/MisakaTranslator"), ("X-Title", "MisakaTranslator") }),

            Preset("relay", "自建中转（One API / New API 等）", GroupRelay, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "http://localhost:3000/v1/chat/completions",
                "deepseek-chat",
                new[] { "deepseek-chat", "gpt-4o-mini", "claude-sonnet-4-5" },
                "https://github.com/songquanpeng/one-api",
                "将地址改为中转服务地址，模型名填后台配置的名称。"),

            // 本地部署
            Preset("ollama", "Ollama（本机）", GroupLocal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "http://localhost:11434/v1/chat/completions",
                "qwen2.5:7b",
                new[] { "qwen2.5:7b", "qwen2.5:14b", "deepseek-r1:7b" },
                "https://ollama.com",
                "本地无需鉴权，API Key 填任意非空值（如 ollama）即可。"),

            Preset("lmstudio", "LM Studio（本机）", GroupLocal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "http://localhost:1234/v1/chat/completions",
                "local-model",
                new[] { "local-model" },
                "https://lmstudio.ai",
                "在 LM Studio 中开启 Local Server，API Key 填任意非空值。"),

            Preset("vllm", "vLLM / 自建推理服务", GroupLocal, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "http://localhost:8000/v1/chat/completions",
                "Qwen/Qwen2.5-7B-Instruct",
                new[] { "Qwen/Qwen2.5-7B-Instruct" },
                "https://docs.vllm.ai",
                "模型名填启动参数 --served-model-name 指定的名称，Key 填任意非空值。"),

            // 自定义
            Preset(IdCustom, "自定义 / 其它", GroupCustom, ApiWire.OpenAiChat, ApiAuth.Bearer,
                "", "", Array.Empty<string>(), "",
                "地址、协议、认证方式全部自定义。地址含 /messages 时自动按 Anthropic 格式处理。"),
        };
    }
}
