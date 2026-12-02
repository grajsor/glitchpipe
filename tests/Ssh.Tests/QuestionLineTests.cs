using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The line of questions (spec "One at a time"): one is on screen, the rest
/// wait in the order they will open; a user's question goes in front, an app's
/// waits at the back, and a shown keyboard prompt is never pushed back.
/// </summary>
[TestClass]
public sealed class QuestionLineTests
{
    [TestMethod]
    public void The_first_question_is_current()
    {
        var line = new QuestionLine();
        var a = Question("a");

        Assert.IsTrue(line.Add(a));
        Assert.AreSame(a, line.Current);
        AssertWaiting(line);
    }

    [TestMethod]
    public void An_app_question_waits_behind_the_current()
    {
        var line = new QuestionLine();
        var a = Question("a");
        var b = Question("b", QuestionSource.App);

        Assert.IsTrue(line.Add(a));
        Assert.IsTrue(line.Add(b));
        Assert.AreSame(a, line.Current);
        AssertWaiting(line, b);
    }

    [TestMethod]
    public void A_user_question_goes_in_front_and_the_current_waits()
    {
        var line = new QuestionLine();
        var a = Question("a", QuestionSource.App);
        var b = Question("b", QuestionSource.App);
        var c = Question("c");

        Assert.IsTrue(line.Add(a));
        Assert.IsTrue(line.Add(b));
        Assert.IsTrue(line.Add(c));
        Assert.AreSame(c, line.Current);
        AssertWaiting(line, a, b);
    }

    [TestMethod]
    public void A_shown_keyboard_question_is_never_pushed_back()
    {
        var shown = new QuestionLine();
        var k = Question("Enter the code", keyboard: true);
        var c = Question("c");
        _ = shown.Add(k);
        k.WasShown = true;
        Assert.IsTrue(shown.Add(c));
        Assert.AreSame(k, shown.Current);
        AssertWaiting(shown, c);

        var notShown = new QuestionLine();
        var pending = Question("Enter the code", keyboard: true);
        var d = Question("d");
        _ = notShown.Add(pending);
        Assert.IsTrue(notShown.Add(d));
        Assert.AreSame(d, notShown.Current);
        AssertWaiting(notShown, pending);
    }

    [TestMethod]
    public void Finishing_opens_the_next_in_order()
    {
        var line = new QuestionLine();
        var a = Question("a");
        var b = Question("b", QuestionSource.App);
        var c = Question("c", QuestionSource.App);
        _ = line.Add(a);
        _ = line.Add(b);
        _ = line.Add(c);

        Assert.AreSame(a, line.Finish());
        Assert.AreSame(b, line.Current);
        AssertWaiting(line, c);
        Assert.AreSame(b, line.Finish());
        Assert.AreSame(c, line.Current);
        AssertWaiting(line);
        Assert.AreSame(c, line.Finish());
        Assert.IsNull(line.Current);
        Assert.IsNull(line.Finish());
    }

    [TestMethod]
    public void The_same_question_twice_is_asked_once()
    {
        var line = new QuestionLine();
        object tab = new();
        var a = Question("close db?", tab: tab);
        var again = Question("close db?", tab: tab);
        var otherTab = Question("close db?", tab: new object());

        Assert.IsTrue(line.Add(a));
        Assert.IsFalse(line.Add(again));
        AssertWaiting(line);
        Assert.IsTrue(line.Add(otherTab));
    }

    [TestMethod]
    public void Removing_a_tab_takes_its_questions()
    {
        var line = new QuestionLine();
        object t1 = new();
        object t2 = new();
        var a = Question("a", tab: t1);
        var b = Question("b", QuestionSource.App, t2);
        var c = Question("c", QuestionSource.App, t1);
        _ = line.Add(a);
        _ = line.Add(b);
        _ = line.Add(c);

        Question[] removed = [.. line.RemoveTab(t1)];

        Assert.AreEqual(2, removed.Length);
        Assert.AreSame(a, removed[0]);
        Assert.AreSame(c, removed[1]);
        Assert.AreSame(b, line.Current);
        AssertWaiting(line);
    }

    [TestMethod]
    public void Removing_a_tab_leaves_none_of_its_questions_on_screen()
    {
        var line = new QuestionLine();
        object t1 = new();
        object t2 = new();
        var a = Question("a", QuestionSource.App, t1);
        var c = Question("c", QuestionSource.App, t1);
        var b = Question("b", QuestionSource.App, t2);
        _ = line.Add(a);
        _ = line.Add(c);
        _ = line.Add(b);

        Question[] removed = [.. line.RemoveTab(t1)];

        Assert.AreEqual(2, removed.Length);
        Assert.AreSame(a, removed[0]);
        Assert.AreSame(c, removed[1]);
        Assert.AreSame(b, line.Current, "the removed tab's waiting question does not take the screen");
        AssertWaiting(line);
    }

    [TestMethod]
    public void Changed_fires_on_every_change()
    {
        var line = new QuestionLine();
        object tab = new();
        int changes = 0;
        line.Changed += () => changes++;

        var a = Question("a", tab: tab);
        var again = Question("a", tab: tab);
        var b = Question("b", QuestionSource.App, new object());

        Assert.IsTrue(line.Add(a));
        Assert.AreEqual(1, changes, "adding the first question");
        Assert.IsFalse(line.Add(again));
        Assert.AreEqual(1, changes, "a refused duplicate changes nothing");
        Assert.IsTrue(line.Add(b));
        Assert.AreEqual(2, changes, "a waiting question");
        _ = line.RemoveTab(tab);
        Assert.AreEqual(3, changes, "removing the current and its question");
        Assert.AreSame(b, line.Current);
        _ = line.Finish();
        Assert.AreEqual(4, changes, "finishing the last question");
        Assert.IsNull(line.Finish());
        Assert.AreEqual(4, changes, "finishing an empty line changes nothing");
    }

    private static Question Question(
        string text,
        QuestionSource source = QuestionSource.User,
        object? tab = null,
        bool keyboard = false) =>
        new()
        {
            Text = text,
            Action = "Close",
            Source = source,
            Tab = tab,
            IsKeyboard = keyboard,
        };

    private static void AssertWaiting(QuestionLine line, params Question[] expected)
    {
        Assert.AreEqual(expected.Length, line.Waiting.Count, "waiting count");
        for (int i = 0; i < expected.Length; i++)
        {
            Assert.AreSame(expected[i], line.Waiting[i], $"waiting[{i}]");
        }
    }
}
