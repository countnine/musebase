using System.Net;
using System.Text.Json;

namespace Musebase.Core.Translation;

/// <summary>
/// LLM 공급자가 돌려준 오류. 상태 코드는 <see cref="HttpRequestException.StatusCode"/>에 그대로 두고
/// (폴백과 확인 화면이 401·402·429를 구분한다), 공급자가 말한 이유 한 줄을 <see cref="Detail"/>에 담는다.
/// 본문을 버리면 "키 종류가 맞지 않거나…" 같은 추측만 남는다.
/// </summary>
public sealed class ProviderHttpException(HttpStatusCode status, string detail)
    : HttpRequestException($"HTTP {(int)status}: {detail}", null, status)
{
    /// <summary>공급자가 준 이유(없으면 본문 앞부분).</summary>
    public string Detail { get; } = detail;

    /// <summary>
    /// 실패 응답에서 이유를 뽑는다. Anthropic(<c>error.message</c>)과 OpenRouter/OpenAI 계열
    /// (<c>error.message</c>) 모두 같은 자리다. JSON이 아니면 본문 앞 300자.
    /// </summary>
    public static async Task<ProviderHttpException> FromResponseAsync(
        HttpResponseMessage response, CancellationToken ct = default)
    {
        var body = response.Content is null
            ? ""
            : await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return new ProviderHttpException(response.StatusCode, DetailOf(body));
    }

    private static string DetailOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(message.GetString()))
                return message.GetString()!.Trim();
        }
        catch (JsonException)
        {
            // JSON이 아니면 아래에서 본문 그대로 쓴다.
        }

        var text = body.Trim();
        if (text.Length == 0) return "응답 본문이 비어 있습니다";
        return text.Length > 300 ? text[..300] + "…" : text;
    }
}
