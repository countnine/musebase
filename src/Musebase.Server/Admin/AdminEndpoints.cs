using System.Diagnostics;
using Musebase.Core.Translation;

namespace Musebase.Server;

/// <summary>관리자 페이지 설정(환경변수에서 읽는다).</summary>
public sealed record AdminOptions(
    string Token,
    TimeZoneInfo TimeZone,
    IReadOnlyDictionary<string, string> DeviceLabels,
    bool LogLookups,
    int RetentionDays,
    int YieldWindowSeconds,
    string User = "admin",
    string? Password = null)
{
    /// <summary>비밀번호를 정해 뒀는가 — 로그인 화면이 어떤 칸을 보여 줄지 가른다.</summary>
    public bool HasPassword => !string.IsNullOrWhiteSpace(Password);

    /// <summary>
    /// `MUSEBASE_ADMIN_TOKEN`(없으면 `MUSEBASE_TOKEN`), `MUSEBASE_TZ`(기본 Asia/Seoul),
    /// `MUSEBASE_DEVICES`, `MUSEBASE_LOG_LOOKUPS`, `MUSEBASE_LOOKUP_RETENTION_DAYS`,
    /// `MUSEBASE_YIELD_WINDOW_SECONDS`(0이면 번역 양보 힌트를 주지 않는다),
    /// `MUSEBASE_ADMIN_USER`(기본 admin), `MUSEBASE_ADMIN_PASSWORD`(해시 또는 평문).
    ///
    /// 비밀번호를 정해도 <b>토큰 로그인은 계속 살려 둔다</b> — 비밀번호를 잊거나 해시를 잘못 넣으면
    /// 들어갈 길이 없어지기 때문이다. 토큰은 어차피 앱이 API에 쓰는 값이라 새 비밀이 늘지도 않는다.
    /// </summary>
    public static AdminOptions FromEnvironment(string apiToken)
    {
        var tzId = Environment.GetEnvironmentVariable("MUSEBASE_TZ");
        TimeZoneInfo tz;
        try { tz = TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(tzId) ? "Asia/Seoul" : tzId!); }
        catch (Exception) { tz = TimeZoneInfo.Utc; } // tzdata가 없는 환경 — UTC로 표시

        var retention = int.TryParse(Environment.GetEnvironmentVariable("MUSEBASE_LOOKUP_RETENTION_DAYS"), out var d)
            ? Math.Clamp(d, 1, 3650) : 90;

        var yieldWindow = int.TryParse(Environment.GetEnvironmentVariable("MUSEBASE_YIELD_WINDOW_SECONDS"), out var y)
            ? Math.Clamp(y, 0, 600) : 30;

        return new AdminOptions(
            Token: Environment.GetEnvironmentVariable("MUSEBASE_ADMIN_TOKEN") is { Length: > 0 } t ? t : apiToken,
            TimeZone: tz,
            DeviceLabels: DeviceLabel.ParseLabels(Environment.GetEnvironmentVariable("MUSEBASE_DEVICES")),
            LogLookups: Environment.GetEnvironmentVariable("MUSEBASE_LOG_LOOKUPS") != "0",
            RetentionDays: retention,
            YieldWindowSeconds: yieldWindow,
            User: Environment.GetEnvironmentVariable("MUSEBASE_ADMIN_USER") is { Length: > 0 } u ? u : "admin",
            Password: Environment.GetEnvironmentVariable("MUSEBASE_ADMIN_PASSWORD"));
    }
}

/// <summary>
/// 관리자 화면의 유일한 I/O 계층 — 라우팅·쿠키·DB 조회를 여기서만 한다.
/// HTML 생성은 <see cref="AdminPages"/>(순수 함수)가 맡는다.
/// `/musebase/*`은 사람용 UI라 `/musebase/v1` 계약(`contracts/lyrics-api.md`) 밖이며 예고 없이 바뀔 수 있다.
/// </summary>
public static class AdminEndpoints
{
    private const string CookieName = "musebase_admin";

    /// <summary>Last.fm 승인 플로우의 1회용 논스. 관리자 쿠키와 달리 <b>SameSite=Lax</b>여야 한다.</summary>
    private const string StateCookie = "musebase_lastfm_state";

    /// <summary>Spotify 승인 플로우의 1회용 논스(그쪽은 <c>state</c> 값까지 되돌려 준다).</summary>
    private const string SpotifyStateCookie = "musebase_spotify_state";

    private static readonly TimeSpan CookieLifetime = TimeSpan.FromDays(30);

