using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Musebase.Core.Meaning;
using Musebase.Core.Translation;
using Musebase.Server;
using Xunit;

namespace Musebase.Core.Tests;

/// <summary>Anthropic Messages API 엔진(번역·의미)의 요청 모양·응답 해석·레지스트리 배선.</summary>
public class AnthropicTests
{
    [Fact]
    public void 레지스트리에_등록돼_있고_키가_없으면_만들어지지_않는다()
    {
        var translator = TranslatorRegistry.Find("anthropic");
        var meaning = MeaningWriterRegistry.Find("anthropic");
        Assert.NotNull(translator);
        Assert.NotNull(meaning);
        Assert.True(translator!.RequiresApiKey);

        Assert.Null(TranslatorRegistry.Build("anthropic", new TranslatorOptions()));
        Assert.NotNull(TranslatorRegistry.Build("anthropic", new TranslatorOptions(AnthropicApiKey: "sk-ant-x")));
        Assert.Null(MeaningWriterRegistry.Build("anthropic", new MeaningWriterOptions()));
        Assert.NotNull(MeaningWriterRegistry.Build("anthropic", new MeaningWriterOptions { AnthropicApiKey = "sk-ant-x" }));
    }

    [Fact]
    public void 모델을_비우면_기본_모델을_쓴다()
    {
        Assert.Equal(AnthropicTranslator.DefaultModel, new AnthropicTranslator("k").Model);
        Assert.Equal(AnthropicTranslator.DefaultModel, new AnthropicTranslator("k", "  ").Model);
        Assert.Equal("claude-opus-5", new AnthropicTranslator("k", " claude-opus-5 ").Model);

        Assert.Equal(AnthropicMeaningWriter.DefaultModel, new AnthropicMeaningWriter("k").Model);
        Assert.Equal("claude-opus-5", new AnthropicMeaningWriter("k", " claude-opus-5 ").Model);
    }

    [Fact]
    public void 서버_구성은_Anthropic_키_형식과_모델을_따로_본다()
    {
        Assert.NotNull(TranslationOptions.KeyFormatProblem("anthropic", "sk-or-wrong-prefix-key-0000000000000000"));
        Assert.Null(TranslationOptions.KeyFormatProblem("anthropic", "sk-ant-api03-abcdef"));

        var translate = TranslationOptions.FromEnvironment() with
        {
            Engine = "anthropic", AnthropicApiKey = "sk-ant-x", AnthropicModel = null,
        };
        Assert.True(translate.IsEnabled);
        Assert.Equal(AnthropicTranslator.DefaultModel, translate.EffectiveModel);
        Assert.Equal(["anthropic"], translate.ChainIds);

        var meaning = MeaningOptions.FromEnvironment() with
        {
            Engine = "anthropic", AnthropicApiKey = "sk-ant-x", AnthropicModel = " claude-opus-5 ",
        };
        Assert.True(meaning.HasEngineKey);
        Assert.Equal("claude-opus-5", meaning.EffectiveModel);
        Assert.Equal(["anthropic"], meaning.ChainIds);
    }

