using System.Reflection;
using System.Text.Json;
using Ssh.App;

namespace Ssh.Tests;

/// <summary>What the connection form's Save writes over a session that changed elsewhere (PLAN.md 3.1).</summary>
[TestClass]
public sealed class SessionMergeTests
{
    /// <summary>What Save keeps from the file: the form does not hold it.</summary>
    private static readonly string[] NotInTheForm =
        [nameof(SavedSession.Favorite), nameof(SavedSession.StartupOrder), nameof(SavedSession.StartupActive), nameof(SavedSession.Unknown)];

    /// <summary>What goes together (PLAN.md 3.1).</summary>
    private static readonly string[][] Groups =
    [
        [nameof(SavedSession.Host), nameof(SavedSession.Port)],
        [nameof(SavedSession.Proxy), nameof(SavedSession.Jump)],
        [nameof(SavedSession.User), nameof(SavedSession.AskUser)],
        [nameof(SavedSession.Auth), nameof(SavedSession.KeyPath)],
        [nameof(SavedSession.ForwardAgent), nameof(SavedSession.ForwardAllAgentKeys)],
    ];

    [TestMethod]
    public void Save_writes_what_was_changed_in_the_form_and_keeps_the_rest_of_the_file()
    {
        PropertyInfo[] fields = [.. typeof(SavedSession).GetProperties().Where(property => property.CanWrite)];
        Assert.IsTrue(fields.Length > 30, "the record's fields are found");
        var filled = new SavedSession { Name = "nas", Host = "nas.lan" };
        foreach (PropertyInfo field in fields)
        {
            SavedSession changed = Changed(filled, field);
            Assert.AreNotEqual(filled, changed, $"{field.Name}: the test changes it");

            // Changed elsewhere, not in the form. The name is always the form's:
            // a rename reaches the form. A changed protocol makes the whole form win.
            bool formWins = field.Name is nameof(SavedSession.Name) or nameof(SavedSession.Protocol);
            Assert.AreEqual(formWins ? filled : changed, SessionMerge.Merge(changed, filled, filled), $"{field.Name}: changed in the file only");

            // Changed in the form, not in the file.
            Assert.AreEqual(
                NotInTheForm.Contains(field.Name) ? filled : changed,
                SessionMerge.Merge(filled, filled, changed),
                $"{field.Name}: changed in the form only");
        }

        foreach (string[] group in Groups)
        {
            SavedSession form = Changed(filled, Field(group[0]));
            Assert.AreEqual(form, SessionMerge.Merge(Changed(filled, Field(group[1])), filled, form), $"{group[0]} takes {group[1]} along");
        }

        // The RDP settings are one, but for what a newer build wrote into them.
        SavedSession rdp = filled with { Protocol = SessionProtocol.Rdp };
        SavedSession inForm = rdp with { Rdp = new RdpSettings { Printers = false } };
        IReadOnlyDictionary<string, JsonElement> newer = Unknown();
        Assert.AreEqual(
            inForm with { Rdp = inForm.Rdp with { Unknown = newer } },
            SessionMerge.Merge(rdp with { Rdp = new RdpSettings { Drives = true, Unknown = newer } }, rdp, inForm));

        // Another protocol, in the form or in the file: the whole form, and still what only the file holds.
        SavedSession onDisk = filled with { Favorite = true, StartupOrder = 3, StartupActive = true, Colour = "red" };
        Assert.AreEqual(rdp with { Favorite = true, StartupOrder = 3, StartupActive = true }, SessionMerge.Merge(onDisk, filled, rdp));
        Assert.AreEqual(filled, SessionMerge.Merge(rdp with { Colour = "red" }, filled, filled));

        PropertyInfo Field(string name) => fields.Single(field => field.Name == name);
    }

    /// <summary>What an import leaves as it is here: the user's own, and what says which session it is (PLAN.md 4.3).</summary>
    private static readonly string[] NotFromAnImport =
    [
        nameof(SavedSession.Name), nameof(SavedSession.Folder), nameof(SavedSession.Colour), nameof(SavedSession.Startup), nameof(SavedSession.StartupOrder),
        nameof(SavedSession.StartupActive), nameof(SavedSession.Favorite), nameof(SavedSession.OwnWindow), nameof(SavedSession.Unknown),
        nameof(SavedSession.Host), nameof(SavedSession.Port), nameof(SavedSession.User), nameof(SavedSession.AskUser), nameof(SavedSession.Protocol),
    ];

    /// <summary>A new field is forgotten easily there, and nothing else would say so.</summary>
    [TestMethod]
    public void An_import_over_a_saved_session_takes_every_setting()
    {
        var mine = new SavedSession { Name = "nas", Host = "nas.lan", ForwardAgent = true };
        foreach (PropertyInfo field in typeof(SavedSession).GetProperties().Where(property => property.CanWrite))
        {
            Check(field.Name, Changed(mine, field), NotFromAnImport.Contains(field.Name));
        }

        foreach (PropertyInfo field in typeof(RdpSettings).GetProperties().Where(property => property.CanWrite))
        {
            Check($"rdp {field.Name}", mine with { Rdp = Changed(mine.Rdp, field) }, field.Name == nameof(RdpSettings.Unknown));
        }

        void Check(string name, SavedSession file, bool stays)
        {
            Assert.AreNotEqual(mine, file, $"{name}: the test changes it");
            SavedSession result = SessionImport.WithSettingsOf(mine, file, whole: true, out IReadOnlyList<string> differs);
            Assert.AreEqual(stays ? mine : file, result, $"{name}: {(stays ? "stays as it is here" : "is taken from the file")}");
            Assert.AreEqual(stays ? 0 : 1, differs.Count, $"{name}: what differs is {(stays ? "not said" : "said")}");
        }
    }

    /// <summary><paramref name="session"/> with another value in one field; a type not known here fails the test.</summary>
    private static SavedSession Changed(SavedSession session, PropertyInfo field) => Change(session, session with { }, field);

    private static RdpSettings Changed(RdpSettings settings, PropertyInfo field) => Change(settings, settings with { }, field);

    private static T Change<T>(T session, T changed, PropertyInfo field)
    {
        object? value = field.GetValue(session);
        field.SetValue(changed, field.PropertyType switch
        {
            Type type when type == typeof(string) => value + "x",
            Type type when type == typeof(int) => (int)value! + 1,
            Type type when type == typeof(bool) => !(bool)value!,
            Type type when type == typeof(int?) => 7,
            Type type when type == typeof(bool?) => true,
            Type type when type.IsEnum => Enum.GetValues(type).Cast<object>().First(other => !other.Equals(value)),
            Type type when type == typeof(RdpSettings) => new RdpSettings { Drives = true },
            Type type when type == typeof(IReadOnlyDictionary<string, JsonElement>) => Unknown(),
            _ => throw new NotSupportedException($"{field.Name} has a type this test does not change"),
        });
        return changed;
    }

    private static Dictionary<string, JsonElement> Unknown() => new() { ["newer"] = JsonSerializer.SerializeToElement(1) };
}
