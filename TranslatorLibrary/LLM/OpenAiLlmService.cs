#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TranslatorLibrary.LLM
{
    public class OpenAiLlmService : StreamingLlmServiceBase
    {
        private static readonly JsonSerializerOptions JsonOpts = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public OpenAiLlmService(LlmConfig config) : base(config) { }

        protected override string BuildRequestBody(
            string prompt,
            string? systemPrompt,
            LlmCompletionOptions options,
            IReadOnlyList<ChatMessage>? history)
        {
            var model = !string.IsNullOrEmpty(options.Model) ? options.Model : Config.Model;
            var messages = new List<object>(4 + (history?.Count ?? 0));

            if (!string.IsNullOrWhiteSpace(systemPrompt))
                messages.Add(new { role = "system", content = systemPrompt!.Trim() });

            ChatMessage.AppendTo(messages, history);
            if (!string.IsNullOrWhiteSpace(options.ImageBase64))
            {
                var contentParts = new object[]
                {
                    new { type = "text", text = prompt },
                    new
                    {
                        type = "image_url",
                        image_url = new { url = $"data:{options.ImageMimeType};base64,{options.ImageBase64}" }
                    }
                };
                messages.Add(new { role = "user", content = contentParts });
            }
            else
            {
                messages.Add(new { role = "user", content = prompt });
            }

            var request = new
            {
                model,
                stream = true,
                messages,
                max_tokens = options.MaxTokens > 0 ? options.MaxTokens : (int?)null,
                temperature = options.Temperature
            };

            return JsonSerializer.Serialize(request, JsonOpts);
        }

        protected override void OnStreamEvent(JsonElement evt, StreamState state, LlmCompletionOptions options)
        {
            if (evt.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (TryInt(usage, "prompt_tokens", out var prompt)) state.InputTokens = prompt;
                if (TryInt(usage, "completion_tokens", out var completion)) state.OutputTokens = completion;
                if (usage.TryGetProperty("prompt_tokens_details", out var details) &&
                    details.ValueKind == JsonValueKind.Object &&
                    TryInt(details, "cached_tokens", out var cached))
                {
                    state.CachedInputTokens = cached;
                }
            }

            if (evt.TryGetProperty("error", out var err))
            {
                state.ServerError = err.ValueKind == JsonValueKind.String
                    ? err.GetString()
                    : (TryString(err, "message", out var m) ? m : err.ToString());
                return;
            }

            if (!evt.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array ||
                choices.GetArrayLength() == 0)
                return;

            var choice0 = choices[0];

            if (choice0.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
            {
                if (!TryString(delta, "reasoning_content", out var reasoning))
                    TryString(delta, "reasoning", out reasoning);
                if (reasoning.Length > 0)
                    state.Reasoning.Append(reasoning);

                if (TryString(delta, "content", out var token) && token.Length > 0)
                {
                    state.Text.Append(token);
                    options.OnStreamText?.Invoke(state.Text.ToString());
                }
            }

            if (choice0.TryGetProperty("finish_reason", out var fr) && fr.ValueKind == JsonValueKind.String)
            {
                state.FinishReason = fr.GetString();
                state.Truncated = string.Equals(state.FinishReason, "length", StringComparison.OrdinalIgnoreCase);
                state.Finished = true;
            }
        }

        protected override void ParseNonStreamResponse(JsonElement root, StreamState state)
        {
            if (root.TryGetProperty("error", out var err))
            {
                state.ServerError = err.ValueKind == JsonValueKind.String
                    ? err.GetString()
                    : (TryString(err, "message", out var m) ? m : err.ToString());
                return;
            }

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (TryInt(usage, "prompt_tokens", out var prompt)) state.InputTokens = prompt;
                if (TryInt(usage, "completion_tokens", out var completion)) state.OutputTokens = completion;
            }

            if (root.TryGetProperty("choices", out var choices) &&
                choices.ValueKind == JsonValueKind.Array &&
                choices.GetArrayLength() > 0 &&
                choices[0].TryGetProperty("message", out var msg) &&
                TryString(msg, "content", out var content))
            {
                state.Text.Append(content);
                state.Finished = true;
            }
        }
    }
}
