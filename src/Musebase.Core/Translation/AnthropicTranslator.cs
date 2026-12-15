using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Musebase.Core.Search;

namespace Musebase.Core.Translation;

/// <summary>
/// Anthropic Messages API(<c>api.anthropic.com</c>)로 가사를 번역한다 — Claude 모델을 직접 쓴다.
///
/// OpenRouter를 거치지 않는 이유: 같은 Claude 모델을 플랫폼 수수료 없이, Anthropic 계정 키 하나로
/// 부르기 위해서다. 바꾸는 것은 <c>model</c> 문자열뿐이다(예: <c>claude-haiku-5-5</c>).
///
/// 줄 수 계약·묶음 방식·실패 처리는 <see cref="OpenRouterTranslator"/>와 같다 — LLM은 줄을 합치거나
/// 빼먹을 수 있어, 받은 줄 수가 다르면 그 묶음을 통째로 버린다.
/// </summary>
public sealed class AnthropicTranslator : ITranslator
{
    private static readonly string Endpoint = ProviderEndpoints.AnthropicMessages;
    private const string ApiVersion = "2023-06-01";

    /// <summary>모델을 안 고르면 이것 — 빠르고 싸다(가사 한 묶음 번역에 충분하다).</summary>
    public const string DefaultModel = "claude-haiku-5-5";

    /// <summary>줄 수 정확도를 위해 OpenRouter 번역기와 같은 묶음 크기를 쓴다.</summary>
    public const int DefaultMaxLinesPerRequest = OpenRouterTranslator.DefaultMaxLinesPerRequest;

    /// <summary>한 번에 보낼 누적 글자 수 — 긴 줄이 섞여도 요청이 비대해지지 않게.</summary>
    public const int DefaultMaxCharsPerRequest = OpenRouterTranslator.DefaultMaxCharsPerRequest;

    /// <summary>출력 토큰 상한의 천장.</summary>
    public const int DefaultMaxOutputTokens = 8000;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _http;
    private readonly string _apiKey;
    private readonly TimeSpan _timeout;
    private readonly int _maxOutputTokens;
    private readonly int _maxLines;
    private readonly int _maxChars;

    public AnthropicTranslator(
        string apiKey, string? model = null, HttpClient? http = null, int timeoutMs = 60_000,
        int? maxOutputTokens = null)
    {
        _apiKey = (apiKey ?? "").Trim();
        Model = string.IsNullOrWhiteSpace(model) ? DefaultModel : model!.Trim();
        _http = http ?? LyricsHttp.Client;
        _timeout = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 1000, 180_000));
        _maxOutputTokens = Math.Clamp(maxOutputTokens ?? DefaultMaxOutputTokens, 512, 64_000);

        _maxChars = Math.Clamp((_maxOutputTokens - 256) / 2, 200, DefaultMaxCharsPerRequest);
        _maxLines = DefaultMaxLinesPerRequest;
    }

    public string Model { get; }

    public async Task<IReadOnlyList<string?>> TranslateAsync(
        IReadOnlyList<string> texts, string targetLang, CancellationToken ct = default)
    {
        var results = new string?[texts.Count];
        if (_apiKey.Length == 0 || texts.Count == 0) return results;

        var language = OpenRouterTranslator.LanguageName(targetLang);

        for (var offset = 0; offset < texts.Count;)
        {
            var count = ChunkSize(texts, offset);
            var chunk = texts.Skip(offset).Take(count).ToList();

            var translated = await TranslateChunkAsync(chunk, language, ct).ConfigureAwait(false);
            if (translated is not null)
                for (var i = 0; i < count; i++) results[offset + i] = translated[i];

            offset += count;
        }

        return results;
    }

    /// <summary>한 묶음. 줄 수가 어긋나거나 실패하면 <c>null</c> — 호출자는 그 묶음을 비워 둔다.</summary>
    private async Task<IReadOnlyList<string?>?> TranslateChunkAsync(
        IReadOnlyList<string> lines, string language, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_timeout);

            var payload = new MessagesRequest
            {
                Model = Model,
                MaxTokens = Math.Clamp((lines.Sum(l => l.Length) * 2) + 256, 256, _maxOutputTokens),
                Messages = [new MessageIn { Role = "user", Content = Prompt(lines, language) }],
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
            {
                Content = JsonContent.Create(payload, options: Json),
            };
            request.Headers.Add("x-api-key", _apiKey);
            request.Headers.Add("anthropic-version", ApiVersion);

            using var response = await _http.SendAsync(request, cts.Token).ConfigureAwait(false);
            // 상태 코드와 공급자의 이유를 함께 올린다 — 폴백은 429·401을 구분하고, 화면은 이유를 보여 준다.
            if (!response.IsSuccessStatusCode)
                throw await ProviderHttpException.FromResponseAsync(response, cts.Token).ConfigureAwait(false);

            var body = await response.Content.ReadFromJsonAsync<MessagesResponse>(Json, cts.Token).ConfigureAwait(false);
            var text = body?.Content?.FirstOrDefault(b => b.Type == "text")?.Text;
            // 줄 수 불일치·JSON 파싱 실패는 그 묶음의 내용 문제다 — null로 두어 폴백이 그 줄만 넘기게 한다.
            return text is null ? null : OpenRouterTranslator.ParseLines(text, lines.Count);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Anthropic 응답이 {_timeout.TotalSeconds:0}초 안에 오지 않았습니다.");
        }
    }

    private static string Prompt(IReadOnlyList<string> lines, string language)
    {
        var sb = new StringBuilder();
        sb.Append("Translate each line of these song lyrics into ").Append(language).Append(".\n\n")
          .Append("Rules:\n")
          .Append("- Return ONLY a JSON array of strings. No prose, no code fences, no keys.\n")
          .Append("- The array MUST have exactly ").Append(lines.Count).Append(" items, in the same order.\n")
          .Append("- Translate each line on its own. Do NOT merge, split, reorder or drop lines.\n")
          .Append("- Use an empty string for a line that is empty or has nothing to translate.\n")
          .Append("- Keep it natural and singable; do not explain or annotate.\n\n")
          .Append("Lines:\n");

        sb.Append(JsonSerializer.Serialize(lines));
        return sb.ToString();
    }

    private int ChunkSize(IReadOnlyList<string> texts, int offset)
    {
        var count = 0;
        var chars = 0;
        while (offset + count < texts.Count && count < _maxLines)
        {
            var length = texts[offset + count].Length;
            if (count > 0 && chars + length > _maxChars) break;
            chars += length;
            count++;
        }
        return Math.Max(1, count);
    }

    // ---- 요청/응답 모델(Messages API, 필요한 필드만) ----

    private sealed record MessagesRequest
    {
        public string Model { get; init; } = "";

        /// <summary>Messages API는 출력 상한을 필수로 받는다 — 안 보내면 요청이 거절된다.</summary>
        [property: JsonPropertyName("max_tokens")]
        public int MaxTokens { get; init; } = 2000;

        /// <summary>
        /// <c>temperature</c>는 보내지 않는다 — <c>claude-haiku-5-5</c>는 이 파라미터를 거절한다(400,
        /// "temperature is deprecated for this model"). 기본값으로도 줄 일치 검사는 그대로 막아 준다.
        /// </summary>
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
