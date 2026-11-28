#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TranslatorLibrary.LLM;

namespace TranslatorLibrary
{
    /// <summary>
    /// 通用大模型翻译器（支持 OpenAI 兼容 / Anthropic 双协议、多配置方案、上下文滑动窗口）。
    /// </summary>
    public class LlmTranslator : ITranslator
    {
        private LlmConfig? _explicitConfig;
        private string? _profileName;
        private string _errorInfo = "";
        private readonly Queue<(string Src, string Dst)> _history = new Queue<(string, string)>();
        private readonly object _historyLock = new object();

        public LlmResult? LastResult { get; private set; }

        public LlmTranslator() { }

        public LlmTranslator(LlmConfig config)
        {
            _explicitConfig = config;
        }

        public void TranslatorInit(string param1 = "", string param2 = "")
        {
            _profileName = string.IsNullOrWhiteSpace(param1) ? null : param1.Trim();
            ClearHistory();
        }

        public void ClearHistory()
        {
            lock (_historyLock)
            {
                _history.Clear();
            }
        }

        public string GetLastError() => _errorInfo;

        public async Task<string?> TranslateAsync(string sourceText, string desLang, string srcLang)
        {
            if (string.IsNullOrWhiteSpace(sourceText))
            {
                _errorInfo = "Source text is empty";
                return null;
            }

            var config = ResolveConfig();
            if (string.IsNullOrWhiteSpace(config.ApiKey))
            {
                _errorInfo = "大模型 API Key 未配置，请先在设置 → 大模型翻译(通用) 中填写。";
                return null;
            }

            var service = LlmServiceFactory.Create(config);
            var sysPromptTemplate = string.IsNullOrWhiteSpace(config.SystemPrompt)
                ? LlmConfig.DefaultTranslationSystemPrompt
                : config.SystemPrompt;

            var sysPrompt = sysPromptTemplate
                .Replace("{srcLang}", FormatLang(srcLang))
                .Replace("{dstLang}", FormatLang(desLang));

            List<LLM.ChatMessage>? historyMessages = null;
            if (config.ContextHistoryCount > 0)
            {
                lock (_historyLock)
                {
                    if (_history.Count > 0)
                    {
                        historyMessages = new List<LLM.ChatMessage>(_history.Count * 2);
                        foreach (var item in _history)
                        {
                            historyMessages.Add(LLM.ChatMessage.User(item.Src));
                            historyMessages.Add(LLM.ChatMessage.Assistant(item.Dst));
                        }
                    }
                }
            }

            var options = new LlmCompletionOptions
            {
                MaxTokens = config.MaxTokens > 0 ? config.MaxTokens : 2048,
                Temperature = config.Temperature,
                Model = config.Model
            };

            var result = await service.CompleteTextAsync(sourceText, sysPrompt, options, historyMessages)
                .ConfigureAwait(false);
            LastResult = result;

            if (!result.IsUsable)
            {
                _errorInfo = result.Text;
                return null;
            }

            if (config.ContextHistoryCount > 0)
            {
                lock (_historyLock)
                {
                    _history.Enqueue((sourceText, result.Text));
                    while (_history.Count > config.ContextHistoryCount)
                        _history.Dequeue();
                }
            }

            _errorInfo = "";
            return result.Text;
        }

        private LlmConfig ResolveConfig()
        {
            if (_explicitConfig != null)
                return _explicitConfig;

            var mgr = LlmProfileManager.Shared;
            if (!string.IsNullOrEmpty(_profileName) && mgr.Profiles.TryGetValue(_profileName!, out var named))
                return named;

            return mgr.ActiveProfile;
        }

        private static string FormatLang(string code) => (code ?? "").Trim().ToLowerInvariant() switch
        {
            "jp" or "ja" or "jpn" => "Japanese",
            "zh" or "zh-cn" or "chi" => "Simplified Chinese",
            "zh-tw" => "Traditional Chinese",
            "en" or "eng" => "English",
            "kr" or "ko" or "kor" => "Korean",
            "ru" or "rus" => "Russian",
            "fr" or "fra" => "French",
            _ => string.IsNullOrWhiteSpace(code) ? "auto" : code!
        };
    }
}
