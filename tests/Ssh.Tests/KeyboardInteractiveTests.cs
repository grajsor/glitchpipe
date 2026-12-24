using Microsoft.VisualStudio.TestTools.UnitTesting;
using Renci.SshNet.Common;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class KeyboardInteractiveTests
{
    private static AuthenticationPrompt Hidden(string text) => new(0, false, text);

    private static AuthenticationPrompt Echoed(string text) => new(0, true, text);

    [TestMethod]
    public void The_password_answers_the_first_hidden_prompt_once()
    {
        int asked = 0;
        var policy = new KeyboardInteractivePolicy(() => "pw", _ => { asked++; return "code"; });
        Assert.AreEqual("pw", policy.Answer(Hidden("Password:")));
        Assert.AreEqual("code", policy.Answer(Hidden("Verification code:")));
        Assert.AreEqual("code", policy.Answer(Hidden("Another:")));
        Assert.AreEqual(2, asked);
    }

    [TestMethod]
    public void A_hidden_prompt_in_a_later_request_is_asked_not_the_password()
    {
        int asked = 0;
        var policy = new KeyboardInteractivePolicy(() => "pw", _ => { asked++; return "code"; });
        Assert.AreEqual("pw", policy.Answer(Hidden("Password:")));
        Assert.AreEqual("code", policy.Answer(Hidden("Verification code:")));
        Assert.AreEqual(1, asked);
    }

    [TestMethod]
    public void An_echoed_prompt_goes_to_the_echoed_asker()
    {
        var policy = new KeyboardInteractivePolicy(null, null, text => "typed:" + text);
        Assert.AreEqual("typed:Login token:", policy.Answer("Login token: ", echoed: true));
    }

    [TestMethod]
    public void Without_an_echoed_asker_an_echoed_prompt_is_empty()
    {
        var policy = new KeyboardInteractivePolicy(() => "pw", _ => throw new InvalidOperationException("ask"));
        Assert.AreEqual(string.Empty, policy.Answer(Echoed("login as:")));
        Assert.AreEqual("pw", policy.Answer(Hidden("Password:")));
    }

    [TestMethod]
    public void Without_an_asker_a_second_hidden_prompt_refuses()
    {
        var policy = new KeyboardInteractivePolicy(() => "pw", null);
        Assert.AreEqual("pw", policy.Answer(Hidden("Password:")));
        Assert.IsNull(policy.Answer(Hidden("Verification code:")));
    }

    [TestMethod]
    public void Without_a_secret_the_first_hidden_prompt_is_asked()
    {
        var policy = new KeyboardInteractivePolicy(null, _ => "typed");
        Assert.AreEqual("typed", policy.Answer(Hidden("Password:")));
    }

    [TestMethod]
    public void An_asker_that_returns_null_refuses()
    {
        var policy = new KeyboardInteractivePolicy(() => "pw", _ => null);
        Assert.AreEqual("pw", policy.Answer(Hidden("Password:")));
        Assert.IsNull(policy.Answer(Hidden("Verification code:")));
    }

    [TestMethod]
    public void An_echoed_asker_that_returns_null_refuses()
    {
        var policy = new KeyboardInteractivePolicy(null, null, _ => null);
        Assert.IsNull(policy.Answer("Login token: ", echoed: true));
    }

    [TestMethod]
    public void Prompt_text_is_shown_safely()
    {
        Assert.AreEqual("Code: [31m\nfake", KeyboardInteractivePolicy.PromptText("Code:\u001b[31m\r\nfake"));
        Assert.AreEqual("Code \\u202Eabc", KeyboardInteractivePolicy.PromptText("Code \u202Eabc"), "a direction mark is shown, not obeyed");
        string longPrompt = new('x', 300);
        string safe = KeyboardInteractivePolicy.PromptText(longPrompt);
        Assert.AreEqual(KeyboardInteractivePolicy.MaxPrompt, safe.Length);
        Assert.IsFalse(safe.Any(char.IsControl));
    }

    [TestMethod]
    public void Login_text_is_shown_safely()
    {
        string safe = KeyboardInteractivePolicy.LoginText("a\u001b[2Jb\r\nc");
        Assert.AreEqual("a [2Jb\nc", safe);
        Assert.AreEqual("pay \\u202Etxt.exe\n\\u2066x", KeyboardInteractivePolicy.LoginText("pay \u202Etxt.exe\n\u2066x"), "direction marks are shown, not obeyed");
        Assert.IsFalse(safe.Contains('\u001b'), "ESC is never left in the text");

        string elevenLines = string.Join('\n', Enumerable.Range(1, 11));
        Assert.AreEqual(10, KeyboardInteractivePolicy.LoginText(elevenLines).Split('\n').Length, "at most 10 lines");

        string longLine = new('x', 300);
        Assert.AreEqual(200, KeyboardInteractivePolicy.LoginText(longLine).Length, "a line is at most 200 characters");
    }
}
