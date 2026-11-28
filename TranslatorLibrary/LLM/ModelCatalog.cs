#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TranslatorLibrary.LLM
{
    public sealed class ModelInfo
    {
        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public bool IsChatLike { get; set; } = true;
        public override string ToString() => Id;
    }

    public sealed class ModelCatalogResult
    {
        public bool Ok { get; set; }
        public IReadOnlyList<ModelInfo> Models { get; set; } = Array.Empty<ModelInfo>();
        public string Error { get; set; } = "";
        public string Url { get; set; } = "";

        public static ModelCatalogResult Success(string url, IReadOnlyList<ModelInfo> models) =>
            new ModelCatalogResult { Ok = true, Url = url, Models = models };

        public static ModelCatalogResult Fail(string url, string error) =>
            new ModelCatalogResult { Ok = false, Url = url, Error = error };
    }

    public static class ModelCatalog
    {
        private static readonly string[] ChatSuffixes =
        {
            "/chat/completions",
            "/text/chatcompletion_v2",
            "/completions",
            "/messages",
            "/responses",
        };

        private static readonly string[] NonChatMarkers =
        {
            "embed", "rerank", "whisper", "tts", "speech", "transcribe",
            "dall-e", "dalle", "moderation", "stable-diffusion", "sdxl",
            "flux", "bge-", "gte-", "ocr", "audio", "realtime", "sora",
            "seedream", "seedance",
        };

        private static readonly string[] ContainerKeys =
        {
            "data", "models", "model_list", "modelList", "items", "list", "result", "results",
        };

        public static string? DeriveModelsUrl(string? chatUrl)
        {
            if (string.IsNullOrWhiteSpace(chatUrl)) return null;

            var raw = chatUrl!.Trim();
            var query = "";
            var q = raw.IndexOf('?');
            if (q >= 0)
            {
                query = raw.Substring(q);
                raw = raw.Substring(0, q);
            }
            raw = raw.TrimEnd('/');

            var schemeEnd = raw.IndexOf("://", StringComparison.Ordinal);
            var searchFrom = schemeEnd < 0 ? 0 : schemeEnd + 3;
            var slash = raw.IndexOf('/', searchFrom);

            var origin = slash < 0 ? raw : raw.Substring(0, slash);
            var path = slash < 0 ? "" : raw.Substring(slash);

            if (origin.Length == 0) return null;
            if (origin.IndexOf("://", StringComparison.Ordinal) < 0)
                origin = (IsLocalHost(origin) ? "http://" : "https://") + origin;

            foreach (var suffix in ChatSuffixes)
            {
                if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    return origin + path.Substring(0, path.Length - suffix.Length) + "/models" + query;
            }

            if (path.EndsWith("/api/plan", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/api/coding", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("/anthropic", StringComparison.OrdinalIgnoreCase))
            {
                return origin + path + "/v1/models" + query;
            }

            if (IsVersionSegment(path))
                return origin + path + "/models" + query;

            return null;
        }

        private static bool IsVersionSegment(string path)
        {
            if (path.Length < 2 || path[0] != '/') return false;
            var last = path.Substring(path.LastIndexOf('/') + 1);
            if (last.Length < 2 || (last[0] != 'v' && last[0] != 'V')) return false;

            var i = 1;
            while (i < last.Length && char.IsDigit(last[i])) i++;
            if (i == 1) return false;
            while (i < last.Length && char.IsLetter(last[i])) i++;
            return i == last.Length;
        }

        private static bool IsLocalHost(string origin)
        {
            var host = origin;
            var colon = host.LastIndexOf(':');
            if (colon > 0) host = host.Substring(0, colon);
            return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                || host == "127.0.0.1"
                || host == "[::1]";
        }

        public static string? ResolveModelsUrl(LlmConfig config)
        {
            var derived = DeriveModelsUrl(config.ApiUrl);
            var preset = ApiProviders.Find(config.Provider);
            var explicitUrl = preset?.ModelsEndpoint;

            if (!string.IsNullOrWhiteSpace(derived))
            {
                if (!string.IsNullOrWhiteSpace(explicitUrl) && SameHost(derived!, explicitUrl!))
                    return AppendMissingQuery(derived!, explicitUrl!);
                return derived;
            }

            return string.IsNullOrWhiteSpace(explicitUrl) ? null : explicitUrl;
        }

        private static bool SameHost(string a, string b)
        {
            return Uri.TryCreate(a, UriKind.Absolute, out var ua)
                && Uri.TryCreate(b, UriKind.Absolute, out var ub)
                && string.Equals(ua.Host, ub.Host, StringComparison.OrdinalIgnoreCase);
        }

        private static string AppendMissingQuery(string target, string reference)
        {
            if (target.IndexOf('?') >= 0) return target;
            var q = reference.IndexOf('?');
            return q < 0 ? target : target + reference.Substring(q);
        }

        public static async Task<ModelCatalogResult> FetchAsync(
            LlmConfig config,
            CancellationToken ct = default)
        {
            var url = ResolveModelsUrl(config);
            if (string.IsNullOrWhiteSpace(url))
                return ModelCatalogResult.Fail("", "无法从当前 API 地址推导出 /models 地址，请填写完整的对话端点或手动输入模型名。");

            if (string.IsNullOrWhiteSpace(config.ApiKey))
                return ModelCatalogResult.Fail(url!, "请先填写 API Key 再拉取模型列表。");

            try
            {
                var http = CommonFunction.GetLlmHttpClient();
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                ApiProviders.ApplyHeaders(req.Headers, config);

                using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);

                if (!resp.IsSuccessStatusCode)
                    return ModelCatalogResult.Fail(url!, $"拉取失败（{(int)resp.StatusCode}）：{ApiErrors.Describe(resp.StatusCode, body)}");

                var models = ParseModels(body);
                if (models.Count == 0)
                    return ModelCatalogResult.Fail(url!, "服务端返回了 200，但未解析出任何模型 ID。");

                return ModelCatalogResult.Success(url!, models);
            }
            catch (OperationCanceledException)
            {
                return ModelCatalogResult.Fail(url!, "拉取模型列表超时或已取消。");
            }
            catch (Exception ex)
            {
                return ModelCatalogResult.Fail(url!, $"网络请求异常：{ex.Message}");
            }
        }

        public static IReadOnlyList<ModelInfo> ParseModels(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return Array.Empty<ModelInfo>();

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            JsonElement arr = default;
            if (root.ValueKind == JsonValueKind.Array)
            {
                arr = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var key in ContainerKeys)
                {
                    if (root.TryGetProperty(key, out var candidate) && candidate.ValueKind == JsonValueKind.Array)
                    {
                        arr = candidate;
                        break;
                    }
                }
            }

            if (arr.ValueKind != JsonValueKind.Array)
                return Array.Empty<ModelInfo>();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<ModelInfo>();

            foreach (var item in arr.EnumerateArray())
            {
                string id = "";
                string display = "";

                if (item.ValueKind == JsonValueKind.String)
                {
                    id = item.GetString() ?? "";
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    id = FirstString(item, "id", "name", "model");
                    display = FirstString(item, "display_name", "displayName", "name");
                }

                if (string.IsNullOrWhiteSpace(id)) continue;
                id = id.Trim();
                if (id.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                    id = id.Substring("models/".Length);

                if (!seen.Add(id)) continue;

                var lower = id.ToLowerInvariant();
                bool isChat = !NonChatMarkers.Any(m => lower.Contains(m));
                list.Add(new ModelInfo
                {
                    Id = id,
                    DisplayName = string.Equals(display, id, StringComparison.Ordinal) ? "" : display,
                    IsChatLike = isChat
                });
            }

            return list
                .OrderByDescending(m => m.IsChatLike)
                .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static string FirstString(JsonElement obj, params string[] keys)
        {
            foreach (var k in keys)
            {
                if (obj.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    var s = el.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) return s!.Trim();
                }
            }
            return "";
        }
    }
}