    /// <summary>303 See Other — 이 프레임워크에 기본 헬퍼가 없어 직접 만든다.</summary>
    private sealed class SeeOtherResult(string location) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.Response.Headers.Location = location;
            return Task.CompletedTask;
        }
    }

    /// <summary>`/musebase/list`가 한 번에 보여 주는 최대 행 수 — 넘으면 화면에 그렇게 밝힌다.</summary>
    private const int FullRows = 200;

    public static void MapAdmin(
        this WebApplication app, LyricsStore store, AdminOptions options,
        MeaningSettings meaningSettings, MeaningGenerator generator, SongExtrasService extras,
        BulkJobRunner jobs, TranslationSettings translationSettings, TranslationGenerator translation,
        AutoTranslator autoTranslator, AutoMeaning autoMeaning)
    {
        // 번역 엔진 키 확인 결과(메모리). 재시작하면 "확인 안 함"으로 돌아간다 — 키 상태는 바깥 사정으로
        // 언제든 바뀌므로 오래 묵은 ✓를 남기는 편이 오히려 해롭다.
        var engineChecks = new EngineCheckBook();
        var meaningChecks = new MeaningCheckBook();

        // 단가표는 부팅 때 한 번 읽는다(값이 바뀌면 재시작 — 코드 배포보다는 싸다).
        var prices = TranslationPricing.FromEnvironment();

        // 구성은 화면에서 바뀔 수 있으므로 값을 붙잡지 않고 쓸 때마다 읽는다.
        MeaningOptions MeaningOptionsNow() => meaningSettings.Current;
        Musebase.Core.Meaning.SongMeaningService MeaningsNow() => meaningSettings.Service;
        TranslationOptions TranslationNow() => translationSettings.Current;

        // 스크립트는 딱 하나(제출 스피너)뿐이라 'unsafe-inline' 대신 **그 해시만** 허용한다 —
        // 다른 스크립트는 여전히 한 줄도 실행되지 않는다(AdminHtml.BusyScript 참고).
        // connect-src가 필요한 이유: 그 스크립트가 폼을 fetch로 보낸다. 기본값 'none'이면
        // 조용히 막혀 버튼만 잠긴 채 아무 일도 일어나지 않는다. 대상은 같은 출처뿐이다.
        // img-src를 열지 않으면 default-src 'none' 때문에 커버가 **조용히** 안 뜬다(콘솔에만 남는다).
        // 호스트는 CoverArt가 실제로 부르는 두 곳으로 한정한다 — 새 자료원을 더하면 여기도 같이 는다.
        var Csp = "default-src 'none'; style-src 'unsafe-inline'; form-action 'self'; "
                + "connect-src 'self'; "
                + "img-src 'self' https://*.mzstatic.com https://*.dzcdn.net; "
                + $"script-src {AdminHtml.ScriptCsp}";

        IResult Html(string html) =>
            Results.Text(html, "text/html; charset=utf-8");

        // POST 뒤에는 303이 맞다 — 302는 "다음 요청의 메서드"를 규정하지 않아 브라우저마다 다르다.
        // 303은 반드시 GET으로 가라는 뜻이라 새로고침이 POST를 되풀이하지 않는다.
        static IResult SeeOther(string location) => new SeeOtherResult(location);

        var lastfm = MeaningOptionsNow().LastFmAccount();
        var spotify = MeaningOptionsNow().SpotifyAccount();

        string? Cookie(HttpRequest req) => req.Cookies.TryGetValue(CookieName, out var v) ? v : null;

        bool LoggedIn(HttpRequest req) =>
            AdminAuth.Verify(Cookie(req), options.Token, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        void SetCookie(HttpResponse res)
        {
            var expires = DateTimeOffset.UtcNow.Add(CookieLifetime);
            res.Cookies.Append(CookieName, AdminAuth.Sign(options.Token, expires.ToUnixTimeSeconds()),
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = true,          // tailscale serve가 HTTPS 종단이다
                    SameSite = SameSiteMode.Strict,
                    Path = Routes.Base,
                    Expires = expires,
                });
        }

        app.Use(async (context, next) =>
        {
            // 관리 화면만 — 같은 접두사 아래 있는 `/musebase/v1`(앱 API)은 제외한다.
            // API에 `no-store`를 달면 의미가 없고, CSP는 HTML이 아닌 응답에 붙일 이유가 없다.
            if (context.Request.Path.StartsWithSegments(Routes.Base)
                && !context.Request.Path.StartsWithSegments(Routes.Api))
            {
                context.Response.Headers["Content-Security-Policy"] = Csp;

                // **뒤로 가기로 낡은 화면이 되살아나면 안 된다.** 캐시 지시가 없으면 브라우저가
                // 뒤로 가기를 캐시에서 그리는데, 방금 만든 의미나 방금 고친 가사가 사라진 것처럼
                // 보인다 — 사람은 작업이 실패한 줄 알고 다시 누른다. 관리자 화면은 전부 지금
                // 상태를 봐야 하는 화면이므로 저장하지 않는다.
                context.Response.Headers.CacheControl = "no-store";
            }
            await next();
        });

        // ---- 로그인 ----

        app.MapGet(Routes.Base + "/logout", (HttpResponse res) =>
        {
            res.Cookies.Delete(CookieName, new CookieOptions { Path = Routes.Base });
            return Html(AdminPages.Login("로그아웃했습니다.", options.HasPassword));
        });

        app.MapPost(Routes.Base + "/login", async (HttpRequest req, HttpResponse res) =>
        {
            var form = await req.ReadFormAsync();

            var token = form["token"].ToString();
            var user = form["user"].ToString();
            var password = form["password"].ToString();

            var ok = token.Length > 0
                ? TokenMatches(token, options.Token)
                : string.Equals(user.Trim(), options.User, StringComparison.Ordinal)
                  && AdminPassword.Verify(password, options.Password);

            if (!ok)
            {
                // 온라인 추측을 느리게 만든다. 테일넷 안이라 위험은 낮지만 값이 싸다.
                await Task.Delay(700);
                return Html(AdminPages.Login(
                    token.Length > 0 ? "토큰이 맞지 않습니다." : "아이디 또는 비밀번호가 맞지 않습니다.",
                    options.HasPassword));
            }

            SetCookie(res);
            return SeeOther(Routes.Base);
        });

        // ---- 대시보드 ----

        app.MapGet(Routes.Base, (HttpRequest req, HttpResponse res, string? token, string? notice) =>
        {
            // ?token=…로 들어오면 쿠키를 굽고 주소창을 정리한다(토큰이 히스토리·로그에 남지 않도록).
            if (!string.IsNullOrEmpty(token))
            {
                if (!TokenMatches(token!, options.Token)) return Html(AdminPages.Login("토큰이 맞지 않습니다.", options.HasPassword));
                SetCookie(res);
                return SeeOther(Routes.Base);
            }
            // 로그인 화면이어도 notice는 보여 준다 — 외부 승인에서 돌아오는 길에 세션이 실리지
            // 않으면 여기로 떨어지는데, 예전에는 그때 "왜 실패했는지"가 통째로 버려졌다.
            if (!LoggedIn(req)) return Html(AdminPages.Login(notice, options.HasPassword));

            var now = DateTimeOffset.UtcNow;
            return Html(AdminPages.Dashboard(
                BuildDashboard(req, now, AdminPages.DashboardRows), now, options.TimeZone, notice));
        });

        // 대시보드의 한 섹션을 전부 보여 준다. 섹션마다 라우트를 파지 않고 ?view= 하나로 받는다.
        app.MapGet(Routes.Base + "/list", (HttpRequest req, string? view) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            if (view is null || !AdminPages.ListViews.TryGetValue(view, out var heading))
                return SeeOther(Routes.Base);

            var now = DateTimeOffset.UtcNow;
            var model = BuildDashboard(req, now, FullRows);
            var table = AdminPages.ListTable(view, model, options.TimeZone);
            var count = view switch
            {
                "lookups" => model.Recent.Count,
                "misses" => model.TopMisses.Count,
                "untranslated" => model.WithoutTranslation.Count,
                "duplicates" => model.DuplicateCandidates.Count,
                "ads" => model.AdTitles?.Count ?? 0,
                "instrumentals" => model.Instrumentals?.Count ?? 0,
                _ => model.CleanedMatches.Count,
            };
            var note = count < FullRows ? null : $"최대 {FullRows}건까지 보여 줍니다";
            return Html(AdminPages.ListPage(heading, table, count, note));
        });

        // ---- 검색·열람 ----

        app.MapGet(Routes.Base + "/search", (HttpRequest req, string? q, string? meaning, int? page) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var filter = string.IsNullOrWhiteSpace(meaning) ? null : meaning;

            // 건수는 필터를 빼고 한 번에 센다 — 칩마다 숫자를 붙이고 페이징의 마지막 쪽을 정한다.
            var counts = store.SearchCounts(q);
            var total = counts.For(filter);
            var pages = Math.Max(1, (total + AdminPages.PageSize - 1) / AdminPages.PageSize);
            var current = Math.Clamp(page ?? 1, 1, pages);

            var rows = store.Search(
                q, limit: AdminPages.PageSize, offset: (current - 1) * AdminPages.PageSize, meaning: filter);

            return Html(AdminPages.SearchPage(q, rows, options.TimeZone, filter, counts, current, total));
        });

        app.MapGet(Routes.Base + "/song", async (HttpRequest req, string? key, string? lang, string? tags, string? notice) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            if (string.IsNullOrWhiteSpace(key)) return SeeOther(Routes.Base + "/search");

            var entry = store.GetByKey(key!);
            if (entry is null) return Html(AdminPages.SearchPage(key, Array.Empty<SongRow>(), options.TimeZone));

            var langs = AdminLrc.TranslationTags(entry.Lrc);
            var selected = string.IsNullOrWhiteSpace(lang) ? langs.FirstOrDefault() : lang;
            var showTags = tags != "0";

            var links = await extras.ResolveAsync(entry);
            var love = await extras.LoveAsync(entry);
            var spotifyState = await extras.SpotifyAsync(entry);

            return Html(AdminPages.SongPage(
                entry, AdminLrc.ToDisplayLines(entry.Lrc, selected), langs, selected, showTags,
                AdminAuth.Csrf(options.Token, Cookie(req) ?? ""), options.TimeZone, notice,
                store.GetMeaningByKey(entry.Key ?? ""), MeaningsNow().IsEnabled,
                MeaningOptionsNow().SelectableSources()
                    .Select(s => (s.Id, MeaningOptions.SourceLabel(s.Id), s.Default))
                    .ToList(),
                links, love, spotifyState));
        });

        app.MapGet(Routes.Base + "/raw", (HttpRequest req, string? key) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var entry = string.IsNullOrWhiteSpace(key) ? null : store.GetByKey(key!);
            return entry is null ? Results.NotFound() : Results.Text(entry.Lrc, "text/plain; charset=utf-8");
        });

        // ---- 편집·삭제 ----

        app.MapPost(Routes.Base + "/song/edit", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            var lrc = form["lrc"].ToString();
            var existing = store.GetByKey(key);
            if (existing is null || string.IsNullOrWhiteSpace(lrc)) return SeeOther(Routes.Base + "/search");

            // origin=user로 저장 → 병합 정책이 각 기기의 자동 검색 결과로부터 이 편집본을 보호한다.
            store.Upsert(existing with { Lrc = lrc, Origin = LyricsEntry.OriginUser, Service = "사용자 편집" },
                updatedBy: "admin", out _);
            return SeeOther($"{Routes.Base}/song?key={Uri.EscapeDataString(key)}&notice={Uri.EscapeDataString("저장했습니다.")}");
        });

        app.MapPost(Routes.Base + "/song/delete", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            if (!string.IsNullOrWhiteSpace(key)) store.Delete(key);
            return SeeOther(Routes.Base + "/search");
        });

        // ---- 광고 차단 ----
        // 자동 판정(AdSignals)은 재생 메타데이터에 기대는데, Spotify가 광고 플래그를 안 주는
        // 경로에서는 "광고 없이 음악을 감상하세요." 같은 행이 가사로 올라온다. 사람이 표시하면
        // 그 제목은 이후 조회·등록에서 막힌다.

        app.MapPost(Routes.Base + "/song/ad", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            var entry = string.IsNullOrWhiteSpace(key) ? null : store.GetByKey(key);
            if (entry is null) return SeeOther(Routes.Base + "/search");

            store.AddAdTitle(entry.Title, entry.Artist);
            var notice = $"\"{entry.Title}\"을(를) 광고로 표시했습니다 — 가사를 지웠고 앞으로 등록되지 않습니다.";
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(notice)}");
        });

        app.MapPost(Routes.Base + "/ads/remove", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var titleKey = form["titleKey"].ToString();
            if (!string.IsNullOrWhiteSpace(titleKey)) store.RemoveAdTitle(titleKey);
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("광고 표시를 해제했습니다.")}");
        });

        // ---- 연주곡 ----
        // 제목에 연주곡 표기가 없어 앱의 추정이 놓친 곡에 가사가 붙었을 때, 사람이 표시하면 그 곡은
        // 이후 어느 기기도 가사를 찾지 않는다(앱에서도 같은 일을 할 수 있다 — POST /v1/instrumental).

        app.MapPost(Routes.Base + "/song/instrumental", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            var entry = string.IsNullOrWhiteSpace(key) ? null : store.GetByKey(key);
            if (entry is null) return SeeOther(Routes.Base + "/search");

            store.AddInstrumental(entry.Title, entry.Artist, "관리 화면");
            var notice = $"\"{entry.Title}\"을(를) 연주곡으로 표시했습니다 — 가사를 지웠고 앞으로 찾지 않습니다.";
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(notice)}");
        });

        app.MapPost(Routes.Base + "/instrumentals/remove", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            if (!string.IsNullOrWhiteSpace(key)) store.RemoveInstrumental(key);
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("연주곡 표시를 해제했습니다 — 다음 재생 때 다시 가사를 찾습니다.")}");
        });

        // ---- 커버 이미지 ----

        app.MapPost(Routes.Base + "/song/cover", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            var entry = string.IsNullOrWhiteSpace(key) ? null : store.GetByKey(key);
            if (entry is null) return SeeOther(Routes.Base + "/search");

            store.ForgetCover(entry.Key ?? key);
            var found = await extras.RefindCoverAsync(entry);
            var notice = found is null ? "커버를 찾지 못했습니다." : $"커버를 찾았습니다({found.Source}).";
            return SeeOther($"{Routes.Base}/song?key={Uri.EscapeDataString(key)}&notice={Uri.EscapeDataString(notice)}");
        });

        // ---- Last.fm 계정 연결 ----
        // 승인은 last.fm에서 일어나고 브라우저가 여기로 돌아온다. **관리자 쿠키는 SameSite=Strict라
        // 그 크로스사이트 이동에는 실리지 않는다** — 그대로 두면 콜백이 로그인 화면으로 떨어지고
        // 1회용 토큰이 날아간다. 그래서 콜백의 신원 증명은 아래 state 논스 쿠키(SameSite=Lax)로 한다.
        // 논스는 로그인한 관리자가 /connect를 눌렀을 때만 구워지므로 그 사람이 시작한 플로우임을 증명한다.

        app.MapGet(Routes.Base + "/lastfm/connect", (HttpRequest req, HttpResponse res) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            if (!lastfm.CanConnect)
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("MUSEBASE_LASTFM_KEY와 MUSEBASE_LASTFM_SECRET이 필요합니다.")}");

            var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            res.Cookies.Append(StateCookie, nonce, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,   // Strict면 last.fm에서 돌아올 때 실리지 않는다
                Path = Routes.Base + "/lastfm",
                Expires = DateTimeOffset.UtcNow.AddMinutes(10),
            });

            // 콜백은 지금 요청의 출처로 만든다 — API 계정에 콜백을 미리 등록하지 않아도 된다.
            var origin = CallbackOrigin(
                req.Scheme, req.Host.Host, req.Host.ToString(), req.Headers["X-Forwarded-Proto"].ToString());
            return SeeOther(lastfm.AuthorizeUrl($"{origin}{Routes.Base}/lastfm/callback"));
        });

        app.MapGet(Routes.Base + "/lastfm/callback", async (HttpRequest req, HttpResponse res, string? token) =>
        {
            var nonce = req.Cookies.TryGetValue(StateCookie, out var v) ? v : null;
            res.Cookies.Delete(StateCookie, new CookieOptions { Path = Routes.Base + "/lastfm" });

            if (string.IsNullOrEmpty(nonce))
                return Html(AdminPages.ExternalResult("연결 요청이 만료됐습니다 — 다시 눌러 주세요.", ok: false));

            // Spotify 콜백과 같은 이유로 세션을 다시 구워 준다 — 논스가 있다는 것이 곧
            // 로그인한 관리자가 시작한 흐름이라는 증거다(관리자 쿠키는 Strict라 여기 실리지 않는다).
            SetCookie(res);

            if (string.IsNullOrWhiteSpace(token))
                return Html(AdminPages.ExternalResult("Last.fm이 승인을 거절했습니다.", ok: false));

            var session = await lastfm.ExchangeTokenAsync(token!);
            if (session is null)
                return Html(AdminPages.ExternalResult("세션 키를 받지 못했습니다(토큰은 1회용입니다 — 다시 시도하세요).", ok: false));

            store.SetSetting(LastFmAccount.SessionSetting, session.Value.Session);
            store.SetSetting(LastFmAccount.UserSetting, session.Value.User);
            return Html(AdminPages.ExternalResult($"Last.fm에 연결했습니다: {session.Value.User}", ok: true));
        });

        // 좋아요 목록을 통째로 받아 DB에 적어 둔다. 목록 화면의 즐겨찾기 칩이 이 값을 본다 —
        // 곡마다 Last.fm에 물으면 한 화면에 수백 번을 부르게 된다.
        // 자동으로 돌리지 않는다(의미 일괄 생성과 같은 정책) — 사람이 누를 때만 바깥을 부른다.
        app.MapPost(Routes.Base + "/lastfm/sync", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var user = store.GetSetting(LastFmAccount.UserSetting);
            if (string.IsNullOrWhiteSpace(user))
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("Last.fm 계정이 연결돼 있지 않습니다.")}");

            var loved = await lastfm.GetLovedTracksAsync(user!);

            // 부분만 받아 저장하면 못 받은 곡이 "좋아요 해제"로 보인다 — 실패하면 손대지 않는다.
            if (loved is null)
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("Last.fm 좋아요 목록을 받지 못했습니다 — 아무것도 바꾸지 않았습니다.")}");

            var (matched, total) = store.SyncLoved(loved);
            var notice = $"Last.fm 좋아요 {total}곡 중 {matched}곡을 서버 곡과 맞췄습니다"
                + (matched < total ? " (나머지는 아직 서버에 없는 곡입니다)." : ".");
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(notice)}");
        });

        app.MapPost(Routes.Base + "/lastfm/disconnect", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            store.DeleteSetting(LastFmAccount.SessionSetting);
            store.DeleteSetting(LastFmAccount.UserSetting);
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("Last.fm 연결을 해제했습니다.")}");
        });

        // ---- Spotify 계정 연결 ----
        // Last.fm과 다른 점이 둘 있다.
        // ① 콜백 주소를 **앱 대시보드에 미리 등록**해야 한다(요청할 때 넘길 수 없다).
        // ② state를 우리가 만들어 보내고 돌아온 값과 맞춰 봐야 한다(CSRF 방지) — 논스 쿠키에 담는다.

        app.MapGet(Routes.Base + "/spotify/connect", (HttpRequest req, HttpResponse res) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            if (!spotify.CanConnect)
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("MUSEBASE_SPOTIFY_CLIENT_ID와 MUSEBASE_SPOTIFY_CLIENT_SECRET이 필요합니다.")}");

            var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
            res.Cookies.Append(SpotifyStateCookie, nonce, new CookieOptions
            {
                HttpOnly = true,
                Secure = true,
                SameSite = SameSiteMode.Lax,   // Strict면 Spotify에서 돌아올 때 실리지 않는다
                Path = Routes.Base + "/spotify",
                Expires = DateTimeOffset.UtcNow.AddMinutes(10),
            });

            return SeeOther(spotify.AuthorizeUrl(SpotifyCallback(req), nonce));
        });

        app.MapGet(Routes.Base + "/spotify/callback",
            async (HttpRequest req, HttpResponse res, string? code, string? state, string? error) =>
        {
            var nonce = req.Cookies.TryGetValue(SpotifyStateCookie, out var v) ? v : null;
            res.Cookies.Delete(SpotifyStateCookie, new CookieOptions { Path = Routes.Base + "/spotify" });

            if (string.IsNullOrEmpty(nonce) || !string.Equals(nonce, state, StringComparison.Ordinal))
            {
                app.Logger.LogWarning("Spotify 연결 실패: state 논스가 없거나 맞지 않습니다(쿠키 {Has})",
                    nonce is null ? "없음" : "있음");
                return Html(AdminPages.ExternalResult("연결 요청이 만료됐거나 맞지 않습니다 — 다시 눌러 주세요.", ok: false));
            }

            // 논스가 맞았다 = **로그인한 관리자가 시작한 흐름**이다(논스는 로그인 뒤에만 발급된다).
            // 여기서 세션 쿠키를 다시 구워 준다 — 관리자 쿠키는 SameSite=Strict라 Spotify에서
            // 돌아오는 이동에 실리지 않아, 이대로 두면 연결에 성공해도 로그인 화면이 뜬다.
            SetCookie(res);

            if (!string.IsNullOrWhiteSpace(error) || string.IsNullOrWhiteSpace(code))
            {
                app.Logger.LogWarning("Spotify 연결 실패: 승인 거절 {Error}", error ?? "(코드 없음)");
                return Html(AdminPages.ExternalResult(
                    $"Spotify가 승인을 거절했습니다({error ?? "코드 없음"}).", ok: false));
            }

            string? why = null;
            var session = await spotify.ExchangeCodeAsync(code!, SpotifyCallback(req), w => why = w);
            if (session is null)
            {
                app.Logger.LogWarning("Spotify 연결 실패: {Why}", why ?? "사유 없음");
                return Html(AdminPages.ExternalResult(
                    $"Spotify 토큰을 받지 못했습니다 — {why ?? "사유 없음"}", ok: false));
            }

            store.SetSetting(SpotifyAccount.RefreshSetting, session.Value.Refresh);
            store.SetSetting(SpotifyAccount.UserSetting, session.Value.User);
            app.Logger.LogInformation("Spotify 연결: {User}", session.Value.User);

            // 이름만 못 읽은 경우도 연결은 성공이다 — 그 사실을 숨기지 않는다.
            var suffix = why is null ? "" : $" ⚠ {why}";
            return Html(AdminPages.ExternalResult(
                $"Spotify에 연결했습니다: {session.Value.User}{suffix}", ok: true));
        });

        // Last.fm 동기화와 같은 규칙 — 사람이 누를 때만, 실패하면 아무것도 바꾸지 않는다.
        app.MapPost(Routes.Base + "/spotify/sync", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var refresh = store.GetSetting(SpotifyAccount.RefreshSetting);
            if (string.IsNullOrWhiteSpace(refresh))
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("Spotify 계정이 연결돼 있지 않습니다.")}");

            // 실패 이유(상태 코드)는 반드시 남긴다 — /me/tracks의 limit=50은 아직 실측 전이고,
            // 2026-02에 /search의 상한이 50→10으로 내려간 전례가 있다.
            string? failure = null;
            var saved = await spotify.GetSavedTracksAsync(refresh!, onFailure: why => failure = why);

            if (saved is null)
            {
                app.Logger.LogWarning("Spotify 라이브러리 동기화 실패: {Why}", failure ?? "사유 없음");
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(
                    $"Spotify 좋아요 목록을 받지 못했습니다({failure ?? "사유 없음"}) — 아무것도 바꾸지 않았습니다.")}");
            }

            var (matched, total) = store.SyncSpotifySaved(saved);
            app.Logger.LogInformation("Spotify 라이브러리 동기화: {Total}곡 중 {Matched}곡 매칭", total, matched);

            var notice = $"Spotify 좋아요 {total}곡 중 {matched}곡을 서버 곡과 맞췄습니다"
                + (matched < total ? " (나머지는 아직 서버에 없는 곡입니다)." : ".")
                + (failure is null ? "" : $" ⚠ {failure}");
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(notice)}");
        });

        app.MapPost(Routes.Base + "/spotify/disconnect", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            store.DeleteSetting(SpotifyAccount.RefreshSetting);
            store.DeleteSetting(SpotifyAccount.UserSetting);
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("Spotify 연결을 해제했습니다.")}");
        });

        // 등록해야 할 콜백 주소. 화면에도 이 값을 그대로 띄워 사람이 복사해 넣게 한다.
        string SpotifyCallback(HttpRequest req) => CallbackOrigin(
            req.Scheme, req.Host.Host, req.Host.ToString(), req.Headers["X-Forwarded-Proto"].ToString())
            + Routes.Base + "/spotify/callback";

        app.MapPost(Routes.Base + "/song/love", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            var entry = string.IsNullOrWhiteSpace(key) ? null : store.GetByKey(key);
            if (entry is null) return SeeOther(Routes.Base + "/search");

            var notice = extras.LoveConnected
                ? await SetLovedAsync(entry, form["on"].ToString() != "0")
                : "Last.fm 계정이 연결돼 있지 않습니다.";

            return SeeOther($"{Routes.Base}/song?key={Uri.EscapeDataString(key)}&notice={Uri.EscapeDataString(notice)}");
        });

        // 커버·좋아요의 실제 규칙은 SongExtrasService에 있다 — 앱용 `/v1`과 같은 코드를 쓴다.
        async Task<string> SetLovedAsync(LyricsEntry entry, bool loved)
        {
            var result = await extras.SetLovedAsync(entry, loved);
            var what = loved ? "켰습니다" : "껐습니다";

            // 절반만 반영된 것을 성공으로 말하지 않는다 — 사람이 저쪽도 됐다고 믿는다.
            return (result.LastFm, result.Spotify) switch
            {
                (false, null) => "Last.fm에 반영하지 못했습니다(연결이 끊겼을 수 있습니다).",
                (false, true) => $"Spotify에만 {what} — Last.fm에는 반영하지 못했습니다.",
                (false, false) => "Last.fm·Spotify 어느 쪽에도 반영하지 못했습니다.",
                (true, null) => $"Last.fm 좋아요를 {what}.",
                (true, true) => $"Last.fm과 Spotify 양쪽에 {what}.",
                (true, false) => $"Last.fm에는 {what} — Spotify에는 반영하지 못했습니다"
                    + "(그 곡을 Spotify에서 찾지 못했거나 연결이 끊겼습니다).",
            };
        }

        // ---- 곡의 의미 ----
        // 생성은 **사람이 누를 때만** 일어난다. 자동 생성을 두지 않는 이유는 쿼타·비용이
        // 예측 가능해야 하고, 실패가 조용히 쌓이면 안 되기 때문이다.

        app.MapPost(Routes.Base + "/song/meaning", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var key = form["key"].ToString();
            var entry = string.IsNullOrWhiteSpace(key) ? null : store.GetByKey(key);
            if (entry is null) return SeeOther(Routes.Base + "/search");

            // 화면에서 고른 자료원(체크박스). 하나도 안 고르면 설정값으로 만든다.
            var picked = form["src"].Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList();
            var notice = await GenerateMeaningAsync(entry.Key ?? key, entry.Title, entry.Artist, picked);
            return SeeOther(
                $"{Routes.Base}/song?key={Uri.EscapeDataString(key)}&notice={Uri.EscapeDataString(notice)}");
        });

        // 엔진·키·모델을 화면에서 바꾼다. 저장 즉시 다음 생성부터 적용된다(재시작 없음).
        app.MapPost(Routes.Base + "/meanings/engine", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            // 형식이 틀린 키는 저장하지 않는다(번역 카드와 같은 규칙).
            var (input, rejected) = MeaningForm.Read(form).WithoutMalformedKeys();
            meaningSettings.Save(
                engine: input.Engine, geminiKey: input.GeminiKey, geminiModel: input.GeminiModel,
                openRouterKey: input.OpenRouterKey, openRouterModel: input.OpenRouterModel,
                fallback: input.Fallback, auto: input.Auto, geminiCap: input.GeminiCap, autoCap: input.AutoCap,
                anthropicKey: input.AnthropicKey, anthropicModel: input.AnthropicModel);

            var now = MeaningOptionsNow();
            var checks = await meaningChecks.CheckAsync(now, input.EnginesToCheck(now), saved: true);
            var head = now.ChainIds.Count == 0
                ? "의미 생성을 껐습니다."
                : $"저장했습니다 — {string.Join(" → ", now.ChainIds)}.";
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(TranslationForm.Notice(head, rejected, checks))}");
        });

        // 저장하지 않고 확인만 — 화면에 넣은 값(비운 칸은 지금 설정)으로 형식 검사와 실제 호출을 해 본다.
        app.MapPost(Routes.Base + "/meanings/engine/test", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var input = MeaningForm.Read(form);
            var (_, rejected) = input.WithoutMalformedKeys();
            var trial = input.Overlay(MeaningOptionsNow());
            var checks = await meaningChecks.CheckAsync(trial, input.EnginesToCheck(trial), saved: false);
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(
                TranslationForm.Notice("저장하지 않고 확인했습니다.", rejected, checks))}");
        });

        app.MapPost(Routes.Base + "/meanings/engine/reset", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            meaningSettings.Reset();
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("server.env 설정으로 되돌렸습니다.")}");
        });

        // 번역 엔진 저장 → 형식 검사 → 실제 호출로 확인. 형식이 틀린 키는 저장하지 않는다
        // (Google 키 칸에 엉뚱한 자격증명이 들어가 6곡이 조용히 건너뛰어진 사고가 있었다).
        app.MapPost(Routes.Base + "/translate/engine", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var (input, rejected) = TranslationForm.Read(form).WithoutMalformedKeys();

            translationSettings.Save(
                engine: input.Engine, lang: input.Lang,
                deeplKey: input.DeeplKey, googleKey: input.GoogleKey,
                myMemoryEmail: input.MyMemoryEmail,
                libreEndpoint: input.LibreEndpoint, libreKey: input.LibreKey,
                openRouterKey: input.OpenRouterKey, openRouterModel: input.OpenRouterModel,
                fallback: input.Fallback, auto: input.Auto,
                anthropicKey: input.AnthropicKey, anthropicModel: input.AnthropicModel);

            var now = TranslationNow();
            var checks = await engineChecks.CheckAsync(now, input.EnginesToCheck(now), saved: true);

            var head = now.Engine == TranslatorRegistry.None
                ? "가사 번역을 껐습니다."
                : $"저장했습니다 — {string.Join(" → ", now.ChainIds)} · 대상 {now.Lang}.";
            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(
                TranslationForm.Notice(head, rejected, checks))}");
        });

        // 저장하지 않고 확인만 — 화면에 넣은 값(비운 칸은 지금 설정)으로 형식 검사와 실제 호출을 해 본다.
        app.MapPost(Routes.Base + "/translate/engine/test", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var input = TranslationForm.Read(form);
            var trial = input.Overlay(TranslationNow());
            var checks = await engineChecks.CheckAsync(trial, input.EnginesToCheck(trial), saved: false);

            return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(
                TranslationForm.Notice("저장하지 않고 확인했습니다.", [], checks))}");
        });

        app.MapPost(Routes.Base + "/translate/engine/reset", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            translationSettings.Reset();
            return SeeOther(
                $"{Routes.Base}?notice={Uri.EscapeDataString("번역 설정을 server.env 값으로 되돌렸습니다.")}");
        });

        // ---- 일괄 작업 ----

        // 실행 확인 화면. GET이라 새로고침·범위 바꿔 보기가 안전하다(아무것도 바꾸지 않는다).
        app.MapGet(Routes.Base + "/jobs/new", (HttpRequest req, string? kind, string? scope, string? skip,
            string? lang, int? limit, string? notice) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));

            var jobKind = kind == "translate" ? BulkJobKind.Translation : BulkJobKind.Meaning;

            // 주소로 들어온 값을 그대로 믿지 않는다(목록 뷰 화이트리스트와 같은 관례).
            var useScope = BulkScope.IsKnown(scope) ? scope! : BulkScope.All;
            var skipExisting = skip != "0";
            var translate = TranslationNow();
            var useLang = TranslationOptions.NormalizeLang(
                string.IsNullOrWhiteSpace(lang) ? translate.Lang : lang);

            var useLimit = Math.Clamp(
                limit ?? (jobKind == BulkJobKind.Translation
                    ? translate.BatchLimit : MeaningOptionsNow().BackfillLimit),
                1, 5000);

            JobPlan plan;
            if (jobKind == BulkJobKind.Translation)
            {
                // 건너뛰기를 끄면 "이미 번역된 곡도 다시" — 그때는 언어 조건을 걸지 않는다.
                var without = skipExisting ? useLang : null;
                var count = store.BulkCount(useScope, without, false, MissesSince());

                // 추정은 실제로 보낼 문자 수다 — 캐시로 채워질 줄은 실행 루프와 **같은 함수**로 뺀다.
                var sample = store.BulkTargets(useScope, without, false, useLimit, MissesSince());
                var chars = sample.Sum(t => translation.Estimate(t.Key, useLang));

                plan = new JobPlan(
                    Kind: jobKind, Scope: useScope, SkipExisting: skipExisting, Lang: useLang,
                    Targets: count, Limit: useLimit,
                    Units: chars, UnitName: "자",
                    Budget: Math.Max(chars, 1),
                    Cost: TranslationPricing.Estimate(translate.Engine, chars, prices),
                    Warning: translate.Warning,
                    Engine: translate.EngineName
                        + (translate.EffectiveModel.Length == 0 ? "" : $" / {translate.EffectiveModel}"),
                    Enabled: translate.IsEnabled);
            }
            else
            {
                var count = store.BulkCount(useScope, null, skipExisting, MissesSince());
                var engine = MeaningOptionsNow();
                plan = new JobPlan(
                    Kind: jobKind, Scope: useScope, SkipExisting: skipExisting, Lang: null,
                    Targets: count, Limit: useLimit,
                    Units: Math.Min(count, useLimit), UnitName: "곡",
                    Budget: Math.Max(Math.Min(count, useLimit), 1),
                    Cost: null, Warning: null,
                    Engine: engine.Engine is Musebase.Core.Meaning.MeaningWriterRegistry.None
                        ? "끔" : $"{engine.Engine} / {engine.EffectiveModel}",
                    Enabled: MeaningsNow().IsEnabled);
            }

            return Html(AdminPages.JobConfirmPage(
                plan, AdminAuth.Csrf(options.Token, Cookie(req) ?? ""), notice));
        });

        app.MapPost(Routes.Base + "/jobs/start", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            if (form["kind"].ToString() == "translate") return await StartTranslation(form);

            if (!MeaningsNow().IsEnabled)
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString("의미 엔진이 구성되지 않았습니다.")}");

            var scope = form["scope"].ToString();
            if (!BulkScope.IsKnown(scope)) scope = BulkScope.All;
            var skipExisting = form["skip"].ToString() != "0";
            var limit = int.TryParse(form["limit"].ToString(), out var l)
                ? Math.Clamp(l, 1, 5000) : MeaningOptionsNow().BackfillLimit;
            var budget = long.TryParse(form["budget"].ToString(), out var b) ? Math.Max(b, 1) : limit;

            var targets = store.BulkTargets(scope, null, skipExisting, limit, MissesSince());

            // 곡 사이 간격은 시작할 때 한 번 읽는다 — 잡이 도는 동안 구성이 바뀌어도
            // 한 잡 안에서 규칙이 갈리지 않게 한다("쓸 때마다 읽는다"의 의도적 예외).
            var delayMs = MeaningOptionsNow().BackfillDelayMs;

            var started = jobs.TryStart(
                BulkJobKind.Meaning,
                $"의미 일괄 생성 — {BulkScope.Label(scope)} ({targets.Count}곡)", targets,
                async (target, ct) =>
                {
                    var outcome = await GenerateStatusAsync(target.Key, target.Title, target.Artist);

                    // 일시적 실패(쿼타·네트워크)나 설정 문제(잔액·키·모델)면 잡을 멈춘다. 계속 돌아 봐야
                    // 남은 곡까지 같은 벽에 부딪힐 뿐이고, 멈춰도 아무것도 망가지지 않는다 — 저장을 안
                    // 했으므로 다시 시작하면 이 곡부터 그대로 이어진다.
                    if (Musebase.Core.Meaning.SongMeaning.IsUnsaved(outcome.Status))
                        return new BulkStepResult(BulkStep.Stop, BackfillStopReason(outcome));

                    return outcome.Status switch
                    {
                        Musebase.Core.Meaning.SongMeaning.Ok => new BulkStepResult(BulkStep.Ok, Units: 1),
                        // 자료 부족은 "자료 없음"과 같은 칸에 센다 — 둘 다 "의미를 만들지 못함"이다.
                        Musebase.Core.Meaning.SongMeaning.NoSource or
                        Musebase.Core.Meaning.SongMeaning.Insufficient =>
                            new BulkStepResult(BulkStep.NoSource, Units: 1),
                        _ => new BulkStepResult(BulkStep.Failed, outcome.Detail, 1),
                    };
                },
                delayMs: delayMs, budget: budget, unitName: "곡", out var refusal);

            return started
                ? SeeOther($"{Routes.Base}/jobs")
                : SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(refusal!)}");
        });


        app.MapGet(Routes.Base + "/jobs", (HttpRequest req, string? notice) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            return Html(AdminPages.JobPage(
                jobs.Snapshot(), AdminAuth.Csrf(options.Token, Cookie(req) ?? ""), options.TimeZone, notice));
        });

        app.MapPost(Routes.Base + "/jobs/cancel", async (HttpRequest req) =>
        {
            if (!LoggedIn(req)) return Html(AdminPages.Login(null, options.HasPassword));
            var form = await req.ReadFormAsync();
            if (!AdminAuth.VerifyCsrf(form["csrf"].ToString(), options.Token, Cookie(req) ?? ""))
                return Results.Json(new ApiError("csrf"), statusCode: StatusCodes.Status400BadRequest);

            var notice = jobs.Cancel()
                ? "중지를 걸었습니다 — 지금 처리 중인 곡이 끝나면 멈춥니다."
                : "실행 중인 작업이 없습니다.";
            return SeeOther($"{Routes.Base}/jobs?notice={Uri.EscapeDataString(notice)}");
        });

        // 가사 일괄 번역 시작. 의미 쪽과 갈라 두는 것은 단위(자 vs 곡)와 중단 규칙뿐이다.
        async Task<IResult> StartTranslation(IFormCollection form)
        {
            var now = TranslationNow();
            if (!now.IsEnabled)
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(
                    "번역 엔진이 구성되지 않았습니다 — 대시보드에서 엔진과 키를 넣으세요.")}");

            var scope = form["scope"].ToString();
            if (!BulkScope.IsKnown(scope)) scope = BulkScope.All;
            var skipExisting = form["skip"].ToString() != "0";
            var lang = TranslationOptions.NormalizeLang(
                form["lang"].ToString() is { Length: > 0 } l ? l : now.Lang);
            var limit = int.TryParse(form["limit"].ToString(), out var n)
                ? Math.Clamp(n, 1, 5000) : now.BatchLimit;
            var budget = long.TryParse(form["budget"].ToString(), out var b)
                ? Math.Max(b, 1) : now.CharBudget;

            // 시작 전에 체인 구성원을 **각각** 찔러 본다 — 키가 틀리면 곡마다 조용히 건너뛰어
            // 끝나기 때문에(서비스가 실패를 삼킨다) 여기서 잡고 이유를 그대로 보여 주는 편이 싸다.
            var probes = await translation.ProbeChainAsync(lang);
            var alive = probes.Where(p => p.Ok).Select(p => p.EngineId).ToList();
            var dead = probes.Where(p => !p.Ok).ToList();

            if (alive.Count == 0)
            {
                var why = string.Join(" · ", dead.Select(d => $"{d.EngineId}: {d.Detail}"));
                app.Logger.LogWarning("번역 일괄 작업을 시작하지 못했습니다: {Why}", why);
                return SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(
                    $"번역 엔진이 응답하지 않아 시작하지 않았습니다 — {why}")}");
            }

            // 주 엔진이 죽었는데 보조가 살아 있는 경우는 **한 번 더 묻는다**. 그냥 통과시키면
            // 비용·품질 가정이 전부 틀린 채 돌고, 막아 버리면 체인이 있는 이유가 없어진다.
            if (!probes[0].Ok && form["confirm"].ToString() != "1")
                return SeeOther($"{Routes.Base}/jobs/new?kind=translate&scope={Uri.EscapeDataString(scope)}"
                    + $"&skip={(skipExisting ? "1" : "0")}&lang={Uri.EscapeDataString(lang)}&limit={limit}"
                    + $"&notice={Uri.EscapeDataString(
                        $"주 엔진({probes[0].EngineId})이 응답하지 않습니다 — {probes[0].Detail}. "
                        + $"보조({string.Join(", ", alive)})로 계속할까요?")}");

            var targets = store.BulkTargets(
                scope, skipExisting ? lang : null, false, limit, MissesSince());

            // 구성은 시작할 때 한 번만 읽는다 — 잡이 도는 중에 엔진을 바꾸면 한 잡 안에
            // 두 엔진 결과가 섞인다("쓸 때마다 읽는다"의 의도적 예외).
            var delayMs = now.DelayMs;
            var run = TranslationRun.Begin(now, store, app.Logger);

            // 찔러보기에서 이미 죽은 것을 안 엔진은 첫 곡을 돌기 전에 닫아 둔다 — 곡마다 같은
            // 벽에 다시 부딪히지 않는다.
            foreach (var d in dead) run.Breaker.OpenNow(d.EngineId, d.Detail ?? "응답 없음");

            var started = jobs.TryStart(
                BulkJobKind.Translation,
                $"가사 일괄 번역({lang}) — {BulkScope.Label(scope)} ({targets.Count}곡)", targets,
                async (target, ct) =>
                {
                    var outcome = await translation.TranslateAsync(target.Key, lang, ct, run);
                    return outcome.Status switch
                    {
                        "ok" => new BulkStepResult(BulkStep.Ok, Units: outcome.Chars),
                        // 할 일이 없었던 것(이미 있음)과 형식 때문에 건드리지 않은 것은 실패가 아니다.
                        "skipped" or "lossy" or "unparsable" =>
                            new BulkStepResult(BulkStep.Skipped, outcome.Detail),
                        _ => new BulkStepResult(BulkStep.Failed, outcome.Detail, outcome.Chars),
                    };
                },
                delayMs: delayMs, budget: budget, unitName: "자", out var refusal,
                // 상한을 넘길 곡은 시작조차 하지 않는다 — 처리 중에 끊으면 반쯤 번역된 가사가 남는다.
                estimate: t => translation.Estimate(t.Key, lang),
                note: run.Report);

            return started
                ? SeeOther($"{Routes.Base}/jobs")
                : SeeOther($"{Routes.Base}?notice={Uri.EscapeDataString(refusal!)}");
        }

        // "조회 미스 상위" 범위가 볼 기간. 대시보드의 미스 목록(7일)보다 넉넉하게 본다 —
        // 일괄 작업은 "자주 듣는 곡"을 찾는 것이라 지난달에 두 번 튼 곡도 후보다.
        static string MissesSince() =>
            DateTimeOffset.UtcNow.AddDays(-30).ToString(LyricsStore.TimeFormat);

        // 일괄 생성이 멈춘 이유 — "다시 눌러 봐야 소용없다"와 "잠시 후 다시"를 가르는 문장이다.
        static string BackfillStopReason(MeaningOutcome outcome) =>
            outcome.Status == Musebase.Core.Meaning.SongMeaning.Config
                ? $"엔진 설정 문제로 멈췄습니다({outcome.Detail ?? "사유 없음"}). "
                  + "결제 잔액·키·모델을 확인한 뒤 다시 시작하세요. 남은 곡은 손대지 않았습니다."
                : $"쿼타·네트워크 문제로 보입니다({outcome.Detail ?? "사유 없음"}). "
                  + "남은 곡은 손대지 않았으니 잠시 후 다시 시작하세요.";

        // 단건 생성 후 사람에게 보여 줄 한 줄.
        async Task<string> GenerateMeaningAsync(
            string key, string title, string artist, IReadOnlyList<string>? only = null)
        {
            if (!MeaningsNow().IsEnabled) return "의미 엔진이 구성되지 않았습니다(키를 확인하세요).";
            var (status, detail) = await GenerateStatusAsync(key, title, artist, only);
            // 공급자가 준 이유를 그대로 붙인다 — 문구만으로는 "잔액"인지 "모델 없음"인지 알 수 없다.
            var why = detail is null ? "" : $" ({detail})";
            return status switch
            {
                Musebase.Core.Meaning.SongMeaning.Ok => "의미를 만들었습니다.",
                Musebase.Core.Meaning.SongMeaning.NoSource => "외부 자료를 찾지 못했습니다.",
                Musebase.Core.Meaning.SongMeaning.Insufficient =>
                    "자료가 부족해 의미를 판단하지 못했습니다 — 자료원을 바꿔 다시 시도해 보세요.",
                Musebase.Core.Meaning.SongMeaning.Retry =>
                    $"일시적인 오류입니다(쿼타·네트워크){why}. 저장하지 않았으니 잠시 후 다시 시도하세요.",
                Musebase.Core.Meaning.SongMeaning.Config =>
                    $"엔진 설정 문제로 만들지 못했습니다{why}. 결제 잔액·키·모델을 확인하세요. 저장하지 않았습니다.",
                _ => $"생성에 실패했습니다{why}.",
            };
        }

        // 대시보드와 `/musebase/list`가 같은 모델을 쓴다 — 행 수만 다르다.
        DashboardModel BuildDashboard(HttpRequest req, DateTimeOffset now, int rows)
        {
            var todayStart = AdminTime.TodayStartUtc(now, options.TimeZone);
            var weekStart = AdminTime.DaysAgoUtc(now, 7);

            return new DashboardModel(
                Stats: store.Stats(),
                DatabaseSizeBytes: store.DatabaseSizeBytes(),
                Today: store.HitRateSince(todayStart),
                Week: store.HitRateSince(weekStart),
                Recent: store.RecentLookups(rows),
                TopMisses: store.TopMisses(weekStart, rows),
                Devices: store.DeviceActivity(weekStart),
                Daily: store.DailyHitRate(weekStart),
                CleanedMatches: store.CleanedMatches(weekStart, rows),
                RecentUploads: store.RecentUploads(rows),
                WithoutTranslation: store.WithoutTranslation(rows),
                DuplicateCandidates: store.DuplicateCandidates(rows),
                Health: Health(options.RetentionDays),
                Diagnostics: Diagnostics(req, options),
                Meanings: MeaningSummaryOf(),
                MeaningSources: MeaningsNow().SourceNames,
                Csrf: AdminAuth.Csrf(options.Token, Cookie(req) ?? ""),
                AdTitles: store.AdTitles(rows),
                Instrumentals: store.Instrumentals(rows),
                // 연결할 수 없는 구성이면 null — 카드를 아예 그리지 않는다.
                LastFm: lastfm.CanConnect
                    ? new LastFmLink(store.GetSetting(LastFmAccount.UserSetting))
                    : null,
                MeaningEngine: MeaningEngineCard.From(
                    MeaningOptionsNow(), meaningSettings.Overridden, meaningSettings.Gate,
                    new AutoMeaningState(
                        MeaningOptionsNow().AutoGenerate, autoMeaning.Enabled, autoMeaning.Pending,
                        store.UsageThisMonth(AutoMeaning.MeterName, TranslationQuota.Month(), MeaningEngineGate.Scope),
                        MeaningOptionsNow().AutoMonthlyCap, autoMeaning.LastReport),
                    meaningChecks.Last),
                // 쓸 수 없는 구성이면 null — 카드를 아예 그리지 않는다(Last.fm과 같은 규칙).
                Spotify: spotify.CanConnect
                    ? new SpotifyLink(store.GetSetting(SpotifyAccount.UserSetting), SpotifyCallback(req))
                    : null,
                TranslationEngine: TranslationEngineCard.From(
                    TranslationNow(), translationSettings.Overridden, store.TranslationCacheRows(),
                    usage: TranslationNow().ChainIds
                        .Select(id => (id, store.UsageThisMonth(id, TranslationQuota.Month()), TranslationQuota.FreeMonthlyChars(id)))
                        .ToList(),
                    auto: new AutoTranslateState(
                        TranslationNow().AutoTranslate, autoTranslator.Enabled, autoTranslator.Pending,
                        store.UsageThisMonth(AutoTranslator.MeterName, TranslationQuota.Month()),
                        TranslationNow().AutoMonthlyCap, autoTranslator.LastReport),
                    checks: engineChecks.Last));
        }

        MeaningSummary MeaningSummaryOf()
        {
            var (ok, none, failed, insufficient) = store.MeaningStats();
            // "아직 안 해 본 곡"은 백필 버튼이 실제로 처리할 대상 수다(상한까지만 센다).
            var pending = store.SongsWithoutMeaning(MeaningOptionsNow().BackfillLimit).Count;
            return new MeaningSummary(ok, none, failed, pending, MeaningsNow().IsEnabled, insufficient);
        }

        // 저장·중복 방지 규칙은 앱용 `POST /v1/meaning`과 **같은 코드**를 쓴다(MeaningGenerator).
        Task<MeaningOutcome> GenerateStatusAsync(
            string key, string title, string artist, IReadOnlyList<string>? only = null) =>
            generator.GenerateAsync(key, title, artist, only);
    }

    /// <summary>
    /// last.fm이 브라우저를 되돌려 보낼 우리 쪽 출처.
    ///
    /// <b><c>req.Scheme</c>을 그대로 쓰면 안 된다.</b> `tailscale serve`가 HTTPS를 종단하고
    /// 앱에는 평문 HTTP로 넘기므로 실측에서 <c>http://oracle.…ts.net</c>이 나왔다 —
    /// 그 호스트의 80번에는 아무도 없어서 승인 후 돌아올 때 "서버에 연결할 수 없습니다"가 뜬다.
    /// 게다가 state 논스 쿠키가 <c>Secure</c>라 평문으로는 실리지도 않는다.
    ///
    /// 그래서 ① 프록시가 알려 준 <c>X-Forwarded-Proto</c>를 먼저 믿고,
    /// ② 없으면 <b>루프백이 아닌 이상 https</b>로 본다 — 관리자 쿠키가 이미 <c>Secure</c>라
    /// 이 화면 전체가 애초에 HTTPS를 전제로 한다(로컬 개발만 예외).
    /// </summary>
    /// <param name="host">호스트 이름만(포트 제외) — 루프백 판정용.</param>
    /// <param name="authority">주소에 실제로 넣을 <c>host[:port]</c>.</param>
    public static string CallbackOrigin(string scheme, string host, string authority, string? forwardedProto)
    {
        // 프록시가 여럿이면 "https, http"처럼 쉼표로 이어 붙는다 — 맨 앞이 원래 클라이언트 쪽이다.
        var proto = (forwardedProto ?? "").Split(',')[0].Trim();

        if (proto.Length == 0)
            proto = IsLoopback(host) ? scheme : "https";

        return $"{proto}://{authority}";
    }

    private static bool IsLoopback(string host) =>
        host is "localhost" or "127.0.0.1" or "::1" or "[::1]";

    /// <summary>기기 라벨 계산(요청 헤더 → 이름). 조회 기록과 업로드 표기에 함께 쓴다.</summary>
    public static string DeviceOf(HttpRequest req, AdminOptions options) => DeviceLabel.Resolve(
        req.Headers["X-Musebase-Device"].ToString(),
        req.Headers.UserAgent.ToString(),
        req.Headers["X-Forwarded-For"].ToString(),
        req.HttpContext.Connection.RemoteIpAddress?.ToString(),
        options.DeviceLabels);

    private static bool TokenMatches(string provided, string expected) =>
        System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(provided.Trim()),
            System.Text.Encoding.UTF8.GetBytes(expected));

    private static ServerHealth Health(int retentionDays)
    {
        long free = 0;
        try { free = new DriveInfo(Path.GetPathRoot(Environment.CurrentDirectory) ?? "/").AvailableFreeSpace; }
        catch (Exception) { /* 컨테이너 등 — 표시만 생략 */ }

        using var self = Process.GetCurrentProcess();
        return new ServerHealth(DateTimeOffset.UtcNow - self.StartTime.ToUniversalTime(),
            self.WorkingSet64, free, retentionDays);
    }

    /// <summary>
    /// 진단용 원값 — `tailscale serve` 뒤에서 어떤 헤더가 실제로 오는지 배포 한 번으로 확인하려는 것.
    /// 기기 이름 매핑(`MUSEBASE_DEVICES`)을 여기 보이는 IP로 채운다.
    /// </summary>
    private static IReadOnlyList<(string, string)> Diagnostics(HttpRequest req, AdminOptions options) =>
    [
        ("X-Forwarded-For", req.Headers["X-Forwarded-For"].ToString()),
        ("RemoteIpAddress", req.HttpContext.Connection.RemoteIpAddress?.ToString() ?? ""),
        ("User-Agent", req.Headers.UserAgent.ToString()),
        ("Tailscale-User-Login", req.Headers["Tailscale-User-Login"].ToString()),
        ("이 요청의 기기 라벨", DeviceOf(req, options)),
        ("기기 매핑", options.DeviceLabels.Count == 0
            ? "(없음 — MUSEBASE_DEVICES 미설정)"
            : string.Join(", ", options.DeviceLabels.Select(kv => $"{kv.Key}={kv.Value}"))),
        ("조회 기록", options.LogLookups ? "켜짐" : "꺼짐 (MUSEBASE_LOG_LOOKUPS=0)"),
        ("표시 시간대", options.TimeZone.Id),
    ];
}
