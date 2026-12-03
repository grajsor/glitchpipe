using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Terminal.Wpf;

namespace Ssh.App;

/// <summary>The terminal cursor's shape (PLAN.md 5).</summary>
public enum CursorShape
{
    Block,
    Underline,
    Bar,
}

/// <summary>
/// The cursor's DECSCUSR sequence and the control's theme style: block 1/2,
/// underline 3/4, bar 5/6 for blinking/steady; reduced motion (Windows
/// animation effects off) always means steady.
/// </summary>
public static class CursorStyles
{
    public static string CursorSequence(CursorShape shape, bool blink, bool animations)
    {
        int steady = ((int)shape * 2) + 2;
        int code = blink && animations ? steady - 1 : steady;
        return $"\u001b[{code} q";
    }

    public static CursorStyle ThemeStyle(CursorShape shape, bool blink, bool animations) =>
        (shape, blink && animations) switch
        {
            (CursorShape.Block, true) => CursorStyle.BlinkingBlock,
            (CursorShape.Block, false) => CursorStyle.SteadyBlock,
            (CursorShape.Underline, true) => CursorStyle.BlinkingUnderline,
            (CursorShape.Underline, false) => CursorStyle.SteadyUnderline,
            (CursorShape.Bar, true) => CursorStyle.BlinkingBar,
            (CursorShape.Bar, false) => CursorStyle.SteadyBar,
            _ => CursorStyle.SteadyBlock,
        };
}

/// <summary>Reads an unknown or wrong-typed shape as the default, keeping the rest of the file.</summary>
public sealed class CursorShapeConverter : JsonConverter<CursorShape>
{
    public override CursorShape Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            string? text = reader.GetString();
            if (Enum.TryParse(text, ignoreCase: true, out CursorShape shape) && Enum.IsDefined(shape))
            {
                return shape;
            }
        }
        else if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int number) &&
                 Enum.IsDefined(typeof(CursorShape), number))
        {
            return (CursorShape)number;
        }

        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return CursorShape.Block;
    }

    public override void Write(Utf8JsonWriter writer, CursorShape value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value switch
        {
            CursorShape.Block => "block",
            CursorShape.Underline => "underline",
            _ => "bar",
        });
    }
}
