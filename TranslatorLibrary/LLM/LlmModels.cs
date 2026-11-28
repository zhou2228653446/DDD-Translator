#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TranslatorLibrary.LLM
{
    public interface ILlmService
    {
        Task<LlmResult> CompleteTextAsync(
            string prompt,
            string? systemPrompt = null,
            LlmCompletionOptions? options = null,
            IReadOnlyList<ChatMessage>? history = null);
    }

    public class LlmConfig
    {
        public string Provider { get; set; } = ApiProviders.IdOpenAi;
        public string ApiUrl { get; set; } = "https://api.openai.com/v1/chat/completions";
        public string ApiKey { get; set; } = "";
        public string Model { get; set; } = "gpt-4o-mini";
        public string AuthOverride { get; set; } = "";

        public string SystemPrompt { get; set; } = DefaultTranslationSystemPrompt;
        public double Temperature { get; set; } = 0.3;
        public int MaxTokens { get; set; } = 2048;
        public int ContextHistoryCount { get; set; } = 3;

        public const string DefaultTranslationSystemPrompt =
            "You are a professional Galgame and visual novel translator. " +
            "Translate the user's text from {srcLang} to {dstLang} naturally, accurately, and idiomatically. " +
            "Preserve character tone, honorifics/nuance where appropriate, and output ONLY the translated text without explanations or quotes.";

        public LlmConfig Clone() => new LlmConfig
        {
            Provider = Provider,
            ApiUrl = ApiUrl,
            ApiKey = ApiKey,
            Model = Model,
            AuthOverride = AuthOverride,
            SystemPrompt = SystemPrompt,
            Temperature = Temperature,
            MaxTokens = MaxTokens,
            ContextHistoryCount = ContextHistoryCount
        };
    }

    public class ChatMessage
    {
        public string Role { get; set; } = "user";
        public string Content { get; set; } = "";

        public ChatMessage() { }

        public ChatMessage(string role, string content)
        {
            Role = role;
            Content = content;
        }

        public static ChatMessage User(string content) => new ChatMessage("user", content);
        public static ChatMessage Assistant(string content) => new ChatMessage("assistant", content);

        public static void AppendTo(List<object> messages, IReadOnlyList<ChatMessage>? history)
        {
            if (history == null) return;
            foreach (var m in history)
            {
                if (m == null || string.IsNullOrWhiteSpace(m.Content)) continue;
                var role = string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                    ? "assistant"
                    : "user";
                messages.Add(new { role, content = m.Content });
            }
        }
    }

    public class LlmCompletionOptions
    {
        public int MaxTokens { get; set; } = 2048;
        public double Temperature { get; set; } = 0.3;
        public string Model { get; set; } = "";
        public CancellationToken CancellationToken { get; set; } = default;
        public TimeSpan IdleTimeout { get; set; } = TimeSpan.Zero;
        public Action<string>? OnStreamText { get; set; }
        public string? ImageBase64 { get; set; }
        public string ImageMimeType { get; set; } = "image/png";
    }

    public class LlmResult
    {
        public string Text { get; set; } = "";
        public string Reasoning { get; set; } = "";
        public int InputTokens { get; set; }
        public int OutputTokens { get; set; }
        public int CachedInputTokens { get; set; }
        public bool IsError { get; set; }
        public bool IsCanceled { get; set; }
        public bool Truncated { get; set; }
        public long ElapsedMs { get; set; }

        public bool IsUsable => !IsError && !IsCanceled && !string.IsNullOrWhiteSpace(Text);
    }

    public static class ApiErrors
    {
        private const int MaxBodyChars = 500;

        public static string Describe(HttpStatusCode status, string? body)
        {
            var detail = ExtractMessage(body);
            var hint = Hint(status, detail);

            if (string.IsNullOrWhiteSpace(detail))
                return string.IsNullOrWhiteSpace(hint) ? $"HTTP {(int)status}" : hint;

            var text = string.IsNullOrEmpty(hint) ? detail : $"{detail}（{hint}）";
            return text.Length > MaxBodyChars ? text.Substring(0, MaxBodyChars) + "…" : text;
        }

        private static string ExtractMessage(string? body)
        {
            if (string.IsNullOrWhiteSpace(body)) return "";

            try
            {
                using var doc = JsonDocument.Parse(body!);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("error", out var err))
                    {
                        if (err.ValueKind == JsonValueKind.Object &&
                            err.TryGetProperty("message", out var em) &&
                            em.ValueKind == JsonValueKind.String)
                            return Collapse(em.GetString());

                        if (err.ValueKind == JsonValueKind.String)
                            return Collapse(err.GetString());
                    }

                    if (root.TryGetProperty("message", out var m) &&
                        m.ValueKind == JsonValueKind.String)
                        return Collapse(m.GetString());
                }
            }
            catch
            {
                // Non-JSON response body
            }

            return Collapse(body);
        }

        private static string Hint(HttpStatusCode status, string detail)
        {
            var d = detail.ToLowerInvariant();

            if (status == HttpStatusCode.Unauthorized || status == HttpStatusCode.Forbidden)
                return "API Key 无效或没有该模型的权限";
            if (status == HttpStatusCode.NotFound)
                return "地址或模型名不对";
            if ((int)status == 429)
                return "触发限流，稍后再试";
            if ((int)status == 402 || d.Contains("insufficient") || d.Contains("balance") || d.Contains("quota"))
                return "账户余额 / 额度不足";
            if (d.Contains("model") && (d.Contains("not found") || d.Contains("not exist") || d.Contains("invalid")))
                return "模型名不对，可在设置页点击「拉取列表」选择真实型号";

            return "";
        }

        private static string Collapse(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            return string.Join(" ", s!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
    }
}
