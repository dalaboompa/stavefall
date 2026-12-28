using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Stavefall.Core.Fingering;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;
using Stavefall.Core.Notation;

namespace Stavefall.Core.Storage;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    Converters = [typeof(AppSettingsJsonConverter)])]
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
internal sealed partial class StavefallJsonContext : JsonSerializerContext
{
}

/// <summary>Custom converter preserving non-zero defaults during partial JSON deserialization.</summary>
internal sealed class AppSettingsJsonConverter : JsonConverter<AppSettings>
{
    public override AppSettings Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("Expected JSON object for AppSettings.");
        }
        var d = new AppSettings();
        string? lastIn = d.LastInputDeviceName, lastOut = d.LastOutputDeviceName;
        string theme = d.Theme, rightColor = d.RightHandColor, leftColor = d.LeftHandColor;
        MidiOutputMode outputMode = d.OutputMode;
        double latency = d.LatencyOffsetMs, fallSpeed = d.FallSpeed;
        int perfect = d.PerfectMs, good = d.GoodMs, ok = d.OkMs, split = d.SplitPoint;
        bool showNames = d.ShowNoteNames;
        QuantizationGrid grid = d.QuantizationGrid;
        PracticeViewMode viewMode = d.ViewMode;
        PracticeMode practiceMode = d.PracticeMode;
        bool showAllPracticeControls = d.ShowAllPracticeControls;
        int textScalePercent = d.TextScalePercent;
        bool starterSongsOffered = d.StarterSongsOffered;
        bool midiThruEnabled = d.MidiThruEnabled;
        string? languageTag = d.LanguageTag;
        PlayModeStartReadiness playModeStartReadiness = d.PlayModeStartReadiness;
        int playModeCountdownSeconds = d.PlayModeCountdownSeconds;
        LibrarySortOrder librarySortOrder = d.LibrarySortOrder;
        bool showFingerings = d.ShowFingerings;
        HandSize defaultHandSize = d.DefaultHandSize;
        int defaultAutoFingeringDepth = d.DefaultAutoFingeringDepth;
        bool hasSeenAutoFingeringTip = d.HasSeenAutoFingeringTip;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                return new AppSettings
                {
                    LastInputDeviceName = lastIn,
                    LastOutputDeviceName = lastOut,
                    OutputMode = outputMode,
                    LatencyOffsetMs = latency,
                    PerfectMs = perfect,
                    GoodMs = good,
                    OkMs = ok,
                    SplitPoint = split,
                    Theme = theme,
                    FallSpeed = fallSpeed,
                    ShowNoteNames = showNames,
                    RightHandColor = rightColor,
                    LeftHandColor = leftColor,
                    QuantizationGrid = grid,
                    ViewMode = viewMode,
                    PracticeMode = practiceMode,
                    ShowAllPracticeControls = showAllPracticeControls,
                    TextScalePercent = textScalePercent,
                    StarterSongsOffered = starterSongsOffered,
                    MidiThruEnabled = midiThruEnabled,
                    LanguageTag = languageTag,
                    PlayModeStartReadiness = playModeStartReadiness,
                    PlayModeCountdownSeconds = playModeCountdownSeconds,
                    LibrarySortOrder = librarySortOrder,
                    ShowFingerings = showFingerings,
                    DefaultHandSize = defaultHandSize,
                    DefaultAutoFingeringDepth = defaultAutoFingeringDepth,
                    HasSeenAutoFingeringTip = hasSeenAutoFingeringTip
                };
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("Expected property name while reading AppSettings.");
            }
            if (reader.ValueTextEquals("lastInputDeviceName"u8))
            {
                ReadNext(ref reader);
                lastIn = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("lastOutputDeviceName"u8))
            {
                ReadNext(ref reader);
                lastOut = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("outputMode"u8))
            {
                ReadNext(ref reader);
                outputMode = ReadEnum<MidiOutputMode>(ref reader);
            }
            else if (reader.ValueTextEquals("latencyOffsetMs"u8))
            {
                ReadNext(ref reader);
                latency = ReadDouble(ref reader);
            }
            else if (reader.ValueTextEquals("perfectMs"u8))
            {
                ReadNext(ref reader);
                perfect = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("goodMs"u8))
            {
                ReadNext(ref reader);
                good = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("okMs"u8))
            {
                ReadNext(ref reader);
                ok = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("splitPoint"u8))
            {
                ReadNext(ref reader);
                split = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("theme"u8))
            {
                ReadNext(ref reader);
                theme = ReadNullableString(ref reader) ?? d.Theme;
            }
            else if (reader.ValueTextEquals("fallSpeed"u8))
            {
                ReadNext(ref reader);
                fallSpeed = ReadDouble(ref reader);
            }
            else if (reader.ValueTextEquals("showNoteNames"u8))
            {
                ReadNext(ref reader);
                showNames = ReadBoolean(ref reader);
            }
            else if (reader.ValueTextEquals("rightHandColor"u8))
            {
                ReadNext(ref reader);
                rightColor = ReadNullableString(ref reader) ?? d.RightHandColor;
            }
            else if (reader.ValueTextEquals("leftHandColor"u8))
            {
                ReadNext(ref reader);
                leftColor = ReadNullableString(ref reader) ?? d.LeftHandColor;
            }
            else if (reader.ValueTextEquals("quantizationGrid"u8))
            {
                ReadNext(ref reader);
                grid = ReadEnum<QuantizationGrid>(ref reader);
            }
            else if (reader.ValueTextEquals("viewMode"u8))
            {
                ReadNext(ref reader);
                viewMode = ReadEnum<PracticeViewMode>(ref reader);
            }
            else if (reader.ValueTextEquals("practiceMode"u8))
            {
                ReadNext(ref reader);
                practiceMode = ReadEnum<PracticeMode>(ref reader);
            }
            else if (reader.ValueTextEquals("showAllPracticeControls"u8))
            {
                ReadNext(ref reader);
                showAllPracticeControls = ReadBoolean(ref reader);
            }
            else if (reader.ValueTextEquals("textScalePercent"u8))
            {
                ReadNext(ref reader);
                textScalePercent = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("starterSongsOffered"u8))
            {
                ReadNext(ref reader);
                starterSongsOffered = ReadBoolean(ref reader);
            }
            else if (reader.ValueTextEquals("midiThruEnabled"u8))
            {
                ReadNext(ref reader);
                midiThruEnabled = ReadBoolean(ref reader);
            }
            else if (reader.ValueTextEquals("languageTag"u8))
            {
                ReadNext(ref reader);
                languageTag = ReadNullableString(ref reader);
            }
            else if (reader.ValueTextEquals("playModeStartReadiness"u8))
            {
                ReadNext(ref reader);
                playModeStartReadiness = ReadEnum<PlayModeStartReadiness>(ref reader);
            }
            else if (reader.ValueTextEquals("playModeCountdownSeconds"u8))
            {
                ReadNext(ref reader);
                playModeCountdownSeconds = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("librarySortOrder"u8))
            {
                ReadNext(ref reader);
                librarySortOrder = ReadEnum<LibrarySortOrder>(ref reader);
            }
            else if (reader.ValueTextEquals("showFingerings"u8))
            {
                ReadNext(ref reader);
                showFingerings = ReadBoolean(ref reader);
            }
            else if (reader.ValueTextEquals("defaultHandSize"u8))
            {
                ReadNext(ref reader);
                defaultHandSize = ReadEnum<HandSize>(ref reader);
            }
            else if (reader.ValueTextEquals("defaultAutoFingeringDepth"u8))
            {
                ReadNext(ref reader);
                defaultAutoFingeringDepth = ReadInt32(ref reader);
            }
            else if (reader.ValueTextEquals("hasSeenAutoFingeringTip"u8))
            {
                ReadNext(ref reader);
                hasSeenAutoFingeringTip = ReadBoolean(ref reader);
            }
            else
            {
                ReadNext(ref reader);
                reader.Skip();
            }
        }

        throw new JsonException("Unexpected end of JSON while reading AppSettings.");
    }

    public override void Write(Utf8JsonWriter writer, AppSettings value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("lastInputDeviceName"u8, value.LastInputDeviceName);
        writer.WriteString("lastOutputDeviceName"u8, value.LastOutputDeviceName);
        WriteEnum(writer, "outputMode"u8, value.OutputMode);
        writer.WriteNumber("latencyOffsetMs"u8, value.LatencyOffsetMs);
        writer.WriteNumber("perfectMs"u8, value.PerfectMs);
        writer.WriteNumber("goodMs"u8, value.GoodMs);
        writer.WriteNumber("okMs"u8, value.OkMs);
        writer.WriteNumber("splitPoint"u8, value.SplitPoint);
        writer.WriteString("theme"u8, value.Theme);
        writer.WriteNumber("fallSpeed"u8, value.FallSpeed);
        writer.WriteBoolean("showNoteNames"u8, value.ShowNoteNames);
        writer.WriteString("rightHandColor"u8, value.RightHandColor);
        writer.WriteString("leftHandColor"u8, value.LeftHandColor);
        WriteEnum(writer, "quantizationGrid"u8, value.QuantizationGrid);
        WriteEnum(writer, "viewMode"u8, value.ViewMode);
        WriteEnum(writer, "practiceMode"u8, value.PracticeMode);
        writer.WriteBoolean("showAllPracticeControls"u8, value.ShowAllPracticeControls);
        writer.WriteNumber("textScalePercent"u8, value.TextScalePercent);
        writer.WriteBoolean("starterSongsOffered"u8, value.StarterSongsOffered);
        writer.WriteBoolean("midiThruEnabled"u8, value.MidiThruEnabled);
        writer.WriteString("languageTag"u8, value.LanguageTag);
        WriteEnum(writer, "playModeStartReadiness"u8, value.PlayModeStartReadiness);
        writer.WriteNumber("playModeCountdownSeconds"u8, value.PlayModeCountdownSeconds);
        WriteEnum(writer, "librarySortOrder"u8, value.LibrarySortOrder);
        writer.WriteBoolean("showFingerings"u8, value.ShowFingerings);
        WriteEnum(writer, "defaultHandSize"u8, value.DefaultHandSize);
        writer.WriteNumber("defaultAutoFingeringDepth"u8, value.DefaultAutoFingeringDepth);
        writer.WriteBoolean("hasSeenAutoFingeringTip"u8, value.HasSeenAutoFingeringTip);
        writer.WriteEndObject();
    }

    private static void ReadNext(ref Utf8JsonReader reader)
    {
        if (!reader.Read())
        {
            throw new JsonException("Unexpected end of JSON while reading AppSettings property value.");
        }
    }
    private static string? ReadNullableString(ref Utf8JsonReader reader) => reader.TokenType switch { JsonTokenType.Null => null, JsonTokenType.String => reader.GetString(), _ => throw new JsonException($"Expected string or null, got {reader.TokenType}.") };
    private static int ReadInt32(ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int v) ? v : throw new JsonException($"Expected 32-bit integer, got {reader.TokenType}.");
    private static double ReadDouble(ref Utf8JsonReader reader) => reader.TokenType == JsonTokenType.Number && reader.TryGetDouble(out double v) ? v : throw new JsonException($"Expected number, got {reader.TokenType}.");
    private static bool ReadBoolean(ref Utf8JsonReader reader) => reader.TokenType switch { JsonTokenType.True => true, JsonTokenType.False => false, _ => throw new JsonException($"Expected boolean, got {reader.TokenType}.") };

    private static TEnum ReadEnum<TEnum>(ref Utf8JsonReader reader) where TEnum : struct, Enum
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int rawInt))
        {
            TEnum value = Unsafe.As<int, TEnum>(ref rawInt);
            return Enum.IsDefined(value) ? value : throw new JsonException($"Undefined {typeof(TEnum).Name} integer value: {rawInt}.");
        }

        if (reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 } text && !(char.IsAsciiDigit(text[0]) || text[0] is '-' or '+') && Enum.TryParse(text, true, out TEnum parsed) && Enum.IsDefined(parsed))
        {
            return parsed;
        }

        throw new JsonException($"Invalid {typeof(TEnum).Name} token: {reader.TokenType}.");
    }

    private static void WriteEnum<TEnum>(Utf8JsonWriter writer, ReadOnlySpan<byte> prop, TEnum value) where TEnum : struct, Enum
    {
        if (Enum.GetName(value) is { } name)
        {
            writer.WriteString(prop, name);
        }
        else
        {
            writer.WriteNumber(prop, Unsafe.As<TEnum, int>(ref value));
        }
    }
}
