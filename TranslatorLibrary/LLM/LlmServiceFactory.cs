#nullable enable
namespace TranslatorLibrary.LLM
{
    public static class LlmServiceFactory
    {
        public static ILlmService Create(LlmConfig config)
        {
            return ApiProviders.ResolveWire(config) == ApiWire.AnthropicMessages
                ? new AnthropicLlmService(config)
                : new OpenAiLlmService(config);
        }
    }
}
