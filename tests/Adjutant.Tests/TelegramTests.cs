using Adjutant.Assist;

namespace Adjutant.Tests;

public class TelegramTests
{
    [Fact]
    public void Long_logs_keep_their_end_and_fit_into_a_message()
    {
        var page = Telegram.Page("Here <it> is & more", string.Concat(Enumerable.Repeat("0123456789\n", 1000)) + "last <line>\n");
        Assert.StartsWith("Here &lt;it&gt; is &amp; more\n<pre>…", page);
        Assert.EndsWith("last &lt;line&gt;</pre>", page);
        Assert.InRange(page.Length, 2800, 4096);
        Assert.Equal("Done.", Telegram.Page("Done.", "  \n"));
    }

    [Theory]
    [InlineData("123456789:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", true)]
    [InlineData("123456789:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/4242", false)]
    [InlineData("https://example.com", false)]
    public void Tells_a_bot_token_from_a_target(string s, bool token) => Assert.Equal(token, Telegram.IsBotToken(s));

    [Fact]
    public void Buttons_fit_into_what_telegram_allows()
    {
        var a = Telegram.For(new Approval { Id = Ids.New("apr"), Action = "x", Args = "{}", Summary = "x", By = Actor.System, CreatedAt = default });
        foreach (var b in a[0]!.AsArray()) Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(b!["callback_data"]!.ToString()), 1, 64);
        Assert.InRange(Telegram.Button(new string('x', 200), "a")["text"]!.ToString().Length, 60, 64);
    }
}
