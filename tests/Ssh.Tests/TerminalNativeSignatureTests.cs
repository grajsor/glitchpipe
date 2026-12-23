using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>
/// The terminal control's exports take and return C++ <c>bool</c>, one byte.
/// .NET marshals a <see cref="bool"/> as a four-byte Win32 BOOL unless told
/// otherwise, so an unmarked return reads three bytes of whatever was left in
/// the register: "no selection" came back true now and then, and the tab menu
/// offered Copy right after a connect. Every bool crossing into the control
/// must say it is one byte.
/// </summary>
[TestClass]
public sealed class TerminalNativeSignatureTests
{
    [TestMethod]
    public void Every_bool_to_the_terminal_control_is_one_byte()
    {
        MethodInfo[] imports = [.. typeof(TerminalNative)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)
            .Where(method => method.GetCustomAttribute<DllImportAttribute>() is not null)];
        Assert.IsTrue(imports.Length > 0, "TerminalNative has its imports");
        Assert.AreEqual(
            DllImportSearchPath.System32,
            typeof(TerminalNative).Assembly.GetCustomAttribute<DefaultDllImportSearchPathsAttribute>()?.Paths,
            "Windows' libraries come from System32, never from the exe's own folder");

        var wrong = new List<string>();
        foreach (MethodInfo method in imports)
        {
            if (method.ReturnType == typeof(bool) && !IsOneByte(method.ReturnParameter))
            {
                wrong.Add($"{method.Name} return");
            }

            foreach (ParameterInfo parameter in method.GetParameters())
            {
                if (parameter.ParameterType == typeof(bool) && !IsOneByte(parameter))
                {
                    wrong.Add($"{method.Name}({parameter.Name})");
                }
            }
        }

        Assert.AreEqual(string.Empty, string.Join(", ", wrong), "bools marshalled as a four-byte BOOL");
    }

    private static bool IsOneByte(ParameterInfo parameter) =>
        parameter.GetCustomAttribute<MarshalAsAttribute>() is { Value: UnmanagedType.I1 or UnmanagedType.U1 };
}
