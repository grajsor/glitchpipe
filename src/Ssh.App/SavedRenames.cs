using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ssh.App;

/// <summary>The rename window's fields under a name (PLAN.md 7.1).</summary>
public sealed record SavedRename(string Name, RenameFields Fields);

/// <summary>settings.json's <c>renames</c>, by name; equal when they hold the same.</summary>
public sealed class SavedRenames : List<SavedRename>, IEquatable<SavedRenames>
{
    public const int Most = 50;
    public const int MaxName = 40;

    /// <summary>The longest a field may be: as long as a file name can be.</summary>
    public const int MaxField = 255;

    /// <summary>
    /// The limit for all of them together: settings.json is not read above 256 KB, and a character can take six bytes
    /// there.
    /// </summary>
    private const int MaxCharacters = 16_000;

    public SavedRenames()
    {
    }

    /// <summary>Entries that break the rules are left out, so nothing here ever keeps settings.json from being read.</summary>
    public SavedRenames(IEnumerable<SavedRename> renames)
    {
        ArgumentNullException.ThrowIfNull(renames);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int characters = 0;
        foreach (SavedRename rename in renames)
        {
            if (Count < Most && IsName(rename.Name) && Texts(rename.Fields).All(text => text.Length <= MaxField) &&
                characters + Length(rename) <= MaxCharacters && names.Add(rename.Name))
            {
                characters += Length(rename);
                Add(rename);
            }
        }

        Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A copy with this one added, in place of one of the same name; null and <paramref name="problem"/> when it cannot
    /// be.
    /// </summary>
    public SavedRenames? With(SavedRename rename, out string problem)
    {
        ArgumentNullException.ThrowIfNull(rename);
        SavedRenames others = Without(rename.Name);
        problem = !IsName(rename.Name) ? $"a name is 1 to {MaxName} characters"
            : others.Count >= Most ? $"at most {Most} can be saved"
            : Texts(rename.Fields).Any(text => text.Length > MaxField) ? $"a field is over {MaxField} characters"
            : others.Sum(Length) + Length(rename) > MaxCharacters ? "no room for more"
            : string.Empty;
        return problem.Length > 0 ? null : new SavedRenames(others.Append(rename));
    }

    public SavedRenames Without(string name) =>
        new(this.Where(rename => !string.Equals(rename.Name, name, StringComparison.OrdinalIgnoreCase)));

    public bool Equals(SavedRenames? other) => other is not null && this.SequenceEqual(other);

    public override bool Equals(object? obj) => obj is SavedRenames other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (SavedRename rename in this)
        {
            hash.Add(rename);
        }

        return hash.ToHashCode();
    }

    private static bool IsName(string name) =>
        name.Length is > 0 and <= MaxName && name == name.Trim() && !name.Any(char.IsControl);

    private static int Length(SavedRename rename) => rename.Name.Length + Texts(rename.Fields).Sum(text => text.Length);

    private static string[] Texts(RenameFields fields) =>
        [fields.Name, fields.Ending, fields.Start, fields.Step, fields.Digits, fields.Search, fields.Replace];
}

/// <summary>Keeps what it can read of <c>renames</c>, so the other settings still load.</summary>
internal sealed class SavedRenamesConverter : JsonConverter<SavedRenames>
{
    public override bool HandleNull => true;

    public override SavedRenames Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument value = JsonDocument.ParseValue(ref reader);
        return value.RootElement.ValueKind == JsonValueKind.Array
            ? new SavedRenames(value.RootElement.EnumerateArray().Select(ReadOne).OfType<SavedRename>())
            : [];
    }

    public override void Write(Utf8JsonWriter writer, SavedRenames value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartArray();
        foreach ((string name, RenameFields fields) in value)
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("newName", fields.Name);
            writer.WriteString("ending", fields.Ending);
            writer.WriteString("start", fields.Start);
            writer.WriteString("step", fields.Step);
            writer.WriteString("digits", fields.Digits);
            writer.WriteString("search", fields.Search);
            writer.WriteString("replace", fields.Replace);
            writer.WriteBoolean("expression", fields.Expression);
            writer.WriteBoolean("onlyFirst", fields.OnlyFirst);
            writer.WriteBoolean("matchCase", fields.MatchCase);
            writer.WriteBoolean("inEnding", fields.InEnding);
            writer.WriteString("letters", JsonNamingPolicy.CamelCase.ConvertName(fields.Letters.ToString()));
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static SavedRename? ReadOne(JsonElement item)
    {
        try
        {
            return item.ValueKind == JsonValueKind.Object ? ReadFields(item) : null;
        }
        catch (InvalidOperationException)
        {
            // Half a character, written as \uD83D alone: JSON takes it and .NET does not.
            return null;
        }
    }

    private static SavedRename ReadFields(JsonElement item)
    {
        var first = new RenameFields();
        string Text(string name, string without) =>
            item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : without;
        bool Box(string name, bool without) =>
            item.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : without;
        string letters = Text("letters", string.Empty);
        return new SavedRename(
            Text("name", string.Empty),
            new RenameFields
            {
                Name = Text("newName", first.Name),
                Ending = Text("ending", first.Ending),
                Start = Text("start", first.Start),
                Step = Text("step", first.Step),
                Digits = Text("digits", first.Digits),
                Search = Text("search", first.Search),
                Replace = Text("replace", first.Replace),
                Expression = Box("expression", first.Expression),
                OnlyFirst = Box("onlyFirst", first.OnlyFirst),
                MatchCase = Box("matchCase", first.MatchCase),
                InEnding = Box("inEnding", first.InEnding),
                Letters = Enum.GetValues<RenameLetters>().FirstOrDefault(
                    choice => string.Equals(choice.ToString(), letters, StringComparison.OrdinalIgnoreCase)),
            });
    }
}
