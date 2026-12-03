using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Windows;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Extension;

namespace dnSpy.Mcp {
	[ExportExtension]
	sealed class McpExtension : IExtension {
		public IEnumerable<string> MergedResourceDictionaries {
			get { yield break; }
		}

		public ExtensionInfo ExtensionInfo => new ExtensionInfo {
			ShortDescription = "MCP server (Model Context Protocol) over HTTP for AI agents",
		};

		public void OnEvent(ExtensionEvent @event, object? obj) {
			McpServerLoader.Log("extension event " + @event);
			if (@event == ExtensionEvent.AppExit)
				McpServerLoader.Instance?.Stop();
		}
	}

	[ExportAutoLoaded(LoadType = AutoLoadedLoadType.AppLoaded)]
	sealed class McpServerLoader : IAutoLoaded {
		public static McpServerLoader? Instance { get; private set; }
		readonly McpHttpServer? server;

		[ImportingConstructor]
		McpServerLoader(IDsDocumentService documentService, IDecompilerService decompilerService, IDocumentTabService documentTabService) {
			Instance = this;
			int port = 13338;
			McpTools tools;
			try {
				var ctx = new DnSpyContext(Application.Current.Dispatcher, documentService, decompilerService, documentTabService);
				tools = new McpTools(ctx);
			}
			catch (Exception ex) {
				Log("init failed: " + ex);
				return;
			}
			if (int.TryParse(Environment.GetEnvironmentVariable("DNSPY_MCP_PORT"), out var p) && p > 0 && p < 65536)
				port = p;
			var token = Environment.GetEnvironmentVariable("DNSPY_MCP_TOKEN");
			try {
				server = new McpHttpServer(port, string.IsNullOrEmpty(token) ? null : token, tools);
				server.Start();
				Log($"listening on http://localhost:{port}/mcp");
			}
			catch (Exception ex) {
				server = null;
				// E.g. a second dnSpy instance: the port is already taken. Don't block startup with a dialog.
				Log($"start failed on port {port} (set DNSPY_MCP_PORT to use another port): " + ex);
			}
		}

		public void Stop() => server?.Stop();

		internal static void Log(string msg) {
			try {
				System.IO.File.AppendAllText(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dnspy-mcp.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
			}
			catch { }
		}
	}
}
