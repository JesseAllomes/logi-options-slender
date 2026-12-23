using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Slender.Engine;
using Slender.Engine.Ringer;

namespace Slender.RingerHost;

/// <summary>
/// Chrome/Edge native messaging for the 3CX ringer: one message in (4-byte little-endian length, then UTF-8 JSON), one reply out in the
/// same framing. Pure stream code so the tests drive it with memory streams. A message body is never logged.
/// </summary>
public static class NativeMessage
{
    /// <summary>Largest body accepted; the real message is about 50 bytes.</summary>
    public const int MaxBytes = 4096;

    /// <summary>Reads one framed message body. Null when the stream ends early or the announced length is zero or over <see cref="MaxBytes"/> (the body is then not read).</summary>
    public static byte[]? ReadFrame(Stream input)
    {
        try
        {
            Span<byte> header = stackalloc byte[4];
            input.ReadExactly(header);
            uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length is 0 or > MaxBytes) return null;
            var body = new byte[length];
            input.ReadExactly(body);
            return body;
        }
        catch (EndOfStreamException) { return null; }
    }

    /// <summary>
    /// The signal in {"event":"ring-start"|"ring-stop","source":"hid"|"notification"}. Null for anything else: bad JSON, another event
    /// or source, a missing or non-text field, or any extra property.
    /// </summary>
    public static RingSignal? Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 4 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            string? ev = null, source = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string name = reader.GetString()!;
                if (!reader.Read() || reader.TokenType != JsonTokenType.String) return null;
                string value = reader.GetString()!;
                if (name == "event" && ev is null) ev = value;
                else if (name == "source" && source is null) source = value;
                else return null;
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read()) return null; // nothing may follow the object
            bool start;
            if (ev == "ring-start") start = true;
            else if (ev == "ring-stop") start = false;
            else return null;
            if (source == "hid") return new RingSignal(start, RingerSignalSource.Headset);
            if (source == "notification") return new RingSignal(start, RingerSignalSource.Notification);
            return null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>True for {"event":"poll"} and nothing else: the extension asks whether a ring button was pressed.</summary>
    public static bool IsPoll(ReadOnlySpan<byte> json) =>
        ReadFields(json) is { Count: 1 } f && f.TryGetValue("event", out var ev) && ev as string == "poll";

    /// <summary>
    /// The report in {"event":"ring-result","command":"answer"|"reject","found":true|false}: whether the extension found the 3CX control and
    /// clicked it. Null for anything else, including extra properties.
    /// </summary>
    public static RingResult? ParseResult(ReadOnlySpan<byte> json)
    {
        if (ReadFields(json) is not { Count: 3 } f
            || f.GetValueOrDefault("event") as string != "ring-result"
            || f.GetValueOrDefault("found") is not bool found) return null;
        return (f.GetValueOrDefault("command") as string) switch
        {
            "answer" => new RingResult(RingCommand.Answer, found),
            "reject" => new RingResult(RingCommand.Reject, found),
            _ => null,
        };
    }

    /// <summary>
    /// The once-per-page-load {"event":"here","version":"1.2.0","headset":true|false}. Null for anything else, including extra properties
    /// and a version that is not digits and dots.
    /// </summary>
    public static ExtensionHello? ParseHello(ReadOnlySpan<byte> json) =>
        ReadFields(json) is { Count: 3 } f
        && f.GetValueOrDefault("event") as string == "here"
        && f.GetValueOrDefault("version") is string version && BuzzProtocol.IsExtensionVersion(version)
        && f.GetValueOrDefault("headset") is bool headset
            ? new ExtensionHello(version, headset) : null;

    /// <summary>A flat object of text and true/false values; null for bad JSON, any other value type or a repeated name.</summary>
    private static Dictionary<string, object>? ReadFields(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 4 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            var fields = new Dictionary<string, object>();
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string name = reader.GetString()!;
                if (!reader.Read()) return null;
                object value;
                if (reader.TokenType == JsonTokenType.String) value = reader.GetString()!;
                else if (reader.TokenType is JsonTokenType.True or JsonTokenType.False) value = reader.GetBoolean();
                else return null;
                if (!fields.TryAdd(name, value)) return null;
            }
            return reader.TokenType != JsonTokenType.EndObject || reader.Read() ? null : fields;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Writes {"ok":true} or {"ok":false}, framed; a poll's answer adds "state" (none, answer, reject or off).</summary>
    public static void WriteReply(Stream output, bool ok, string? state = null)
    {
        byte[] body = state is not null ? Encoding.UTF8.GetBytes($"{{\"ok\":{(ok ? "true" : "false")},\"state\":\"{state}\"}}")
            : ok ? "{\"ok\":true}"u8.ToArray() : "{\"ok\":false}"u8.ToArray();
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)body.Length);
        output.Write(header);
        output.Write(body);
        output.Flush();
    }
}
