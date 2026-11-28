#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TranslatorLibrary.LLM
{
    public abstract class StreamingLlmServiceBase : ILlmService
    {
        public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(45);
        private const int MaxRetries = 2;

        private static readonly TimeSpan[] Backoff =
        {
            TimeSpan.FromMilliseconds(600),
            TimeSpan.FromSeconds(2),
        };

        protected readonly LlmConfig Config;

        protected StreamingLlmServiceBase(LlmConfig config)
        {
            Config = config ?? throw new ArgumentNullException(nameof(config));
        }

        protected sealed class StreamState
        {
            public StringBuilder Text { get; } = new StringBuilder();
            public StringBuilder Reasoning { get; } = new StringBuilder();
            public int InputTokens { get; set; }
            public int OutputTokens { get; set; }
            public int CachedInputTokens { get; set; }
            public string? FinishReason { get; set; }
            public bool Truncated { get; set; }
            public bool Finished { get; set; }
            public string? ServerError { get; set; }
        }

        protected abstract string BuildRequestBody(
            string prompt,
            string? systemPrompt,
            LlmCompletionOptions options,
            IReadOnlyList<ChatMessage>? history);

        protected abstract void OnStreamEvent(JsonElement evt, StreamState state, LlmCompletionOptions options);

        protected abstract void ParseNonStreamResponse(JsonElement root, StreamState state);

        public async Task<LlmResult> CompleteTextAsync(
            string prompt,
            string? systemPrompt = null,
            LlmCompletionOptions? options = null,
            IReadOnlyList<ChatMessage>? history = null)
        {
            options ??= new LlmCompletionOptions
            {
                MaxTokens = Config.MaxTokens,
                Temperature = Config.Temperature,
                Model = Config.Model
            };

            if (string.IsNullOrWhiteSpace(Config.ApiKey))
                return new LlmResult { IsError = true, Text = "API Key 不能为空" };

            var endpoint = ApiProviders.ResolveEndpoint(Config);
            if (string.IsNullOrWhiteSpace(endpoint))
                return new LlmResult { IsError = true, Text = "API 地址不能为空" };

            var sw = Stopwatch.StartNew();
            var http = CommonFunction.GetLlmHttpClient();

            for (int attempt = 0; attempt <= MaxRetries; attempt++)
            {
                var bodyJson = BuildRequestBody(prompt, systemPrompt, options, history);
                using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
                };
                ApiProviders.ApplyHeaders(req.Headers, Config);

                try
                {
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, options.CancellationToken).ConfigureAwait(false);

                    if (!resp.IsSuccessStatusCode)
                    {
                        var errBody = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (ShouldRetry(resp.StatusCode) && attempt < MaxRetries)
                        {
                            await Task.Delay(Backoff[attempt], options.CancellationToken).ConfigureAwait(false);
                            continue;
                        }
                        return new LlmResult
                        {
                            IsError = true,
                            Text = $"API 错误 ({(int)resp.StatusCode}): {ApiErrors.Describe(resp.StatusCode, errBody)}",
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }

                    var state = new StreamState();
                    var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";

                    if (mediaType.IndexOf("text/event-stream", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        await ReadSseStreamAsync(resp, state, options).ConfigureAwait(false);
                    }
                    else
                    {
                        // 某些网关忽略 stream=true 直接返回完整 JSON，这里也兼容解析
                        var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (raw.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        {
                            ParseSseText(raw, state, options);
                        }
                        else
                        {
                            using var doc = JsonDocument.Parse(raw);
                            ParseNonStreamResponse(doc.RootElement, state);
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(state.ServerError))
                    {
                        return new LlmResult
                        {
                            IsError = true,
                            Text = $"服务端错误：{state.ServerError}",
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }

                    var text = state.Text.ToString().Trim();
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return new LlmResult
                        {
                            IsError = true,
                            Text = "服务端返回了空内容",
                            Reasoning = state.Reasoning.ToString(),
                            ElapsedMs = sw.ElapsedMilliseconds
                        };
                    }

                    return new LlmResult
                    {
                        Text = text,
                        Reasoning = state.Reasoning.ToString(),
                        InputTokens = state.InputTokens,
                        OutputTokens = state.OutputTokens,
                        CachedInputTokens = state.CachedInputTokens,
                        Truncated = state.Truncated,
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }
                catch (OperationCanceledException)
                {
                    return new LlmResult
                    {
                        IsCanceled = true,
                        Text = "请求已取消或超时",
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }
                catch (Exception ex) when (attempt < MaxRetries && IsTransientException(ex))
                {
                    await Task.Delay(Backoff[attempt], options.CancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    return new LlmResult
                    {
                        IsError = true,
                        Text = $"请求异常：{ex.Message}",
                        ElapsedMs = sw.ElapsedMilliseconds
                    };
                }
            }

            return new LlmResult { IsError = true, Text = "重试次数耗尽", ElapsedMs = sw.ElapsedMilliseconds };
        }

        private async Task ReadSseStreamAsync(HttpResponseMessage resp, StreamState state, LlmCompletionOptions options)
        {
            var idleTimeout = options.IdleTimeout > TimeSpan.Zero ? options.IdleTimeout : DefaultIdleTimeout;
            using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (true)
            {
                options.CancellationToken.ThrowIfCancellationRequested();

                var readTask = reader.ReadLineAsync();
                var delayTask = Task.Delay(idleTimeout, options.CancellationToken);
                var completed = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                if (completed == delayTask)
                    throw new TimeoutException($"流式响应超过 {(int)idleTimeout.TotalSeconds}s 无数据");

                var line = await readTask.ConfigureAwait(false);
                if (line == null) break;

                ProcessSseLine(line, state, options);
            }
        }

        private void ParseSseText(string raw, StreamState state, LlmCompletionOptions options)
        {
            using var sr = new StringReader(raw);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                ProcessSseLine(line, state, options);
            }
        }

        private void ProcessSseLine(string line, StreamState state, LlmCompletionOptions options)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(":", StringComparison.Ordinal))
                return;

            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return;

            var data = line.Substring(5).Trim();
            if (data == "[DONE]")
            {
                state.Finished = true;
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(data);
                OnStreamEvent(doc.RootElement, state, options);
            }
            catch
            {
                // Ignore malformed SSE event chunk
            }
        }

        private static bool ShouldRetry(HttpStatusCode status) =>
            (int)status == 429 || (int)status >= 500;

        private static bool IsTransientException(Exception ex) =>
            ex is HttpRequestException || ex is IOException || ex is TimeoutException;

        protected static bool TryInt(JsonElement obj, string name, out int value)
        {
            value = 0;
            if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number)
            {
                value = el.GetInt32();
                return true;
            }
            return false;
        }

        protected static bool TryString(JsonElement obj, string name, out string value)
        {
            value = "";
            if (obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
            {
                value = el.GetString() ?? "";
                return value.Length > 0;
            }
            return false;
        }
    }
}
