using Musebase.Core;
using Xunit;

namespace Musebase.Core.Tests;

public class ProviderEndpointsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 값이_없으면_제공자_기본_주소(string? value) =>
        Assert.Equal("https://api.anthropic.com/v1/messages",
            ProviderEndpoints.Combine(value, "https://api.anthropic.com", "/v1/messages"));

    [Theory]
    [InlineData("http://127.0.0.1:4000/v1")]
    [InlineData(" http://127.0.0.1:4000/v1/ ")]
    public void 값이_있으면_그_주소에_경로를_붙인다(string value) =>
        Assert.Equal("http://127.0.0.1:4000/v1/chat/completions",
            ProviderEndpoints.Combine(value, "https://openrouter.ai/api/v1", "/chat/completions"));
}
