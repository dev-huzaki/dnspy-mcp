# dnspy-mcp

An [MCP](https://modelcontextprotocol.io) (Model Context Protocol) server that runs **inside dnSpy** as an extension.

AI agents such as Claude Code, opencode or Cursor can:
- browse, search and decompile the .NET assemblies open in your dnSpy window;
- find string literals and cross-references;
- see what you are looking at in dnSpy and navigate the UI.

It uses dnSpy's own decompilers (C#, VB, IL, IL with C#) and its assembly resolver. The agent sees exactly what you see.

- Transport: MCP Streamable HTTP (JSON responses, stateless) at `http://localhost:13338/mcp`.
- No dependencies besides what dnSpy already ships: plain `HttpListener` + `System.Text.Json`.

## Requirements

- dnSpy 6.x **.NET build** (net10.0-windows), e.g. [dnSpyEx](https://github.com/dnSpyEx/dnSpy). The .NET Framework build is not supported.
- .NET SDK 10 to build.

## Build & install

1. Tell the project where your dnSpy is: the folder containing `dnSpy.dll` and `dnSpy.Contracts.DnSpy.dll`. Use one of:
   - `dotnet build -p:DnSpyBin=C:\path\to\dnSpy\bin`;
   - the environment variable `DNSPY_BIN`;
   - copy `local.props.example` to `local.props` and edit it.
2. Close dnSpy: it locks loaded extension DLLs.
3. Build and deploy:

```
dotnet build -c Release -p:Deploy=true
```

This copies `dnSpy.Mcp.x.dll` to `<DnSpyBin>\Extensions\dnSpy.Mcp\`. Start dnSpy, and the server starts with it. A startup log is written to `%TEMP%\dnspy-mcp.log`.

## Connect a client

Claude Code:
```
claude mcp add --transport http --scope user dnspy http://localhost:13338/mcp
```

opencode (`opencode.json`):
```json
{ "mcp": { "dnspy": { "type": "remote", "url": "http://localhost:13338/mcp", "enabled": true } } }
```

Any other client that supports MCP over HTTP: use the URL `http://localhost:13338/mcp`.

## Configuration

| Env var | Meaning |
|---|---|
| `DNSPY_MCP_PORT` | Port (default `13338`) |
| `DNSPY_MCP_TOKEN` | If set, every request must send `Authorization: Bearer <token>` |

Only loopback connections are accepted. Requests with a non-local `Origin` header are rejected, which protects against DNS rebinding.

## Tools

| Tool | Description |
|---|---|
| `list_assemblies` | Loaded assemblies/modules |
| `open_assembly` / `close_assembly` | Load or unload files in dnSpy |
| `list_namespaces`, `list_types` | Browse a module |
| `search` | Find types and members by name (substring or regex) |
| `get_type_info` | Type layout: base, interfaces, attributes, all members with tokens and signatures |
| `decompile` | Decompile a type or member (C# / Visual Basic / IL / IL with C#), paged output |
| `get_il` | IL disassembly |
| `search_strings` | String literals (`ldstr`) and where they are used |
| `find_references` | Callers of a method, accessors of a field, users of a type, derived types and implementers (cross-assembly) |
| `get_method_calls` | Everything a method calls, accesses or loads |
| `list_resources`, `get_resource` | Manifest resources: text or hex view, or save to a file |
| `get_current_view` | The active dnSpy tab, the reference under the caret, and the selection |
| `navigate` | Open a type or member in the dnSpy UI |
| `list_languages` | Available decompiler languages |

Every type and member is printed as `<module> <token> <kind> <full name>`. You can address one in two ways:
- `module` + `token` (e.g. `0x06000123`): exact;
- `name`: `Ns.Type`, `Ns.Outer/Inner`, `Ns.Type::Member`, or `Ns.Type::Method(System.String)` for overloads.

## Notes

- `find_references` scans IL bodies and inheritance only, not signatures or attributes.
- Decompiler output is capped at 25,000 chars per call by default. Use `offset` to read further.
- Not implemented yet: debugger tools (breakpoints, stack, locals) and editing or saving assemblies.

## License

GPLv3, same as dnSpy (this extension links against dnSpy's contract assemblies).
