using System.Text;
using System.Text.Json;

/// <summary>Checks command parsing, line framing, and response serialization for the helper protocol.</summary>
internal static class HelperProtocolChecks
{
    private const string Secret = "hunter2-typed-on-the-keyboard";

    internal static async Task RunAsync()
    {
        var select = HelperProtocol.Parse("""{"id":3,"command":"device.select","deviceId":"BluetoothLE#quest"}""");
        Check(select.Command == new HelperCommand(3, "device.select", "BluetoothLE#quest", true), "Parse device.select");
        var advertise = HelperProtocol.Parse("""{"command":"advertising.start","discoverable":false,"id":9}""");
        Check(advertise.Command is { Name: "advertising.start", Discoverable: false }, "Parse advertising.start in any field order");
        Check(HelperProtocol.Parse("""{"id":1,"command":"advertising.start"}""").Command?.Discoverable == true,
            "advertising.start defaults to discoverable");

        Rejected($"{{\"oops\": {Secret}", null, "MalformedCommand", "Invalid JSON");
        Rejected("[1,2,3]", null, "MalformedCommand", "Non-object command");
        Rejected("""{"command":"status"}""", null, "MalformedCommand", "Missing id");
        Rejected("""{"id":0,"command":"status"}""", null, "MalformedCommand", "Zero id");
        Rejected("""{"id":1.5,"command":"status"}""", null, "MalformedCommand", "Fractional id");
        Rejected("""{"id":"1","command":"status"}""", null, "MalformedCommand", "String id");
        Rejected("""{"id":4}""", 4, "InvalidCommand", "Missing command");
        Rejected($$"""{"id":5,"command":"status","keys":"{{Secret}}"}""", 5, "InvalidCommand", "Unexpected field");
        Rejected("""{"id":6,"command":7}""", 6, "InvalidCommand", "Mistyped command");
        Rejected("""{"id":7,"command":"capture.everything"}""", 7, "UnknownCommand", "Unknown command");
        Rejected("""{"id":8,"command":"device.select"}""", 8, "InvalidCommand", "Missing deviceId");
        Rejected("""{"id":9,"command":"device.select","deviceId":""}""", 9, "InvalidCommand", "Empty deviceId");
        Rejected("""{"id":10,"command":"status","deviceId":"x"}""", 10, "InvalidCommand", "deviceId on another command");
        Rejected("""{"id":11,"command":"session.start","discoverable":true}""", 11, "InvalidCommand",
            "discoverable on another command");
        Rejected("""{"id":12,"command":"status","nested":{"a":{"b":{"c":{"d":1}}}}}""", null, "MalformedCommand",
            "Excessive nesting");

        await CheckLinesAsync();
        CheckWriter();
        Console.WriteLine("Helper protocol checks passed.");
    }

    private static async Task CheckLinesAsync()
    {
        var reader = new BoundedLineReader(new StringReader("first\r\n\nsecond\n" + new string('x', 40) + "\nthird\npartial"), 16);
        Check(await reader.ReadAsync(CancellationToken.None) == new HelperLine("first", false), "CRLF line");
        Check(await reader.ReadAsync(CancellationToken.None) == new HelperLine("", false), "Empty line");
        Check(await reader.ReadAsync(CancellationToken.None) == new HelperLine("second", false), "LF line");
        Check(await reader.ReadAsync(CancellationToken.None) == new HelperLine(null, true), "Oversized line is reported, not returned");
        Check(await reader.ReadAsync(CancellationToken.None) == new HelperLine("third", false), "Reading resumes after an oversized line");
        Check(await reader.ReadAsync(CancellationToken.None) is null, "An unterminated final line is discarded");
        Check(await reader.ReadAsync(CancellationToken.None) is null, "End of input stays at end");

        var endless = new BoundedLineReader(new StringReader(new string('y', 100_000)), 16);
        Check(await endless.ReadAsync(CancellationToken.None) == new HelperLine(null, true),
            "An oversized line without a newline is reported at end of input");

        var exact = new BoundedLineReader(new StringReader(new string('z', 16) + "\n"), 16);
        Check((await exact.ReadAsync(CancellationToken.None))?.Text?.Length == 16, "A line at the limit is accepted");
    }

    private static void CheckWriter()
    {
        using var output = new MemoryStream();
        var writer = new ProtocolWriter(output);
        writer.Success(1, json => json.WriteString("deviceId", "line\nbreak"));
        writer.Failure(2, "NotReady", "Not ready.");
        writer.Event("state", json => json.WriteString("reason", "selection"));
        Parallel.For(0, 200, index => writer.Event("state", json => json.WriteNumber("index", index)));

        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n');
        Check(lines[^1] == "" && lines.Length == 204, "Each message is exactly one newline-terminated line");
        foreach (string line in lines[..^1])
            JsonDocument.Parse(line).Dispose();
        Check(lines[0] == """{"type":"response","id":1,"ok":true,"result":{"deviceId":"line\nbreak"}}""", "Success shape");
        Check(lines[1] == """{"type":"response","id":2,"ok":false,"error":{"code":"NotReady","message":"Not ready."}}""",
            "Failure shape");
        Check(lines[2] == """{"type":"event","event":"state","reason":"selection"}""", "Event shape");
    }

    private static void Rejected(string line, long? id, string code, string scenario)
    {
        var result = HelperProtocol.Parse(line);
        Check(result.Command is null && result.Id == id && result.Code == code, $"{scenario}: expected {code}");
        Check(!(result.Message ?? "").Contains(Secret), $"{scenario}: the error must not echo the line");
    }

    private static void Check(bool condition, string scenario)
    {
        if (!condition)
            throw new InvalidOperationException($"{scenario} failed.");
    }
}
