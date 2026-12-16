using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Unfold.Models;

// Keep the settings file readable by versions that stored three pin modes.
internal sealed class AutoPinConverter : JsonConverter<bool>
{
    private enum LegacyMode { HoverHold, ClickOrKey, Both }

    public override bool Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
        JsonSerializer.Deserialize<LegacyMode>(ref reader, options) != LegacyMode.ClickOrKey;

    public override void Write(Utf8JsonWriter writer, bool value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value ? nameof(LegacyMode.Both) : nameof(LegacyMode.ClickOrKey));
}
