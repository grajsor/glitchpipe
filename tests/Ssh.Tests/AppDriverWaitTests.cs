using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Ssh.Tests;

/// <summary>Writes what the driver counted (SSH_ACCEPTANCE_UIA, SSH_ACCEPTANCE_TIME) when a run ends; no tests of its own.</summary>
[TestClass]
public static class AppDriverWaitTests
{
    [AssemblyCleanup]
    public static void WriteCounters()
    {
        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_UIA_FILE") is { Length: > 0 } path)
        {
            File.WriteAllText(path, AppDriver.UiaCounters);
        }

        if (Environment.GetEnvironmentVariable("SSH_ACCEPTANCE_TIME_FILE") is { Length: > 0 } timing)
        {
            File.WriteAllText(timing, AppDriver.TimeCounters);
        }
    }
}
