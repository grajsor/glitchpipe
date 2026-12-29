using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Ssh.App;

/// <summary>The field is left out of the file while it holds nothing: false, 0 or an empty text.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class OnlyWhenSetAttribute : Attribute;

/// <summary>
/// How <see cref="SavedSession"/> and its <see cref="RdpSettings"/> are written and read as JSON (PLAN.md 4.1): every
/// property they declare, in that order. What holds for one field only stands here.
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
            Dictionary<string, JsonPropertyInfo> fields = TakeNulls(type);
            JsonPropertyInfo Field(string property) => fields[property];

            // Written as null when off, as it always was.
            Func<object, object?> log = Field(nameof(SavedSession.Log)).Get!;
            Field(nameof(SavedSession.Log)).Get = owner => log(owner) is true ? true : null;

            Field(nameof(SavedSession.StartupOrder)).CustomConverter = new StartupOrderConverter();
            Field(nameof(SavedSession.StartupOrder)).ShouldSerialize = (owner, _) => owner is SavedSession { Startup: true, StartupOrder: > 0 };
            Field(nameof(SavedSession.Rdp)).ShouldSerialize = (owner, _) => owner is SavedSession { Protocol: SessionProtocol.Rdp };

            type.CreateObject = () => new SavedSession { Port = NoPort };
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

    /// <summary>A null in the file leaves the property's default. Returns the fields by their property's name.</summary>
    private static Dictionary<string, JsonPropertyInfo> TakeNulls(JsonTypeInfo type)
    {
        Dictionary<string, JsonPropertyInfo> fields = [];
        for (int index = 0; index < type.Properties.Count; index++)
        {
            JsonPropertyInfo property = type.Properties[index];
            if (property.IsExtensionData || property is not { Get: { } get, Set: { } set, AttributeProvider: System.Reflection.PropertyInfo declared })
            {
                continue;
            }

            // A null is refused for a plain int or bool before Set is asked, so the file's side is an int? or bool?.
            Type value = property.PropertyType;
            JsonPropertyInfo field = type.CreateJsonPropertyInfo(
                value.IsValueType && Nullable.GetUnderlyingType(value) is null ? typeof(Nullable<>).MakeGenericType(value) : value,
                property.Name);
            field.AttributeProvider = declared;
            field.Get = get;
            field.Set = (owner, given) =>
            {
                if (given is not null)
                {
                    set(owner, given);
                }
            };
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
