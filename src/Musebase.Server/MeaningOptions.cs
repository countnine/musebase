using System.Text.Json;
using Musebase.Core.Meaning;

namespace Musebase.Server;

/// <summary>
/// 곡 의미 기능의 서버 구성. 전부 환경변수에서 읽고, **키가 없으면 그냥 꺼진다** —
/// 가사 기능에는 어떤 영향도 주지 않는다.
/// </summary>
public sealed record MeaningOptions(
    string Engine,
    string Lang,
    string? GeminiApiKey,
    string? GeminiModel,
    string? OpenRouterApiKey,
    string? OpenRouterModel,
    string? GeniusToken,
    string? LastFmKey,
    string? LastFmSecret,
    string? MusixmatchKey,
    string? SpotifyClientId,
    string? SpotifyClientSecret,
    IReadOnlyList<string> Sources,
    int BackfillLimit,
    int BackfillDelayMs,
    bool AllowClientGeneration = true,
    // 주 엔진이 문단을 못 쓰면 이어 맡을 엔진(쉼표 구분). 비면 폴백 없음.
    string? Fallback = null,
    // Gemini 월 호출 상한(성공한 호출 수). 0이면 세기만 하고 막지 않는다.
    long GeminiMonthlyCap = 0,
    // 기기가 올린 새 곡의 의미를 서버가 곧바로 만든다(가사 번역과 같은 흐름).
    bool AutoGenerate = true,
    // 자동 생성 월 상한(곡 수) — 사람이 누르지 않는 경로라 따로 묶는다.
    int AutoMonthlyCap = 300,
    // Anthropic(Claude 직결) — OpenRouter와 별개로 키와 모델을 가진다.
    string? AnthropicApiKey = null,
    string? AnthropicModel = null)
{
    /// <summary>
    /// 소스 id. <b>기본값에 musixmatch는 없다</b> — 그 자료는 사람이 쓴 해설이 아니라
    /// 기계가 가사를 분석한 결과라(<see cref="MusixmatchMeaningSource"/> 참고) 켤지 말지를
    /// 운영자가 직접 정해야 한다.
    /// </summary>
    public static readonly string[] DefaultSources = ["genius", "lastfm", "wikipedia"];

    /// <summary>
    /// `MUSEBASE_MEANING_ENGINE`(gemini|openrouter|anthropic|none, 기본 none),
    /// `MUSEBASE_MEANING_LANG`(기본 ko), `MUSEBASE_GEMINI_API_KEY` / `MUSEBASE_GEMINI_MODEL`,
    /// `MUSEBASE_OPENROUTER_API_KEY` / `MUSEBASE_OPENROUTER_MODEL`,
    /// `MUSEBASE_ANTHROPIC_API_KEY` / `MUSEBASE_ANTHROPIC_MODEL`,
    /// `MUSEBASE_GENIUS_TOKEN`, `MUSEBASE_LASTFM_KEY`, `MUSEBASE_LASTFM_SECRET`,
    /// `MUSEBASE_MUSIXMATCH_KEY`,
    /// `MUSEBASE_SPOTIFY_CLIENT_ID` / `MUSEBASE_SPOTIFY_CLIENT_SECRET`(Spotify 라이브러리 동기화),
    /// `MUSEBASE_MEANING_SOURCES`(쉼표 구분, 기본 `genius,lastfm,wikipedia`),
    /// `MUSEBASE_MEANING_WIKIPEDIA`(0이면 끔 — 예전 변수, 아래 설명),
    /// `MUSEBASE_MEANING_BACKFILL_LIMIT`(기본 50),
    /// `MUSEBASE_MEANING_BACKFILL_DELAY_MS`(기본 0 — 아래 설명),
    /// `MUSEBASE_MEANING_ALLOW_CLIENT`(0이면 앱의 [의미 만들기] 버튼을 막는다 — 기본 켬),
    /// `MUSEBASE_MEANING_FALLBACK`(쉼표 구분 폴백 엔진, 예: `openrouter`),
    /// `MUSEBASE_GEMINI_MONTHLY_CAP`(Gemini 월 호출 상한, 기본 0 = 막지 않음),
    /// `MUSEBASE_MEANING_AUTO`(0이면 새 곡 자동 생성을 끈다 — 기본 켬),
    /// `MUSEBASE_MEANING_AUTO_MONTHLY_CAP`(자동 생성 월 상한 곡 수, 기본 300).
    ///
    /// `MUSEBASE_MEANING_WIKIPEDIA=0`은 소스 목록이 생기기 전부터 쓰던 변수라 계속 받아 준다 —
    /// 목록을 직접 지정하지 않은 경우에만 기본값에서 위키피디아를 뺀다(직접 지정이 항상 이긴다).
    ///
    /// 백필 간격이 기본 0인 이유: 유료 티어는 분당 한도가 넉넉해 일부러 느리게 돌 이유가 없고,
    /// 429가 나더라도 백필이 그 자리에서 멈추고 **아무것도 저장하지 않으므로** 망가지지 않는다.
    /// Gemini 무료 티어(15 RPM)처럼 빡빡한 한도에서 끝까지 한 번에 돌리고 싶으면 4500 정도를 준다.
    /// </summary>
    public static MeaningOptions FromEnvironment()
    {
        static string? Env(string name) =>
            Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

        var limit = int.TryParse(Env("MUSEBASE_MEANING_BACKFILL_LIMIT"), out var n)
            ? Math.Clamp(n, 1, 500) : 50;
        var delay = int.TryParse(Env("MUSEBASE_MEANING_BACKFILL_DELAY_MS"), out var d)
            ? Math.Clamp(d, 0, 60_000) : 0;

        var sources = ParseSources(Env("MUSEBASE_MEANING_SOURCES"), Env("MUSEBASE_MEANING_WIKIPEDIA"));

        return new MeaningOptions(
            Engine: Env("MUSEBASE_MEANING_ENGINE") ?? MeaningWriterRegistry.None,
            Lang: Env("MUSEBASE_MEANING_LANG") ?? "ko",
            GeminiApiKey: Env("MUSEBASE_GEMINI_API_KEY"),
            GeminiModel: Env("MUSEBASE_GEMINI_MODEL"),
            OpenRouterApiKey: Env("MUSEBASE_OPENROUTER_API_KEY"),
            OpenRouterModel: Env("MUSEBASE_OPENROUTER_MODEL"),
            GeniusToken: Env("MUSEBASE_GENIUS_TOKEN"),
            LastFmKey: Env("MUSEBASE_LASTFM_KEY"),
            LastFmSecret: Env("MUSEBASE_LASTFM_SECRET"),
            MusixmatchKey: Env("MUSEBASE_MUSIXMATCH_KEY"),
            SpotifyClientId: Env("MUSEBASE_SPOTIFY_CLIENT_ID"),
            SpotifyClientSecret: Env("MUSEBASE_SPOTIFY_CLIENT_SECRET"),
            Sources: sources,
            BackfillLimit: limit,
            BackfillDelayMs: delay,
            AllowClientGeneration: Env("MUSEBASE_MEANING_ALLOW_CLIENT") != "0",
            Fallback: Env("MUSEBASE_MEANING_FALLBACK"),
            GeminiMonthlyCap: long.TryParse(Env("MUSEBASE_GEMINI_MONTHLY_CAP"), out var gc) ? Math.Max(0, gc) : 0,
            AutoGenerate: Env("MUSEBASE_MEANING_AUTO") != "0",
            AutoMonthlyCap: int.TryParse(Env("MUSEBASE_MEANING_AUTO_MONTHLY_CAP"), out var ac) ? Math.Max(0, ac) : 300,
            AnthropicApiKey: Env("MUSEBASE_ANTHROPIC_API_KEY"),
            AnthropicModel: Env("MUSEBASE_ANTHROPIC_MODEL"));
    }

    /// <summary>설정 문자열 → 소스 id 목록. 알 수 없는 이름은 무시한다(오타로 서버가 죽지 않게).</summary>
    public static IReadOnlyList<string> ParseSources(string? configured, string? legacyWikipedia)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return configured!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.ToLowerInvariant())
                .Where(s => DefaultSources.Contains(s) || s == "musixmatch")
                .Distinct(StringComparer.Ordinal)
                .ToList();

        return legacyWikipedia == "0"
            ? DefaultSources.Where(s => s != "wikipedia").ToList()
            : DefaultSources.ToList();
    }

    /// <summary>Musixmatch 곡 페이지 주소를 찾아 주는 클라이언트(키가 없으면 꺼진 상태로 동작).</summary>
    public MusixmatchApi MusixmatchApi() => new(MusixmatchKey ?? "");

    /// <summary>
    /// Last.fm 계정 API(좋아요). 의미 수집과 같은 API 키를 쓰지만 쓰기에는 shared secret이 더 필요하다 —
    /// 키만 있으면 <b>읽기(좋아요 여부)까지만</b> 된다.
    /// </summary>
    public LastFmAccount LastFmAccount() => new(LastFmKey, LastFmSecret);

    /// <summary>
    /// Spotify 라이브러리 API. 둘 다 없으면 꺼진 상태로 만들어지고 연결 버튼도 뜨지 않는다.
    /// <b>Development Mode는 앱 소유자에게 Premium 구독을 요구한다</b>(2026-02 정책) — 구독이
    /// 끊기면 키가 그대로여도 호출이 막힌다.
    /// </summary>
    public SpotifyAccount SpotifyAccount() => new(SpotifyClientId, SpotifyClientSecret);

    /// <summary>
    /// 지금 실제로 불릴 모델 이름. 모델을 비워 두면 각 라이터의 기본값이 쓰이는데,
    /// 화면에 빈칸으로 보이면 "설정이 안 된 것"으로 읽혀 사람이 같은 값을 또 넣는다.
    /// </summary>
    public string EffectiveModel => Engine switch
    {
        "openrouter" => string.IsNullOrWhiteSpace(OpenRouterModel)
            ? OpenRouterMeaningWriter.DefaultModel : OpenRouterModel!.Trim(),
        "gemini" => string.IsNullOrWhiteSpace(GeminiModel)
            ? GeminiMeaningWriter.DefaultModel : GeminiModel!.Trim(),
        "anthropic" => string.IsNullOrWhiteSpace(AnthropicModel)
            ? AnthropicMeaningWriter.DefaultModel : AnthropicModel!.Trim(),
        _ => "",
    };

    /// <summary>고른 엔진에 쓸 API 키가 실제로 있는가 — 없으면 엔진을 골라도 꺼진 상태다.</summary>
    public bool HasEngineKey => Engine switch
    {
        "openrouter" => !string.IsNullOrWhiteSpace(OpenRouterApiKey),
        "gemini" => !string.IsNullOrWhiteSpace(GeminiApiKey),
        "anthropic" => !string.IsNullOrWhiteSpace(AnthropicApiKey),
        _ => false,
    };

    /// <summary>
    /// 실제로 시도할 엔진 id, 주 엔진 먼저. 주 엔진이 꺼져 있으면(none) 폴백도 없다 —
    /// "끔인데 만들어지는" 상태를 두지 않는다. 모르는 id는 버린다.
    /// </summary>
    public IReadOnlyList<string> ChainIds
    {
        get
        {
            var ids = new List<string>();
            if (MeaningWriterRegistry.Find(Engine) is not { } primary) return ids;
            ids.Add(primary.Id);
            foreach (var id in (Fallback ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (MeaningWriterRegistry.Find(id) is { } d && !ids.Contains(d.Id, StringComparer.OrdinalIgnoreCase))
                    ids.Add(d.Id);
            return ids;
        }
    }

    /// <summary>이 엔진의 월 호출 상한(0 = 막지 않음). 지금은 Gemini만 — "크레딧 안에서만"을 지키는 값이다.</summary>
    public long MonthlyCapOf(string engine) =>
        string.Equals(engine, "gemini", StringComparison.OrdinalIgnoreCase) ? GeminiMonthlyCap : 0;

    /// <summary>엔진별로 실제 불릴 모델(비우면 라이터 기본값).</summary>
    public string ModelOf(string engine) => (this with { Engine = engine }).EffectiveModel;

    /// <summary>이 엔진의 키가 있는가.</summary>
    public bool HasKeyFor(string engine) => (this with { Engine = engine }).HasEngineKey;

    public MeaningWriterOptions WriterOptions => new()
    {
        GeminiApiKey = GeminiApiKey,
        GeminiModel = GeminiModel,
        OpenRouterApiKey = OpenRouterApiKey,
        OpenRouterModel = OpenRouterModel,
        AnthropicApiKey = AnthropicApiKey,
        AnthropicModel = AnthropicModel,
    };

    /// <summary>
    /// 체인 라이터. 키가 있는 엔진만 넣고, 하나도 없으면 null(기능 꺼짐). 훅이 없고 엔진이
    /// 하나면 그 엔진을 그대로 돌려준다(예전과 같은 동작).
    /// </summary>
    public IMeaningWriter? BuildWriter(MeaningChainHooks? hooks = null)
    {
        var members = ChainIds
            .Select(id => MeaningWriterRegistry.Build(id, WriterOptions))
            .OfType<IMeaningWriter>()
            .ToList();
        if (members.Count == 0) return null;
        return hooks is null && members.Count == 1 ? members[0] : new CompositeMeaningWriter(members, hooks);
    }

    /// <summary>화면에 보여 줄 소스 이름.</summary>
    public static string SourceLabel(string id) => id switch
    {
        "genius" => "Genius",
        "lastfm" => "Last.fm",
        "wikipedia" => "Wikipedia",
        "musixmatch" => "Musixmatch (AI 분석)",
        _ => id,
    };

    /// <summary>
    /// **키가 있어 실제로 쓸 수 있는** 소스들 — 곡 상세의 체크박스 목록이 된다.
    /// 쓸 수 없는 소스를 체크박스로 보여 주면 눌러도 아무 일이 안 일어나 사람을 헷갈리게 한다.
    /// 두 번째 값은 "설정상 기본으로 켜져 있는가"다(체크 상태).
    /// </summary>
    public IReadOnlyList<(string Id, bool Default)> SelectableSources()
    {
        var all = new (string Id, bool Available)[]
        {
            ("genius", !string.IsNullOrWhiteSpace(GeniusToken)),
            ("lastfm", !string.IsNullOrWhiteSpace(LastFmKey)),
            ("wikipedia", true),
            ("musixmatch", !string.IsNullOrWhiteSpace(MusixmatchKey)),
        };
        return all.Where(s => s.Available)
                  .Select(s => (s.Id, Sources.Contains(s.Id, StringComparer.Ordinal)))
                  .ToList();
    }

    /// <summary>
    /// 고른 소스 중 **키까지 있는 것만** 골라 서비스를 만든다.
    /// 하나도 남지 않으면 소스가 비어 기능이 꺼진 상태가 된다.
    /// </summary>
    /// <param name="only">
    /// 이번 한 번만 쓸 소스 목록(곡 상세에서 체크박스로 고른 경우). 비우면 설정값을 쓴다.
    /// 설정에 없는 소스도 **키만 있으면** 여기서 켤 수 있다 — 한 곡으로 시험해 보라고 둔 문이다.
    /// </param>
    public SongMeaningService BuildService(IReadOnlyList<string>? only = null, MeaningChainHooks? hooks = null)
    {
        var sources = new List<ISongMeaningSource>();
        foreach (var id in only is { Count: > 0 } ? only : Sources)
        {
            switch (id)
            {
                case "genius" when !string.IsNullOrWhiteSpace(GeniusToken):
                    sources.Add(new GeniusSource(GeniusToken!)); break;
                case "lastfm" when !string.IsNullOrWhiteSpace(LastFmKey):
                    sources.Add(new LastFmSource(LastFmKey!)); break;
                case "wikipedia":
                    sources.Add(new WikipediaSource()); break;
                case "musixmatch" when !string.IsNullOrWhiteSpace(MusixmatchKey):
                    sources.Add(new MusixmatchMeaningSource(MusixmatchApi())); break;
            }
        }

        return new SongMeaningService(sources, BuildWriter(hooks));
    }
}

/// <summary>생성 결과를 저장 행으로 옮기고, 저장 행에서 출처 목록을 되꺼내는 변환.</summary>
public static class MeaningMapper
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static MeaningEntry ToEntry(string key, string title, string artist, string lang, SongMeaning result) =>
        new()
        {
            Key = key,
            Title = title,
            Artist = artist,
            Summary = result.Summary,
            Lang = lang,
            Sources = JsonSerializer.Serialize(result.Sources, Json),
            GeniusUrl = result.GeniusUrl,
            Engine = result.Engine,
            Model = result.Model,
            Status = result.Status,
            UpdatedAt = LyricsStore.UtcNow(),
        };

    /// <summary>저장된 원문 JSON에서 출처(이름·주소)만 뽑는다. 깨져 있으면 빈 목록.</summary>
    public static IReadOnlyList<MeaningAttribution> Attribution(string? sourcesJson)
    {
        if (string.IsNullOrWhiteSpace(sourcesJson)) return [];
        try
        {
            var sources = JsonSerializer.Deserialize<MeaningSource[]>(sourcesJson!, Json);
            return sources is null
                ? []
                : sources.Select(s => new MeaningAttribution(s.Name, s.Url)).ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
