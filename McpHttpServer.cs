using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace dnSpy.Mcp {
	/// <summary>
	/// Minimal MCP "Streamable HTTP" transport (JSON responses only, stateless).
	/// POST /mcp with a JSON-RPC message (or batch). GET returns 405 (no server-initiated stream).
	/// </summary>
	sealed class McpHttpServer {
		const string ServerName = "dnspy-mcp";
		const string ServerVersion = "1.0.0";
		const string LatestProtocol = "2025-06-18";

		readonly HttpListener listener;
		readonly string? token;
		readonly McpTools tools;
		readonly int port;
		volatile bool stopped;

		public McpHttpServer(int port, string? token, McpTools tools) {
			this.port = port;
			this.token = token;
			this.tools = tools;
			listener = new HttpListener();
			listener.Prefixes.Add($"http://localhost:{port}/");
		}

		public void Start() {
			listener.Start();
			Task.Run(AcceptLoop);
		}

		public void Stop() {
			stopped = true;
			try { listener.Stop(); } catch { }
			try { listener.Close(); } catch { }
		}

		async Task AcceptLoop() {
			while (!stopped) {
				HttpListenerContext ctx;
				try {
					ctx = await listener.GetContextAsync().ConfigureAwait(false);
				}
				catch {
					if (stopped)
						return;
					await Task.Delay(50).ConfigureAwait(false);
					continue;
				}
				_ = Task.Run(() => HandleAsync(ctx));
			}
		}

		static bool IsLocalOrigin(string origin) {
			if (!Uri.TryCreate(origin, UriKind.Absolute, out var u))
				return false;
			return u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
		}

		async Task HandleAsync(HttpListenerContext ctx) {
			var req = ctx.Request;
			var resp = ctx.Response;
			try {
				// http.sys binds the port on all interfaces and routes by Host header, so check the peer address too
				if (req.RemoteEndPoint is not IPEndPoint rep || !IPAddress.IsLoopback(rep.Address)) {
					await WriteStatus(resp, 403, "Only local connections are allowed").ConfigureAwait(false);
					return;
				}
				var origin = req.Headers["Origin"];
				if (!string.IsNullOrEmpty(origin) && origin != "null" && !IsLocalOrigin(origin)) {
					await WriteStatus(resp, 403, "Forbidden origin").ConfigureAwait(false);
					return;
				}
				if (token is not null) {
					var auth = req.Headers["Authorization"];
					if (auth != "Bearer " + token) {
						await WriteStatus(resp, 401, "Unauthorized").ConfigureAwait(false);
						return;
					}
				}
				var path = req.Url?.AbsolutePath.TrimEnd('/') ?? "";
				if (path != "/mcp" && path != "") {
					await WriteStatus(resp, 404, "Not found. Use /mcp").ConfigureAwait(false);
					return;
				}
				if (req.HttpMethod == "GET" && path == "") {
					await WriteStatus(resp, 200, $"dnSpy MCP server. Endpoint: http://localhost:{port}/mcp").ConfigureAwait(false);
					return;
				}
				if (req.HttpMethod != "POST") {
					resp.AddHeader("Allow", "POST");
					await WriteStatus(resp, 405, "Method not allowed").ConfigureAwait(false);
					return;
				}

				string body;
				using (var sr = new StreamReader(req.InputStream, Encoding.UTF8))
					body = await sr.ReadToEndAsync().ConfigureAwait(false);

				JsonNode? msg;
				try {
					msg = JsonNode.Parse(body);
				}
				catch (JsonException ex) {
					await WriteJson(resp, Error(null, -32700, "Parse error: " + ex.Message)).ConfigureAwait(false);
					return;
				}

				if (msg is JsonArray batch) {
					var results = new JsonArray();
					foreach (var m in batch) {
						var r = await ProcessMessage(m).ConfigureAwait(false);
						if (r is not null)
							results.Add(r);
					}
					if (results.Count == 0)
						await WriteStatus(resp, 202, null).ConfigureAwait(false);
					else
						await WriteJson(resp, results).ConfigureAwait(false);
					return;
				}

				var result = await ProcessMessage(msg).ConfigureAwait(false);
				if (result is null)
					await WriteStatus(resp, 202, null).ConfigureAwait(false);
				else
					await WriteJson(resp, result).ConfigureAwait(false);
			}
			catch (Exception ex) {
				try { await WriteStatus(resp, 500, ex.Message).ConfigureAwait(false); } catch { }
			}
		}

		async Task<JsonNode?> ProcessMessage(JsonNode? msg) {
			if (msg is not JsonObject obj)
				return Error(null, -32600, "Invalid request");
			var id = obj["id"]?.DeepClone();
			bool isNotification = !obj.ContainsKey("id");
			string? method = obj["method"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
			if (method is null) {
				// A response from the client (we never send requests): nothing to answer
				return isNotification || obj.ContainsKey("result") || obj.ContainsKey("error") ? null : Error(id, -32600, "Invalid request");
			}
			var prms = obj["params"] as JsonObject;
			try {
				switch (method) {
				case "initialize": {
					string? requested = prms?["protocolVersion"] is JsonValue pv && pv.TryGetValue<string>(out var s) ? s : null;
					var result = new JsonObject {
						["protocolVersion"] = string.IsNullOrEmpty(requested) ? LatestProtocol : requested,
						["capabilities"] = new JsonObject {
							["tools"] = new JsonObject { ["listChanged"] = false },
						},
						["serverInfo"] = new JsonObject { ["name"] = ServerName, ["version"] = ServerVersion },
						["instructions"] = McpTools.Instructions,
					};
					return Result(id, result);
				}
				case "ping":
					return isNotification ? null : Result(id, new JsonObject());
				case "tools/list":
					return Result(id, new JsonObject { ["tools"] = tools.ListTools() });
				case "tools/call": {
					string name = prms?["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : "";
					var args = prms?["arguments"] as JsonObject ?? new JsonObject();
					var r = await tools.CallAsync(name, args).ConfigureAwait(false);
					return Result(id, r);
				}
				case "resources/list":
					return Result(id, new JsonObject { ["resources"] = new JsonArray() });
				case "resources/templates/list":
					return Result(id, new JsonObject { ["resourceTemplates"] = new JsonArray() });
				case "prompts/list":
					return Result(id, new JsonObject { ["prompts"] = new JsonArray() });
				default:
					if (isNotification)
						return null;
					return Error(id, -32601, "Method not found: " + method);
				}
			}
			catch (Exception ex) {
				return isNotification ? null : Error(id, -32603, ex.Message);
			}
		}

		static JsonObject Result(JsonNode? id, JsonNode result) =>
			new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

		static JsonObject Error(JsonNode? id, int code, string message) =>
			new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

		static async Task WriteJson(HttpListenerResponse resp, JsonNode node) {
			var bytes = Encoding.UTF8.GetBytes(node.ToJsonString());
			resp.StatusCode = 200;
			resp.ContentType = "application/json; charset=utf-8";
			resp.ContentLength64 = bytes.Length;
			await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
			resp.Close();
		}

		static async Task WriteStatus(HttpListenerResponse resp, int status, string? text) {
			resp.StatusCode = status;
			if (text is null) {
				resp.ContentLength64 = 0;
				resp.Close();
				return;
			}
			var bytes = Encoding.UTF8.GetBytes(text);
			resp.ContentType = "text/plain; charset=utf-8";
			resp.ContentLength64 = bytes.Length;
			await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
			resp.Close();
		}
	}
}
