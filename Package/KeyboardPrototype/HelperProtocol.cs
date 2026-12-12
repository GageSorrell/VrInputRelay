using System.Text;
using System.Text.Json;

/// <summary>
/// Newline-delimited JSON protocol spoken by the helper in <c>--service</c> mode.
/// Commands arrive on stdin and responses and events leave on stdout, one UTF-8 JSON object per line.
/// This file has no WinRT dependency so the automated harness can exercise framing and parsing.
/// </summary>
internal static class HelperProtocol
{
    internal const int Version = 1;
    internal const int MaxLineLength = 64 * 1024;
    // Share the lock with helpers from previous releases.
    internal const string ProviderLockName = @"Global\QuestInputForwarder.Provider";

    internal static readonly string[] Commands =
    [
        "status",
        "devices.list",
        "device.select",
        "device.unpair",
        "advertising.start",
        "advertising.stop",
        "pairing.start",
        "pairing.stop",
        "session.start",
        "session.stop",
        "key.test",
        "shutdown",
    ];

    /// <summary>Parses one command line. Error messages never echo the line, which could hold sensitive text.</summary>
    internal static HelperParseResult Parse(string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 4 });
        }
        catch (JsonException)
        {
            return HelperParseResult.Fail(null, "MalformedCommand", "The command line is not valid JSON.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return HelperParseResult.Fail(null, "MalformedCommand", "A command must be a JSON object.");
            // TryGetInt64 throws for non-numbers, so check the kind first.
            if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.Number ||
                !idElement.TryGetInt64(out long id) || id < 1 || id > 9007199254740991)
                return HelperParseResult.Fail(null, "MalformedCommand", "A command needs a positive integer id.");

            string? name = null;
            string? deviceId = null;
            bool? discoverable = null;
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "id":
                        break;
                    case "command" when property.Value.ValueKind == JsonValueKind.String:
                        name = property.Value.GetString();
                        break;
                    case "deviceId" when property.Value.ValueKind == JsonValueKind.String:
                        deviceId = property.Value.GetString();
                        break;
                    case "discoverable" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                        discoverable = property.Value.GetBoolean();
                        break;
                    default:
                        return HelperParseResult.Fail(id, "InvalidCommand", "The command has an unexpected or mistyped field.");
                }
            }

            if (name is null)
                return HelperParseResult.Fail(id, "InvalidCommand", "The command field is required.");
            if (!Commands.Contains(name))
                return HelperParseResult.Fail(id, "UnknownCommand", "The helper does not support this command.");
            bool needsDevice = name is "device.select" or "device.unpair";
            if (needsDevice != (deviceId is not null) || (needsDevice && deviceId!.Length == 0))
                return HelperParseResult.Fail(id, "InvalidCommand", needsDevice
                    ? "This command needs a non-empty deviceId."
                    : "Only device commands accept deviceId.");
            if (discoverable is not null && name != "advertising.start")
                return HelperParseResult.Fail(id, "InvalidCommand", "Only advertising.start accepts discoverable.");

            return HelperParseResult.Ok(new HelperCommand(id, name, deviceId, discoverable ?? true));
        }
    }
}

internal sealed record HelperCommand(long Id, string Name, string? DeviceId, bool Discoverable);

internal sealed record HelperParseResult(HelperCommand? Command, long? Id, string? Code, string? Message)
{
    internal static HelperParseResult Ok(HelperCommand command) => new(command, command.Id, null, null);
    internal static HelperParseResult Fail(long? id, string code, string message) => new(null, id, code, message);
}

/// <summary>A command failure reported to the parent as a typed error code.</summary>
internal sealed class HelperCommandException(string code, string message, Exception? inner = null)
    : Exception(message, inner)
{
    internal string Code { get; } = code;
}

internal readonly record struct HelperLine(string? Text, bool TooLong);

/// <summary>Reads newline-terminated lines without buffering more than a fixed number of characters.</summary>
internal sealed class BoundedLineReader(TextReader reader, int maxLength = HelperProtocol.MaxLineLength)
{
    private readonly char[] buffer = new char[4096];
    private readonly StringBuilder line = new();
    private int offset;
    private int count;

    /// <summary>Returns the next line, a too-long marker for an oversized line, or null at end of input.</summary>
    internal async Task<HelperLine?> ReadAsync(CancellationToken cancellation)
    {
        line.Clear();
        bool tooLong = false;
        bool any = false;
        while (true)
        {
            if (offset == count)
            {
                count = await reader.ReadAsync(buffer.AsMemory(), cancellation);
                offset = 0;
                if (count == 0)
                {
                    // A final unterminated line is incomplete and is discarded rather than executed.
                    return any && tooLong ? new HelperLine(null, true) : null;
                }
            }

            any = true;
            int newline = Array.IndexOf(buffer, '\n', offset, count - offset);
            int end = newline < 0 ? count : newline;
            if (!tooLong)
            {
                if (line.Length + end - offset > maxLength)
                {
                    tooLong = true;
                    line.Clear();
                }
                else
                {
                    line.Append(buffer, offset, end - offset);
                }
            }

            if (newline < 0)
            {
                offset = count;
                continue;
            }

            offset = newline + 1;
            if (tooLong)
                return new HelperLine(null, true);
            if (line.Length > 0 && line[^1] == '\r')
                line.Length--;
            return new HelperLine(line.ToString(), false);
        }
    }
}

/// <summary>Serializes protocol messages and writes each as one line. Safe to call from WinRT callbacks.</summary>
internal sealed class ProtocolWriter(Stream output)
{
    private readonly object gate = new();

    internal void Event(string name, Action<Utf8JsonWriter>? body = null) => Write(writer =>
    {
        writer.WriteString("type", "event");
        writer.WriteString("event", name);
        body?.Invoke(writer);
    });

    internal void Success(long id, Action<Utf8JsonWriter>? result = null) => Write(writer =>
    {
        writer.WriteString("type", "response");
        writer.WriteNumber("id", id);
        writer.WriteBoolean("ok", true);
        writer.WriteStartObject("result");
        result?.Invoke(writer);
        writer.WriteEndObject();
    });

    internal void Failure(long id, string code, string message) => Write(writer =>
    {
        writer.WriteString("type", "response");
        writer.WriteNumber("id", id);
        writer.WriteBoolean("ok", false);
        writer.WriteStartObject("error");
        writer.WriteString("code", code);
        writer.WriteString("message", message);
        writer.WriteEndObject();
    });

    private void Write(Action<Utf8JsonWriter> body)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }
        buffer.WriteByte((byte)'\n');
        lock (gate)
        {
            try
            {
                output.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
                output.Flush();
            }
            catch (IOException)
            {
                // The parent closed stdout; shutdown follows from stdin EOF or the parent watch.
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
