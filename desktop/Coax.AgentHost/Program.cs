using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Coax.AgentProtocol;

var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };

void Write<T>(T value, JsonTypeInfo<T> info) =>
    stdout.WriteLine(JsonSerializer.Serialize(value, info));

Write(new AgentWire.ReadyEvent(AgentWire.Protocol, Environment.ProcessId, ["turn", "cancel", "ping", "shutdown"]),
    AgentJsonContext.Default.ReadyEvent);

while (await Console.In.ReadLineAsync() is { } line)
{
    if (line.Length == 0) continue;

    JsonDocument parsed;
    try
    {
        parsed = JsonDocument.Parse(line);
    }
    catch (JsonException)
    {
        Write(new AgentWire.ErrorEvent("", "bad-json", "line is not valid JSON"), AgentJsonContext.Default.ErrorEvent);
        continue;
    }

    using (parsed)
    {
        var root = parsed.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        var id = root.TryGetProperty("id", out var idv) ? idv.GetString() ?? "" : "";

        switch (type)
        {
            case "ping":
                Write(new AgentWire.PongEvent(id), AgentJsonContext.Default.PongEvent);
                break;
            case "cancel":
                break;
            case "shutdown":
                return 0;
            case "turn":
                Write(new AgentWire.ErrorEvent(id, "not-implemented",
                    "agent loop is not wired yet: CodeAlta.Agent integration pending"),
                    AgentJsonContext.Default.ErrorEvent);
                break;
            default:
                Write(new AgentWire.ErrorEvent(id, "unknown-type", $"unknown type: {type}"),
                    AgentJsonContext.Default.ErrorEvent);
                break;
        }
    }
}

return 0;
