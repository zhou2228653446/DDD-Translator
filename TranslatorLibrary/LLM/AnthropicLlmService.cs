#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace TranslatorLibrary.LLM
{
    public class AnthropicLlmService : StreamingLlmServiceBase
    {
        public AnthropicLlmService(LlmConfig config) : base(config) { }

        protected override string BuildRequestBody(
            string prompt,
            string? systemPrompt,
            LlmCompletionOptions options,
            IReadOnlyList<ChatMessage>? history)
        {
            var model = !string.IsNullOrEmpty(options.Model) ? options.Model : Config.Model;
            var messages = new List<object>(4 + (history?.Count ?? 0));
            ChatMessage.AppendTo(messages, history);
            if (!string.IsNullOrWhiteSpace(options.ImageBase64))
            {
                var contentBlocks = new object[]
                {
                    new
                    {
                        type = "image",
                        source = new
                        {
                            type = "base64",
                            media_type = options.ImageMimeType,
                            data = options.ImageBase64
                        }
                    },
                    new { type = "text", text = prompt }
                };
                messages.Add(new { role = "user", content = contentBlocks });
            }
            else
            {
                messages.Add(new { role = "user", content = prompt });
            }

            var request = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["stream"] = true,
                ["max_tokens"] = options.MaxTokens > 0 ? options.MaxTokens : 2048,
                ["temperature"] = options.Temperature,
                ["messages"] = messages
            };

            if (!string.IsNullOrWhiteSpace(systemPrompt))
            {
                request["system"] = new[]
                {
                    new Dictionary<string, object?>
                    {
                        ["type"] = "text",
                        ["text"] = systemPrompt!.Trim(),
                        ["cache_control"] = new Dictionary<string, object?> { ["type"] = "ephemeral" }
                    }
                };
            }

            return JsonSerializer.Serialize(request);
        }

        protected override void OnStreamEvent(JsonElement evt, StreamState state, LlmCompletionOptions options)
        {
            if (!evt.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                return;

            switch (typeEl.GetString())
            {
                case "message_start":
                    if (evt.TryGetProperty("message", out var msg) &&
                        msg.TryGetProperty("usage", out var startUsage))
                    {
                        if (TryInt(startUsage, "input_tokens", out var input))
                            state.InputTokens = input;
                        if (TryInt(startUsage, "cache_read_input_tokens", out var cacheRead))
                            state.CachedInputTokens = cacheRead;
                    }
                    break;

                case "content_block_delta":
                    if (evt.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    {
                        var deltaType = delta.TryGetProperty("type", out var dt) ? dt.GetString() : "";
                        if (deltaType == "thinking_delta" && TryString(delta, "thinking", out var thinking))
                        {
                            state.Reasoning.Append(thinking);
                        }
                        else if (TryString(delta, "text", out var text))
                        {
                            state.Text.Append(text);
                            options.OnStreamText?.Invoke(state.Text.ToString());
                        }
                    }
                    break;

                case "message_delta":
                    if (evt.TryGetProperty("delta", out var msgDelta) &&
                        msgDelta.TryGetProperty("stop_reason", out var sr) &&
                        sr.ValueKind == JsonValueKind.String)
                    {
                        state.FinishReason = sr.GetString();
                        state.Truncated = string.Equals(state.FinishReason, "max_tokens", StringComparison.OrdinalIgnoreCase);
                    }
                    if (evt.TryGetProperty("usage", out var deltaUsage) &&
                        TryInt(deltaUsage, "output_tokens", out var output))
                    {
                        state.OutputTokens = output;
                    }
                    break;

                case "message_stop":
                    state.Finished = true;
                    break;

                case "error":
                    if (evt.TryGetProperty("error", out var err))
                    {
                        state.ServerError = TryString(err, "message", out var m) ? m : err.ToString();
                    }
                    break;
            }
        }

        protected override void ParseNonStreamResponse(JsonElement root, StreamState state)
        {
            if (root.TryGetProperty("error", out var err))
            {
                state.ServerError = TryString(err, "message", out var m) ? m : err.ToString();
                return;
            }

            if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                if (TryInt(usage, "input_tokens", out var input)) state.InputTokens = input;
                if (TryInt(usage, "output_tokens", out var output)) state.OutputTokens = output;
            }

            if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var block in content.EnumerateArray())
                {
                    if (block.TryGetProperty("type", out var bt) && bt.GetString() == "text" &&
                        TryString(block, "text", out var txt))
                    {
                        state.Text.Append(txt);
                    }
                }
                state.Finished = true;
            }
        }
    }
}
