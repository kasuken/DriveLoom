# Ask DriveLoom about disk space

`DriveLoom.Bridge.exe` is the optional local stdio server from the release ZIP. It does not need elevation, a listening port or a running desktop window. Configure a client to launch the executable directly, for example:

```json
{
  "mcpServers": {
    "driveloom": {
      "command": "C:\\Tools\\DriveLoom\\DriveLoom.Bridge.exe",
      "args": []
    }
  }
}
```

Replace the example path with the location you extracted. The bridge speaks newline-delimited JSON-RPC, MCP version `2025-06-18`.

| Tool | Input | Result |
|---|---|---|
| `disk_headroom` | `{}` | Available and total bytes on the Windows local application-data volume. Not a forecast of reclaimable space. |
| `request_space_review` | `{"bytes": 2147483648}` | Records a positive byte target in the local inbox. Only one request can be pending. |

In the desktop app, go to **Assistant → Refresh inbox**. **Dismiss** records a dismissal. **Review findings** resolves the request and opens the reviewable findings filter. It does not start a scan, select files, compress data, or approve any move. A human must still choose a folder and confirm each operation.

The bridge accepts no paths and never sends paths, prompts, directory listings or file contents to the client. A connected client nevertheless receives the tool results and may have its **own** data-sharing policy. All DriveLoom state stays under `%LOCALAPPDATA%\DriveLoom`; it is not an authenticated boundary against other software already running as the same Windows account.
