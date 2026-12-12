using System.Text;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class LoginPromptTests
{

    /// <summary>
    /// A question that is never answered must fail the test, not hang the run
    /// (vetting M-21).
    /// </summary>
    private static T Bounded<T>(Task<T> task)
    {
        Assert.IsTrue(task.Wait(TimeSpan.FromSeconds(5)), "the question finished");
        return task.GetAwaiter().GetResult();
    }

    [TestMethod]
    public void An_echoed_answer_is_shown_and_returned()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));
        Task<string?> asking = Start(prompt, "Username: ", hidden: false);

        Assert.IsTrue(prompt.Feed("bmr"));
        Assert.IsTrue(prompt.Feed("\r"));

        Assert.AreEqual("bmr", Bounded(asking));
        Assert.AreEqual("Username: bmr\r\n", shown.ToString());
    }

    [TestMethod]
    public void A_hidden_answer_is_never_shown()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));
        Task<string?> asking = Start(prompt, "Password: ", hidden: true);

        Assert.IsTrue(prompt.Feed("s3cret\r"));

        Assert.AreEqual("s3cret", Bounded(asking));
        Assert.IsFalse(shown.ToString().Contains("s3cret", StringComparison.Ordinal), shown.ToString());
        Assert.AreEqual("Password: \r\n", shown.ToString());
    }

    [TestMethod]
    public void Backspace_and_ctrl_u_edit_the_line()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));

        Task<string?> first = Start(prompt, "First: ", hidden: true);
        Assert.IsTrue(prompt.Feed("abx\u007fc\r"));
        Assert.AreEqual("abc", Bounded(first));

        Task<string?> second = Start(prompt, "Second: ", hidden: true);
        Assert.IsTrue(prompt.Feed("zz\x15ok\r"));
        Assert.AreEqual("ok", Bounded(second));
    }

    [TestMethod]
    public void Escape_and_ctrl_c_cancel()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));

        Task<string?> escape = Start(prompt, "Password: ", hidden: true);
        Assert.IsTrue(prompt.Feed("\x1b"));
        Assert.IsNull(Bounded(escape));
        StringAssert.Contains(shown.ToString(), "^C\r\n");

        Task<string?> ctrlC = Start(prompt, "Password: ", hidden: true);
        Assert.IsTrue(prompt.Feed("\x03"));
        Assert.IsNull(Bounded(ctrlC));
        Assert.AreEqual(2, shown.ToString().Split("^C\r\n").Length - 1);
    }

    [TestMethod]
    public void Escape_sequences_are_ignored()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));
        Task<string?> asking = Start(prompt, "Username: ", hidden: false);

        Assert.IsTrue(prompt.Feed("a\x1b[A\x1b[200~b\x1b[201~\r"));

        Assert.AreEqual("ab", Bounded(asking));
        Assert.AreEqual("Username: ab\r\n", shown.ToString());
    }

    [TestMethod]
    public void A_pasted_line_with_a_newline_submits_it()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));
        Task<string?> lf = Start(prompt, "Password: ", hidden: true);

        Assert.IsTrue(prompt.Feed("pw\nrest"));
        Assert.AreEqual("pw", Bounded(lf));

        Task<string?> cr = Start(prompt, "Password: ", hidden: true);
        Assert.IsTrue(prompt.Feed("pw2\rrest"));
        Assert.AreEqual("pw2", Bounded(cr));
        Assert.AreEqual("Password: \r\nPassword: \r\n", shown.ToString());
    }

    [TestMethod]
    public void Keys_with_no_question_are_dropped()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));

        Assert.IsFalse(prompt.Feed("x"));
        Assert.AreEqual(string.Empty, shown.ToString());

        Task<string?> asking = Start(prompt, "Username: ", hidden: false);
        Assert.IsTrue(prompt.Feed("\r"));
        Assert.AreEqual(string.Empty, Bounded(asking));
        Assert.AreEqual("Username: \r\n", shown.ToString());
    }

    [TestMethod]
    public void Cancelling_the_token_ends_the_question()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));
        using var cancel = new CancellationTokenSource();

        Task<string?> asking = Start(prompt, "Password: ", hidden: true, cancel.Token);
        cancel.Cancel();

        Assert.IsNull(Bounded(asking));
        Assert.AreEqual("Password: \r\n", shown.ToString());
    }

    [TestMethod]
    public void HiddenOpen_counts_open_hidden_questions()
    {
        var shown = new StringBuilder();
        var prompt = new LoginPrompt(text => shown.Append(text));
        Assert.AreEqual(0, LoginPrompt.HiddenOpen);

        Task<string?> asking = Start(prompt, "Password: ", hidden: true);
        Assert.AreEqual(1, LoginPrompt.HiddenOpen);

        Assert.IsTrue(prompt.Feed("\r"));
        Assert.AreEqual(string.Empty, Bounded(asking));
        Assert.AreEqual(0, LoginPrompt.HiddenOpen);
    }

    private static Task<string?> Start(
        LoginPrompt prompt,
        string question,
        bool hidden,
        CancellationToken cancel = default)
    {
        Task<string?> asking = Task.Run(() => prompt.Ask(question, hidden, cancel));
        Assert.IsTrue(
            SpinWait.SpinUntil(() => prompt.IsAsking, TimeSpan.FromSeconds(5)),
            "the question did not open");
        return asking;
    }
}
