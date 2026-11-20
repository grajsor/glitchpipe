using Microsoft.VisualStudio.TestTools.UnitTesting;
using Ssh.App;

namespace Ssh.Tests;

[TestClass]
public sealed class SavedPasswordsTests
{
    [TestMethod]
    public void A_password_round_trips_through_credential_manager_and_is_forgotten()
    {
        // A unique prefix, deleted below: the user's own ssh: credentials are
        // never read or written.
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", $"ssh-test-{Guid.NewGuid():N}:");
        const string target = "bmr@nas.lan:2222";
        try
        {
            Assert.IsNull(SavedPasswords.Read(target));
            SavedPasswords.Write(target, "pa55 wörd");
            Assert.AreEqual("pa55 wörd", SavedPasswords.Read(target));

            var stillUsed = new SavedSession { Name = "nas", Host = "nas.lan", Port = 2222, User = "bmr", Auth = SavedSessionAuth.Password };
            SavedPasswords.ForgetUnused(target, [stillUsed]);
            Assert.IsTrue(SavedPasswords.Exists(target), "another password session still uses it");

            SavedPasswords.ForgetUnused(target, [stillUsed with { Auth = SavedSessionAuth.Key }]);
            Assert.IsFalse(SavedPasswords.Exists(target));
            SavedPasswords.Delete(target); // deleting twice is fine
        }
        finally
        {
            SavedPasswords.Delete(target);
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }

    [TestMethod]
    public void A_saved_password_follows_a_changed_target_and_goes_with_key_auth()
    {
        string? previous = Environment.GetEnvironmentVariable("SSH_CREDENTIAL_PREFIX");
        Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", $"ssh-test-{Guid.NewGuid():N}:");
        var original = new SavedSession { Name = "nas", Host = "nas.lan", Port = 22, User = "bmr", Auth = SavedSessionAuth.Password };
        SavedSession moved = original with { Port = 2222 };
        try
        {
            SavedPasswords.Write(original.Target, "secret");
            SavedPasswords.Follow(original, moved, [moved]);
            Assert.AreEqual("secret", SavedPasswords.Read(moved.Target), "the password moves with the target");
            Assert.IsNull(SavedPasswords.Read(original.Target), "and the old target is forgotten");

            SavedPasswords.Follow(moved, moved with { Auth = SavedSessionAuth.Key }, [moved with { Auth = SavedSessionAuth.Key }]);
            Assert.IsNull(SavedPasswords.Read(moved.Target), "key auth forgets it");
        }
        finally
        {
            SavedPasswords.Delete(original.Target);
            SavedPasswords.Delete(moved.Target);
            Environment.SetEnvironmentVariable("SSH_CREDENTIAL_PREFIX", previous);
        }
    }
}
