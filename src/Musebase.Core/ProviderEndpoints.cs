namespace Musebase.Core;

/// <summary>
/// LLM 제공자 API 주소. 환경변수로 LiteLLM 같은 게이트웨이를 거치게 할 수 있다(그때 API 키는 게이트웨이의 가상 키).
/// 값이 없으면 제공자 기본 주소를 쓴다.
/// </summary>
public static class ProviderEndpoints
{
    /// <summary>예: <c>http://127.0.0.1:4000</c></summary>
    public static string AnthropicMessages { get; } =
        Combine(Environment.GetEnvironmentVariable("MUSEBASE_ANTHROPIC_BASE_URL"),
            "https://api.anthropic.com", "/v1/messages");

    /// <summary>예: <c>http://127.0.0.1:4000/v1</c></summary>
    public static string OpenRouterChat { get; } =
        Combine(Environment.GetEnvironmentVariable("MUSEBASE_OPENROUTER_BASE_URL"),
            "https://openrouter.ai/api/v1", "/chat/completions");

    /// <summary>예: <c>http://127.0.0.1:4000/gemini/v1beta</c></summary>
    public static string GeminiModels { get; } =
        Combine(Environment.GetEnvironmentVariable("MUSEBASE_GEMINI_BASE_URL"),
            "https://generativelanguage.googleapis.com/v1beta", "/models");

    public static string Combine(string? overrideBase, string defaultBase, string path) =>
        (string.IsNullOrWhiteSpace(overrideBase) ? defaultBase : overrideBase.Trim().TrimEnd('/')) + path;
}
