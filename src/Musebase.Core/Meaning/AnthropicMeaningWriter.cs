using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Musebase.Core.Search;

namespace Musebase.Core.Meaning;

/// <summary>
/// Anthropic Messages API(<c>api.anthropic.com</c>)로 의미를 쓴다 — Claude 모델을 직접 부른다.
///
/// OpenRouter 경유와 같은 모델이라도 플랫폼 수수료가 없고, Anthropic 계정 키 하나로 된다.
/// 바꾸는 것은 <c>model</c> 문자열뿐이다(예: <c>claude-haiku-5-5</c>, <c>claude-opus-5</c>).
/// </summary>
public sealed class AnthropicMeaningWriter : IMeaningWriter
{
    private static readonly string Endpoint = ProviderEndpoints.AnthropicMessages;
    private const string ApiVersion = "2023-06-01";

    /// <summary>가장 싼 Claude 모델 — 요약 한 번에는 충분하다.</summary>
    public const string DefaultModel = "claude-haiku-5-5";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly TimeSpan _timeout;

    public AnthropicMeaningWriter(string apiKey, string? model = null, HttpClient? http = null, int timeoutMs = 60_000)
    {
        _apiKey = apiKey.Trim();
        Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model!.Trim();
        _http = http ?? MeaningHttp.Client;
        _timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000, 180_000));
    }

    public string EngineId => "anthropic";
    public string Model { get; }

    public async Task<MeaningWriteResult> WriteAsync(
        string title, string artist, IReadOnlyList<MeaningSource> sources,
        string targetLang, CancellationToken ct = default)
    {
        if (_apiKey.Length == 0) return MeaningWriteResult.MissingKey();
        if (sources.Count == 0) return MeaningWriteResult.Failed;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);

            var payload = new MessagesRequest
            {
                Model = Model,
                MaxTokens = MeaningPrompt.MaxOutputTokens,
                Messages =
                [
                    new MessageIn
                    {
                        Role = "user",
                        Content = MeaningPrompt.Build(title, artist, sources, targetLang),
                    },
                ],
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(payload, options: Json),
            };
            request.Headers.Add("x-api-key", _apiKey);
            request.Headers.Add("anthropic-version", ApiVersion);

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // 본문을 버리지 않는다 — "잔액 부족"·"모델 없음" 같은 진짜 이유가 여기에만 있다.
                var error = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                return MeaningWriteResult.FromStatus(response.StatusCode, error);
            }

            var body = await response.Content.ReadFromJsonAsync<MessagesResponse>(Json, cts.Token).ConfigureAwait(false);
            var text = body?.Content?.FirstOrDefault(b => b.Type == "text" && !string.IsNullOrWhiteSpace(b.Text))?.Text;
            return string.IsNullOrWhiteSpace(text)
                ? MeaningWriteResult.Failed with { Reason = "응답 본문이 비어 있음" }
                : MeaningWriteResult.Written(text!.Trim());
        }
        catch (OperationCanceledException)
        {
            return MeaningWriteResult.Transient with { Reason = "응답 시간 초과" }; // 타임아웃·취소 — 결과를 모른다
        }
        catch (HttpRequestException ex)
        {
            return MeaningWriteResult.Transient with { Reason = MeaningWriteResult.ReasonOf(ex.Message) }; // 네트워크는 다음에 될 수 있다
        }
        catch (Exception ex)
        {
            return MeaningWriteResult.Failed with { Reason = ex.GetType().Name }; // 조용한 강등
        }
    }

    // ---- 요청/응답 모델(Messages API, 필요한 필드만) ----

    private sealed record MessagesRequest
    {
        public string Model { get; init; } = "";

        /// <summary>반드시 보낸다 — Messages API는 상한을 필수로 받고, 비용 폭주도 여기서 막힌다.</summary>
        [property: JsonPropertyName("max_tokens")]
        public int MaxTokens { get; init; } = MeaningPrompt.MaxOutputTokens;

        public MessageIn[] Messages { get; init; } = [];
    }

    private sealed record MessageIn
    {
        public string Role { get; init; } = "user";
        public string Content { get; init; } = "";
    }

    private sealed record MessagesResponse(ContentBlock[]? Content);
    private sealed record ContentBlock(string? Type, string? Text);
}
