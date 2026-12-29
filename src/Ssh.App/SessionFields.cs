using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ssh.App;

/// <summary>The field is left out of the file while it holds nothing: false, 0 or an empty text.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class OnlyWhenSetAttribute : Attribute;

/// <summary>
/// How <see cref="SavedSession"/> and its <see cref="RdpSettings"/> are written and read as JSON (PLAN.md 4.1): every
/// property that can be set, in the order they are declared. What holds for one field only stands here.
/// </summary>
internal static class SessionFields
{
    /// <summary>The file named no port; a real one is never negative.</summary>
    private const int NoPort = int.MinValue;

    public static void Describe(JsonTypeInfo type)
    {
        if (type.Type == typeof(RdpSettings))
        {
            _ = TakeNulls(type);
        }
        else if (type.Type == typeof(SavedSession))
        {
            type.CreateObject = () => new SavedSession { Port = NoPort };
            Dictionary<string, JsonPropertyInfo> fields = TakeNulls(type);
            JsonPropertyInfo Field(string property) => fields[property];

            // Written as null when off, as it always was.
            Func<object, object?> log = Field(nameof(SavedSession.Log)).Get!;
            Field(nameof(SavedSession.Log)).Get = owner => log(owner) is true ? true : null;

            Field(nameof(SavedSession.StartupOrder)).CustomConverter = new StartupOrderConverter();
            Field(nameof(SavedSession.StartupOrder)).ShouldSerialize = (owner, _) => owner is SavedSession { Startup: true, StartupOrder: > 0 };
            Field(nameof(SavedSession.Rdp)).ShouldSerialize = (owner, _) => owner is SavedSession { Protocol: SessionProtocol.Rdp };

            Action<object, object?> port = Field(nameof(SavedSession.Port)).Set!;
            Action<object, object?> terminal = Field(nameof(SavedSession.Terminal)).Set!;
            Action<object, object?> rdp = Field(nameof(SavedSession.Rdp)).Set!;
            type.OnDeserialized = owner =>
            {
                var session = (SavedSession)owner;
                bool isRdp = session.Protocol == SessionProtocol.Rdp;
                if (session.Port == NoPort)
                {
                    port(session, isRdp ? SavedSession.DefaultRdpPort : 22);
                }

                if (string.IsNullOrWhiteSpace(session.Terminal))
                {
                    terminal(session, TerminalTypes.Default);
                }

                if (!isRdp)
                {
                    rdp(session, new RdpSettings());
                }
            };
        }
    }

    /// <summary>
    /// A null in the file is the property's default. Properties without a setter go: a newer build's field of that name
    /// is then unknown, and kept. Returns the fields by their property's name. Of the attributes on a property only
    /// <see cref="OnlyWhenSetAttribute"/> and a name count, and the former is only for one whose default is nothing.
    /// </summary>
    private static Dictionary<string, JsonPropertyInfo> TakeNulls(JsonTypeInfo type)
    {
        Dictionary<string, JsonPropertyInfo> fields = [];
        object blank = type.CreateObject!();
        for (int index = type.Properties.Count - 1; index >= 0; index--)
        {
            JsonPropertyInfo property = type.Properties[index];
            if (property.IsExtensionData)
            {
                continue;
            }

            if (property is not { Get: { } get, Set: { } set, AttributeProvider: System.Reflection.PropertyInfo declared })
            {
                type.Properties.RemoveAt(index);
                continue;
            }

            // A null is refused for a plain int or bool before Set is asked, so the file's side is an int? or bool?.
            Type value = property.PropertyType;
            JsonPropertyInfo field = type.CreateJsonPropertyInfo(
                value.IsValueType && Nullable.GetUnderlyingType(value) is null ? typeof(Nullable<>).MakeGenericType(value) : value,
                property.Name);
            field.AttributeProvider = declared;
            field.Get = get;
            object? usual = get(blank);
            field.Set = (owner, given) => set(owner, given ?? usual);
            if (declared.IsDefined(typeof(OnlyWhenSetAttribute), inherit: false))
            {
                field.ShouldSerialize = (_, given) => given is not (null or false or 0 or "");
            }

            type.Properties[index] = field;
            fields.Add(declared.Name, field);
        }

        return fields;
    }
}
