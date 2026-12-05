using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The ended card's reason: Windows' text cut after its numbered list, its
/// numbers marked (PLAN.md 3.13).
/// </summary>
[TestClass]
public sealed class ReasonTextTests
{
    private const string Lines = "Remote Desktop can't connect to the remote computer for one of these reasons:\r\n\r\n1) Remote access to the server is not enabled\r\n2) The remote computer is turned off\r\n3) The remote computer is not available on the network\r\n\r\nMake sure the remote computer is turned on and connected to the network, and that remote access is enabled.";

    private const string Flat = "Remote Desktop can't connect to the remote computer for one of these reasons: 1) Remote access to the server is not enabled 2) The remote computer is turned off 3) The remote computer is not available on the network Make sure the remote computer is turned on and connected to the network, and that remote access is enabled.";

    [TestMethod]
    public void The_card_keeps_the_list_and_colours_its_numbers()
    {
        Assert.AreEqual(
            "Remote Desktop can't connect to the remote computer for one of these reasons:\r\n\r\n1) Remote access to the server is not enabled\r\n2) The remote computer is turned off\r\n3) The remote computer is not available on the network",
            ReasonText.ForCard(Lines),
            "the lines after the list are dropped");
        Assert.AreEqual(
            "Remote Desktop can't connect to the remote computer for one of these reasons:\n1) Remote access to the server is not enabled\n2) The remote computer is turned off\n3) The remote computer is not available on the network",
            ReasonText.ForCard(Flat),
            "the advice after the list is cut and each item starts a line, with no line breaks to go by");
        Assert.AreEqual(
            "jump host modern: channel open failed",
            ReasonText.ForCard("jump host modern: channel open failed"),
            "a text with no list is unchanged");

        var expected = new (string Text, ReasonPart Part)[]
        {
            ("x:\r\n", ReasonPart.Plain),
            ("1", ReasonPart.Number),
            (")", ReasonPart.Paren),
            (" a\r\n", ReasonPart.Plain),
            ("12", ReasonPart.Number),
            (")", ReasonPart.Paren),
            (" b", ReasonPart.Plain),
        };
        CollectionAssert.AreEqual(expected, ReasonText.Parts("x:\r\n1) a\r\n12) b").ToArray(), "each item's digits and its ) are their own runs");

        Assert.AreEqual(1, ReasonText.Parts("port 3389) closed").Count, "a four-digit number is not a list item");
    }
}
