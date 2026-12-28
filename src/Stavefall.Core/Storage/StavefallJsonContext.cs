using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stavefall.Core.Models;

namespace Stavefall.Core.Storage;

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(List<LibraryEntry>))]
[JsonSerializable(typeof(IReadOnlyList<LibraryEntry>))]
[JsonSerializable(typeof(List<PracticeRunResult>))]
[JsonSerializable(typeof(IReadOnlyList<PracticeRunResult>))]
[JsonSerializable(typeof(BarMistake))]
[JsonSerializable(typeof(Dictionary<int, HandAssignment>))]
[JsonSerializable(typeof(Dictionary<int, int>))]
[JsonSerializable(typeof(Dictionary<int, byte>))]
[JsonSerializable(typeof(IReadOnlyDictionary<int, byte>))]
[JsonSerializable(typeof(CompactFingeringSidecar))]
internal sealed partial class StavefallJsonContext : JsonSerializerContext
{
}

internal sealed record CompactFingeringSidecar(int V, int N, byte[] D);

/// <summary>Strict enum JSON converter matching string-enum wire format while rejecting undefined ints and numeric strings.</summary>
internal sealed class StrictEnumJsonConverter<TEnum> : JsonConverter<TEnum> where TEnum : struct, Enum
{
    public override TEnum Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int rawInt))
        {
            TEnum value = Unsafe.As<int, TEnum>(ref rawInt);
            return Enum.IsDefined(value) ? value : throw new JsonException($"Undefined {typeof(TEnum).Name} integer value: {rawInt}.");
        }
        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text)
        {
            ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
            if (trimmed.Length > 0 && !(char.IsAsciiDigit(trimmed[0]) || trimmed[0] is '-' or '+')
                && Enum.TryParse(trimmed, ignoreCase: true, out TEnum parsed) && Enum.IsDefined(parsed))
            {
                return parsed;
            }
        }
        throw new JsonException($"Invalid {typeof(TEnum).Name} token: {reader.TokenType}.");
    }

    public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
    {
        if (Enum.GetName(value) is { } name)
        {
            writer.WriteStringValue(name);
        }
        else
        {
            writer.WriteNumberValue(Unsafe.As<TEnum, int>(ref value));
        }
    }
}