    [Fact]
    public async Task 번역_요청에_인증_헤더와_출력_상한을_싣는다()
    {
        var handler = new CapturingHandler(req => Lines(req).Select(l => "ko:" + l).ToArray());
        var translator = new AnthropicTranslator("sk-ant-test", "claude-haiku-5-5", new HttpClient(handler));

        await translator.TranslateAsync(["hello", "world"], "KO");

        var request = Assert.Single(handler.Requests);
        Assert.Equal("sk-ant-test", request.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", request.Headers.GetValues("anthropic-version").Single());
        Assert.Contains("\"max_tokens\"", request.Body);
        Assert.Contains("\"model\":\"claude-haiku-5-5\"", request.Body);
        // 최신 모델은 temperature를 거절한다 — 보내면 400이 난다.
        Assert.DoesNotContain("temperature", request.Body);
    }

    [Fact]
    public async Task 번역_응답의_텍스트_블록을_줄로_나눈다()
    {
        var handler = new CapturingHandler(req => Lines(req).Select(l => "ko:" + l).ToArray());
        var translator = new AnthropicTranslator("sk-ant-test", http: new HttpClient(handler));

        var result = await translator.TranslateAsync(["hello", "world"], "KO");

        Assert.Equal(["ko:hello", "ko:world"], result);
    }

    [Fact]
    public async Task 번역_실패는_상태_코드와_공급자_이유를_함께_올린다()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(
                """{"type":"error","error":{"type":"invalid_request_error","message":"`temperature` is deprecated for this model."}}""",
                Encoding.UTF8, "application/json"),
        });
        var translator = new AnthropicTranslator("sk-ant-test", http: handler.Client);

        var error = await Assert.ThrowsAsync<ProviderHttpException>(() =>
            translator.TranslateAsync(["hello"], "KO"));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Equal("`temperature` is deprecated for this model.", error.Detail);
        Assert.Contains("temperature", error.Message);
    }

    [Fact]
    public async Task 번역_줄_수가_어긋나면_그_묶음을_버린다()
    {
        // LLM이 두 줄을 한 줄로 합친 경우 — 밀린 번역을 보여 주느니 번역 없음이 낫다.
        var handler = new CapturingHandler(_ => ["합쳐진 한 줄"]);
        var translator = new AnthropicTranslator("sk-ant-test", http: new HttpClient(handler));

        var result = await translator.TranslateAsync(["hello", "world"], "KO");

        Assert.All(result, Assert.Null);
    }

    [Fact]
    public async Task 의미_응답에서_본문을_뽑는다()
    {
        var handler = new StubHandler(_ => Json("""
            {"id":"msg_1","type":"message","role":"assistant",
             "content":[{"type":"text","text":"이 곡은 이별을 다룬다."}],"stop_reason":"end_turn"}
            """));

        var result = await new AnthropicMeaningWriter("sk-ant-x", "claude-haiku-5-5", handler.Client)
            .WriteAsync("X", "Y", [new MeaningSource("Genius", null, "about a breakup")], "ko");

        Assert.Equal("이 곡은 이별을 다룬다.", result.Text);
    }

    [Fact]
    public async Task 의미_요청에_출력_상한과_인증_헤더를_싣는다()
    {
        string? body = null, apiKey = null;
        var handler = new StubHandler(req =>
        {
            body = req.Content!.ReadAsStringAsync().Result;
            apiKey = req.Headers.GetValues("x-api-key").Single();
            return Json("""{"content":[{"type":"text","text":"요약"}]}""");
        });

        await new AnthropicMeaningWriter("sk-ant-x", null, handler.Client)
            .WriteAsync("T", "A", [new MeaningSource("Genius", null, "text")], "ko");

        Assert.Equal("sk-ant-x", apiKey);
        Assert.Contains($"\"max_tokens\":{MeaningPrompt.MaxOutputTokens}", body);
    }

    [Fact]
    public async Task 의미_인증_실패는_설정을_고치라는_결과다()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));

        var result = await new AnthropicMeaningWriter("sk-ant-bad", null, handler.Client)
            .WriteAsync("T", "A", [new MeaningSource("Genius", null, "text")], "ko");

        Assert.Null(result.Text);
        Assert.False(result.Retryable);   // 키가 틀린 건 다시 눌러도 같다
        Assert.True(result.NeedsSetup);
    }

    private static string[] Lines(CapturedRequest request)
    {
        // 프롬프트 끝에 붙은 JSON 배열(보낸 줄들)을 되읽는다.
        using var doc = JsonDocument.Parse(request.Body);
        var prompt = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        var array = prompt[prompt.IndexOf('[', prompt.IndexOf("Lines:", StringComparison.Ordinal))..];
        return JsonSerializer.Deserialize<string[]>(array)!;
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed record CapturedRequest(string Body, HttpRequestHeaders Headers);

    /// <summary>Messages API 응답 모양으로 돌려주는 스텁 — 줄 배열을 한 텍스트 블록에 담는다.</summary>
    private sealed class CapturingHandler(Func<CapturedRequest, string[]> lines) : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var captured = new CapturedRequest(body, request.Headers);
            Requests.Add(captured);

            var text = JsonSerializer.Serialize(lines(captured));
            return Json(JsonSerializer.Serialize(new { content = new[] { new { type = "text", text } } }));
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpClient Client => new(this);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
