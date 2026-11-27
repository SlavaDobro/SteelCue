using SteelCue.Core.Llm;

namespace SteelCue.Providers;

public static class ProviderCatalog
{
    /// <summary>Единственное место регистрации провайдеров.</summary>
    public static LlmProviderRegistry CreateDefault() => new(
    [
        new AnthropicProvider(),
        OpenAiCompatibleProvider.CreateOpenAi(),
        OpenAiCompatibleProvider.CreateCustom(),
    ]);
}
