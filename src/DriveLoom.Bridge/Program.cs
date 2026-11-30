using System.Text;
using System.Text.Json;
using DriveLoom.Local;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
var ledger = new LocalLedger(LocalLedger.DefaultDirectory);
var tools = new[]
{
    new { name = "disk_headroom", description = "Available bytes on the local application-data volume. No paths or filenames are returned.", inputSchema = Schema(false) },
    new { name = "request_space_review", description = "Leave a byte target for a human to review in DriveLoom. Cannot scan, move, restore or delete files.", inputSchema = Schema(true) }
};
var line = new StringBuilder();
var chunk = new char[4096];
bool overflow = false;
int length;
while ((length = await Console.In.ReadAsync(chunk)) > 0)
{
    for (int i = 0; i < length; i++)
    {
        char ch = chunk[i];
        if (ch != '\n')
        {
            if (line.Length < 64 * 1024) line.Append(ch); else overflow = true;
            continue;
        }
        if (overflow) Error(null, -32600, "Request exceeds 64 KiB.");
        else Handle(line.ToString());
        line.Clear();
        overflow = false;
    }
}

void Handle(string input)
{
    JsonElement? id = null;
    try
    {
        using var doc = JsonDocument.Parse(input);
        var msg = doc.RootElement;
        if (msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("jsonrpc", out var rpc) || rpc.ToString() != "2.0"
            || !msg.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
        { Error(null, -32600, "Invalid JSON-RPC request."); return; }
        if (!msg.TryGetProperty("id", out var rawId)) return; // Notifications never execute tools.
        if (rawId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
        { Error(null, -32600, "Invalid request ID."); return; }
        id = rawId.Clone();
        object result;
        switch (method.GetString())
        {
            case "initialize":
                result = new { protocolVersion = "2025-06-18", capabilities = new { tools = new { } }, serverInfo = new { name = "driveloom", version = typeof(Program).Assembly.GetName().Version!.ToString(3) } };
                break;
            case "ping": result = new { }; break;
            case "tools/list": result = new { tools }; break;
            case "tools/call":
                if (!msg.TryGetProperty("params", out var args) || args.ValueKind != JsonValueKind.Object
                    || !args.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
                { Error(id, -32602, "Missing tool name."); return; }
                if (args.TryGetProperty("arguments", out var a) && a.ValueKind != JsonValueKind.Object)
                { Error(id, -32602, "Expected an arguments object."); return; }
                var fields = a.ValueKind == JsonValueKind.Object ? a.EnumerateObject().Count() : 0;
                if (name.GetString() == "disk_headroom" && fields == 0)
                {
                    var drive = new DriveInfo(Path.GetPathRoot(ledger.DirectoryPath)!);
                    result = Text($"Available: {drive.AvailableFreeSpace} bytes. Total: {drive.TotalSize} bytes.");
                }
                else if (name.GetString() == "request_space_review" && fields == 1 && a.TryGetProperty("bytes", out var size)
                    && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes > 0)
                {
                    if (ledger.Pending() != null) result = Text("One request is already awaiting review.", true);
                    else
                    {
                        var request = ledger.Propose(bytes);
                        result = Text($"Pending human review: {request.Id}. No files were scanned or moved.");
                    }
                }
                else { Error(id, -32602, "Unknown tool or invalid arguments."); return; }
                break;
            default: Error(id, -32601, "Method not found."); return;
        }
        Send(new { jsonrpc = "2.0", id, result });
    }
    catch (JsonException) { Error(id, -32700, "Invalid JSON."); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    { Error(id, -32603, "Local disk state is unavailable. Check the desktop inbox."); }
}

static object Schema(bool bytes) => new
{
    type = "object",
    properties = bytes ? (object)new { bytes = new { type = "integer", minimum = 1 } } : new { },
    required = bytes ? new[] { "bytes" } : [],
    additionalProperties = false
};
static object Text(string text, bool isError = false) => new { content = new[] { new { type = "text", text } }, isError };
static void Error(JsonElement? id, int code, string message) => Send(new { jsonrpc = "2.0", id, error = new { code, message } });
static void Send(object message) => Console.WriteLine(JsonSerializer.Serialize(message));
