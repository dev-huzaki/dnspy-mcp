using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;
using dnSpy.Contracts.Documents.Tabs.DocViewer;
using dnSpy.Contracts.TreeView;

namespace dnSpy.Mcp {
	sealed class McpTools {
		public const string Instructions =
			"Tools of the running dnSpy instance: inspect and decompile the .NET assemblies loaded in dnSpy. " +
			"Workflow: list_assemblies (or open_assembly) -> search / list_types -> get_type_info -> decompile / get_il. " +
			"Every type/member is printed as '<module> <token> <kind> <full name>'; pass module + token back to other tools for exact addressing " +
			"(names also work: 'Ns.Type' or 'Ns.Type::Member', nested types 'Ns.Outer/Inner'). " +
			"get_current_view shows what the user is looking at in dnSpy; navigate opens a member in the dnSpy UI.";

		sealed class Tool {
			public required string Name;
			public required string Description;
			public required JsonObject Schema;
			public required Func<JsonObject, string> Handler;
			public bool ReadOnly = true;
		}

		readonly DnSpyContext ctx;
		readonly List<Tool> tools = new();

		public McpTools(DnSpyContext ctx) {
			this.ctx = ctx;
			Register();
		}

		#region schema helpers
		static JsonObject Str(string desc) => new() { ["type"] = "string", ["description"] = desc };
		static JsonObject Int(string desc) => new() { ["type"] = "integer", ["description"] = desc };
		static JsonObject Bool(string desc) => new() { ["type"] = "boolean", ["description"] = desc };
		static JsonObject Obj(params (string name, JsonObject schema, bool required)[] props) {
			var p = new JsonObject();
			var req = new JsonArray();
			foreach (var (name, schema, required) in props) {
				p[name] = schema;
				if (required)
					req.Add(name);
			}
			var o = new JsonObject { ["type"] = "object", ["properties"] = p };
			if (req.Count > 0)
				o["required"] = req;
			return o;
		}

		static (string, JsonObject, bool) PModule => ("module", Str("Module: file name (e.g. 'Assembly-CSharp.dll'), assembly name, or full path, as shown by list_assemblies."), false);
		static (string, JsonObject, bool) PToken => ("token", Str("Metadata token, hex, e.g. '0x06000123'. Requires 'module'."), false);
		static (string, JsonObject, bool) PName => ("name", Str("Alternative to token: full type name 'Ns.Type' (nested: 'Ns.Outer/Inner') or member 'Ns.Type::Member' (overloads: 'Ns.Type::Foo(System.String)')."), false);
		static (string, JsonObject, bool) PLimit => ("limit", Int("Max results (default 200)."), false);
		static (string, JsonObject, bool) POffset => ("offset", Int("Skip this many results (paging)."), false);

		static string? S(JsonObject a, string n) => a[n] is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToString()) : null;
		static int I(JsonObject a, string n, int def) {
			if (a[n] is JsonValue v) {
				if (v.TryGetValue<int>(out var i)) return i;
				if (v.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, int.MinValue, int.MaxValue);
				if (v.TryGetValue<double>(out var d)) return (int)d;
				if (v.TryGetValue<string>(out var s) && int.TryParse(s, out i)) return i;
			}
			return def;
		}
		static bool B(JsonObject a, string n, bool def) {
			if (a[n] is JsonValue v) {
				if (v.TryGetValue<bool>(out var b)) return b;
				if (v.TryGetValue<string>(out var s) && bool.TryParse(s, out b)) return b;
			}
			return def;
		}
		#endregion

		public JsonArray ListTools() {
			var arr = new JsonArray();
			foreach (var t in tools) {
				arr.Add(new JsonObject {
					["name"] = t.Name,
					["description"] = t.Description,
					["inputSchema"] = t.Schema.DeepClone(),
					["annotations"] = new JsonObject { ["readOnlyHint"] = t.ReadOnly },
				});
			}
			return arr;
		}

		public async Task<JsonObject> CallAsync(string name, JsonObject args) {
			var tool = tools.FirstOrDefault(t => t.Name == name);
			if (tool is null)
				return ToolResult($"Unknown tool '{name}'.", true);
			try {
				var text = await Task.Run(() => tool.Handler(args)).ConfigureAwait(false);
				return ToolResult(text, false);
			}
			catch (McpToolException ex) {
				return ToolResult(ex.Message, true);
			}
			catch (OperationCanceledException) {
				return ToolResult("Operation timed out.", true);
			}
			catch (Exception ex) {
				return ToolResult($"{ex.GetType().Name}: {ex.Message}", true);
			}
		}

		static JsonObject ToolResult(string text, bool isError) => new() {
			["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = text } },
			["isError"] = isError,
		};

		static string Page(string text, int offset, int maxChars) {
			if (offset < 0) offset = 0;
			if (maxChars <= 0) maxChars = 25000;
			if (offset >= text.Length && text.Length > 0)
				return $"[offset {offset} is past the end; total {text.Length} chars]";
			int len = Math.Min(maxChars, text.Length - offset);
			var part = text.Substring(offset, len);
			if (offset == 0 && len == text.Length)
				return part;
			int end = offset + len;
			var footer = end < text.Length
				? $"\n\n// [chars {offset}-{end} of {text.Length}; call again with offset={end} for more]"
				: $"\n\n// [chars {offset}-{end} of {text.Length}; end]";
			return part + footer;
		}

		static string Lines(IEnumerable<string> items, int offset, int limit, string header) {
			if (limit <= 0) limit = 200;
			if (offset < 0) offset = 0;
			var all = items.Skip(offset).Take(limit + 1).ToList();
			var sb = new StringBuilder();
			if (!string.IsNullOrEmpty(header))
				sb.AppendLine(header);
			foreach (var s in all.Take(limit))
				sb.AppendLine(s);
			if (all.Count == 0)
				sb.AppendLine("(no results)");
			if (all.Count > limit)
				sb.AppendLine($"... more results available, call again with offset={offset + limit}");
			return sb.ToString();
		}

		static string Escape(string s, int max = 300) {
			var sb = new StringBuilder();
			foreach (var c in s.Length > max ? s.Substring(0, max) : s) {
				switch (c) {
				case '\n': sb.Append("\\n"); break;
				case '\r': sb.Append("\\r"); break;
				case '\t': sb.Append("\\t"); break;
				case '"': sb.Append("\\\""); break;
				case '\\': sb.Append("\\\\"); break;
				default:
					if (char.IsControl(c)) sb.Append($"\\u{(int)c:X4}");
					else sb.Append(c);
					break;
				}
			}
			if (s.Length > max)
				sb.Append("...");
			return sb.ToString();
		}

		Func<string, bool> Matcher(string query, bool regex, bool caseSensitive) {
			if (regex) {
				Regex re;
				try {
					re = new Regex(query, (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
				}
				catch (ArgumentException ex) {
					throw new McpToolException("Invalid regex: " + ex.Message);
				}
				return s => s is not null && re.IsMatch(s);
			}
			var cmp = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
			return s => s is not null && s.Contains(query, cmp);
		}

		static IEnumerable<MethodDef> AllMethods(ModuleDef mod, CancellationToken ct) {
			foreach (var t in mod.GetTypes()) {
				ct.ThrowIfCancellationRequested();
				foreach (var m in t.Methods)
					yield return m;
			}
		}

		static IList<Instruction>? TryGetInstructions(MethodDef m) {
			try {
				if (!m.HasBody)
					return null;
				return m.Body?.Instructions;
			}
			catch {
				return null;
			}
		}

		void Register() {
			tools.Add(new Tool {
				Name = "list_assemblies",
				Description = "List assemblies/modules currently loaded in dnSpy (module id, assembly full name, file path, flags).",
				Schema = Obj(("include_auto_loaded", Bool("Include assemblies dnSpy loaded automatically to resolve references (default true)."), false)),
				Handler = ListAssemblies,
			});
			tools.Add(new Tool {
				Name = "open_assembly",
				Description = "Load one or more .NET assembly/module files (exe/dll/netmodule) into dnSpy.",
				Schema = Obj(("path", Str("Full path to the file. Several paths may be separated by '|'."), true)),
				Handler = OpenAssembly,
				ReadOnly = false,
			});
			tools.Add(new Tool {
				Name = "close_assembly",
				Description = "Remove an assembly from dnSpy's assembly list.",
				Schema = Obj(("module", Str("Module id/assembly name/path."), true)),
				Handler = CloseAssembly,
				ReadOnly = false,
			});
			tools.Add(new Tool {
				Name = "list_namespaces",
				Description = "List namespaces in a module with type counts.",
				Schema = Obj(("module", Str("Module id/assembly name/path."), true)),
				Handler = ListNamespaces,
			});
			tools.Add(new Tool {
				Name = "list_types",
				Description = "List types of a module, optionally filtered by namespace and/or name substring.",
				Schema = Obj(("module", Str("Module id/assembly name/path."), true),
					("namespace", Str("Exact namespace ('' = global namespace). Omit for all."), false),
					("filter", Str("Substring of the type full name (case-insensitive)."), false),
					("include_nested", Bool("Include nested types (default false)."), false),
					PLimit, POffset),
				Handler = ListTypes,
			});
			tools.Add(new Tool {
				Name = "search",
				Description = "Search types and members by name across all loaded modules (or one module). Matches the simple name; for types also the full name; 'Type::Member' queries match declaring type + member.",
				Schema = Obj(("query", Str("Text (substring) or regex to find."), true),
					("kind", Str("any (default) | type | method | field | property | event"), false),
					PModule,
					("regex", Bool("Treat query as a .NET regex."), false),
					("case_sensitive", Bool("Default false."), false),
					("include_auto_loaded", Bool("Also search auto-loaded reference assemblies (default false)."), false),
					PLimit, POffset),
				Handler = Search,
			});
			tools.Add(new Tool {
				Name = "get_type_info",
				Description = "Structure of a type: flags, base type, interfaces, attributes, nested types, and every field/method/property/event with its token and signature.",
				Schema = Obj(PModule, PToken, PName),
				Handler = GetTypeInfo,
			});
			tools.Add(new Tool {
				Name = "decompile",
				Description = "Decompile a type, method, field, property or event with dnSpy's decompiler (C# by default). Long output is paged with offset/max_chars.",
				Schema = Obj(PModule, PToken, PName,
					("language", Str("Decompiler language, e.g. 'C#', 'IL', 'Visual Basic' (default C#)."), false),
					("max_chars", Int("Max chars to return (default 25000)."), false),
					("offset", Int("Char offset for paging through long output."), false)),
				Handler = Decompile,
			});
			tools.Add(new Tool {
				Name = "get_il",
				Description = "IL disassembly of a method (or a whole type) as shown by dnSpy's IL view.",
				Schema = Obj(PModule, PToken, PName,
					("max_chars", Int("Max chars to return (default 25000)."), false),
					("offset", Int("Char offset for paging."), false)),
				Handler = a => { a["language"] = "IL"; return Decompile(a); },
			});
			tools.Add(new Tool {
				Name = "search_strings",
				Description = "Find string literals (ldstr) in method bodies across loaded modules. Shows the method and IL offset that uses each string.",
				Schema = Obj(("query", Str("Substring or regex. Empty string lists all literals."), true),
					PModule,
					("regex", Bool("Treat query as a .NET regex."), false),
					("case_sensitive", Bool("Default false."), false),
					("include_auto_loaded", Bool("Also scan auto-loaded reference assemblies (default false)."), false),
					PLimit, POffset),
				Handler = SearchStrings,
			});
			tools.Add(new Tool {
				Name = "find_references",
				Description = "Find who uses a method, field, property, event or type: scans IL of all loaded modules for calls/field accesses/type usages. For types also lists derived types and implementers (the type's own methods are skipped). Only IL bodies and inheritance are scanned, not signatures or attributes. Calls through a base/interface method are found by passing that base/interface method.",
				Schema = Obj(PModule, PToken, PName,
					("scope_module", Str("Only scan this module (default: all loaded non-auto-loaded modules)."), false),
					("include_auto_loaded", Bool("Also scan auto-loaded reference assemblies (default false)."), false),
					PLimit, POffset),
				Handler = FindReferences,
			});
			tools.Add(new Tool {
				Name = "get_method_calls",
				Description = "List everything a method references from its IL: called methods, accessed fields, used types and string literals, in order.",
				Schema = Obj(PModule, PToken, PName),
				Handler = GetMethodCalls,
			});
			tools.Add(new Tool {
				Name = "list_resources",
				Description = "List manifest resources of a module (name, kind, size).",
				Schema = Obj(("module", Str("Module id/assembly name/path."), true)),
				Handler = ListResources,
			});
			tools.Add(new Tool {
				Name = "get_resource",
				Description = "Read an embedded resource: as text (if it is text) or hex dump; or save it to a file.",
				Schema = Obj(("module", Str("Module id/assembly name/path."), true),
					("resource", Str("Resource name."), true),
					("save_to", Str("Optional: write the raw bytes to this file path."), false),
					("max_bytes", Int("Max bytes to show (default 8192)."), false)),
				Handler = GetResource,
				ReadOnly = false, // save_to writes a file
			});
			tools.Add(new Tool {
				Name = "get_current_view",
				Description = "What the user is looking at in dnSpy now: active tab title, the selected tree nodes, the reference under the caret, caret line, selected text, optionally the tab's text.",
				Schema = Obj(("include_text", Bool("Also return the text shown in the active tab (default false)."), false),
					("max_chars", Int("Max chars of text (default 20000)."), false)),
				Handler = GetCurrentView,
			});
			tools.Add(new Tool {
				Name = "navigate",
				Description = "Open a type or member in the dnSpy UI (active tab, or a new tab).",
				Schema = Obj(PModule, PToken, PName, ("new_tab", Bool("Open in a new tab (default false)."), false)),
				Handler = Navigate,
				ReadOnly = false,
			});
			tools.Add(new Tool {
				Name = "list_languages",
				Description = "List the decompiler languages available in this dnSpy.",
				Schema = Obj(),
				Handler = _ => string.Join("\n", ctx.DecompilerNames()),
			});
		}

		#region assemblies
		string ListAssemblies(JsonObject a) {
			bool inclAuto = B(a, "include_auto_loaded", true);
			var mods = ctx.GetModules();
			var sb = new StringBuilder();
			int n = 0;
			foreach (var e in mods) {
				if (!inclAuto && e.RootDocument.IsAutoLoaded)
					continue;
				n++;
				var flags = new List<string>();
				if (e.RootDocument.IsAutoLoaded) flags.Add("auto-loaded");
				if (!e.Module.IsManifestModule) flags.Add("netmodule");
				if (e.Module.IsILOnly == false) flags.Add("mixed-mode");
				var asmName = e.Module.Assembly?.FullName ?? "(no assembly)";
				sb.Append(e.Id).Append(" | ").Append(asmName).Append(" | ").Append(e.Module.RuntimeVersion).Append(" | ").Append(e.FilePath ?? "(in memory)");
				if (flags.Count > 0)
					sb.Append(" [").Append(string.Join(", ", flags)).Append(']');
				sb.AppendLine();
			}
			if (n == 0)
				sb.AppendLine("No assemblies loaded. Use open_assembly.");
			return sb.ToString();
		}

		string OpenAssembly(JsonObject a) {
			var paths = (S(a, "path") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			if (paths.Length == 0)
				throw new McpToolException("'path' is required.");
			var sb = new StringBuilder();
			foreach (var p0 in paths) {
				var p = p0.Trim('"');
				if (!File.Exists(p)) {
					sb.AppendLine($"Not found: {p}");
					continue;
				}
				var full = Path.GetFullPath(p);
				var doc = ctx.Ui(() => ctx.DocumentService.TryGetOrCreate(DsDocumentInfo.CreateDocument(full)));
				if (doc is null)
					sb.AppendLine($"Failed to load: {full}");
				else if (doc.ModuleDef is null)
					sb.AppendLine($"Loaded (not a .NET module, PE/other file): {full}");
				else {
					if (doc.IsAutoLoaded)
						ctx.Ui(() => doc.IsAutoLoaded = false);
					sb.AppendLine($"Loaded: {doc.ModuleDef.Assembly?.FullName ?? doc.ModuleDef.Name} <- {full}");
				}
			}
			var mods = ctx.GetModules();
			foreach (var e in mods.Where(m => paths.Any(p => DnSpyContext.ModuleMatches(m, p.Trim('"')))))
				sb.AppendLine($"  module id: {e.Id}");
			return sb.ToString();
		}

		string CloseAssembly(JsonObject a) {
			var e = ctx.ResolveModule(S(a, "module") ?? throw new McpToolException("'module' is required."));
			ctx.Ui(() => ctx.DocumentService.Remove(e.RootDocument.Key));
			return $"Closed {e.RootDocument.Filename}";
		}
		#endregion

		#region browsing
		string ListNamespaces(JsonObject a) {
			var e = ctx.ResolveModule(S(a, "module") ?? throw new McpToolException("'module' is required."));
			var groups = e.Module.Types.GroupBy(t => t.Namespace?.String ?? "").OrderBy(g => g.Key, StringComparer.Ordinal);
			var sb = new StringBuilder();
			sb.AppendLine($"Namespaces in {e.Id}:");
			foreach (var g in groups)
				sb.AppendLine($"{(g.Key.Length == 0 ? "<global>" : g.Key)}  ({g.Count()} types)");
			return sb.ToString();
		}

		string ListTypes(JsonObject a) {
			var e = ctx.ResolveModule(S(a, "module") ?? throw new McpToolException("'module' is required."));
			var ns = S(a, "namespace");
			if (ns == "<global>") ns = "";
			var filter = S(a, "filter");
			bool nested = B(a, "include_nested", false);
			IEnumerable<TypeDef> types = nested ? e.Module.GetTypes() : e.Module.Types;
			if (ns is not null)
				types = types.Where(t => (t.DeclaringType is null ? t.Namespace?.String : GetOuter(t).Namespace?.String) == ns);
			if (!string.IsNullOrEmpty(filter))
				types = types.Where(t => t.FullName.Contains(filter, StringComparison.OrdinalIgnoreCase));
			return Lines(types.Select(t => DnSpyContext.Describe(e, t)), I(a, "offset", 0), I(a, "limit", 200), "");
		}

		static TypeDef GetOuter(TypeDef t) {
			while (t.DeclaringType is not null)
				t = t.DeclaringType;
			return t;
		}

		string Search(JsonObject a) {
			var query = S(a, "query") ?? "";
			if (query.Length == 0)
				throw new McpToolException("'query' is required.");
			var kind = (S(a, "kind") ?? "any").ToLowerInvariant();
			var match = Matcher(query, B(a, "regex", false), B(a, "case_sensitive", false));
			bool inclAuto = B(a, "include_auto_loaded", false);
			var spec = S(a, "module");
			var mods = ctx.SelectModules(spec);
			if (string.IsNullOrEmpty(spec) && !inclAuto)
				mods = mods.Where(m => !m.RootDocument.IsAutoLoaded).ToList();
			bool memberQuery = query.Contains("::", StringComparison.Ordinal);
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
			var ct = cts.Token;

			IEnumerable<string> Results() {
				foreach (var e in mods) {
					foreach (var t in e.Module.GetTypes()) {
						ct.ThrowIfCancellationRequested();
						if ((kind == "any" || kind == "type") && !memberQuery && (match(t.Name) || match(t.FullName)))
							yield return DnSpyContext.Describe(e, t);
						if (kind == "type")
							continue;
						foreach (var m in DnSpyContext.MembersOf(t)) {
							if (m is TypeDef)
								continue;
							var mk = m switch { MethodDef => "method", FieldDef => "field", PropertyDef => "property", EventDef => "event", _ => "" };
							if (kind != "any" && kind != mk)
								continue;
							bool ok = memberQuery ? match(t.FullName + "::" + m.Name) : match(m.Name);
							if (ok)
								yield return DnSpyContext.Describe(e, m);
						}
					}
				}
			}
			return Lines(Results(), I(a, "offset", 0), I(a, "limit", 200), "");
		}

		static string Access(MethodDef m) => m.Access switch {
			MethodAttributes.Public => "public",
			MethodAttributes.Private => "private",
			MethodAttributes.Family => "protected",
			MethodAttributes.Assembly => "internal",
			MethodAttributes.FamORAssem => "protected internal",
			MethodAttributes.FamANDAssem => "private protected",
			_ => "privatescope",
		};

		static string Access(FieldDef f) => f.Access switch {
			FieldAttributes.Public => "public",
			FieldAttributes.Private => "private",
			FieldAttributes.Family => "protected",
			FieldAttributes.Assembly => "internal",
			FieldAttributes.FamORAssem => "protected internal",
			FieldAttributes.FamANDAssem => "private protected",
			_ => "privatescope",
		};

		static string Visibility(TypeDef t) => t.Visibility switch {
			TypeAttributes.Public or TypeAttributes.NestedPublic => "public",
			TypeAttributes.NotPublic or TypeAttributes.NestedAssembly => "internal",
			TypeAttributes.NestedPrivate => "private",
			TypeAttributes.NestedFamily => "protected",
			TypeAttributes.NestedFamORAssem => "protected internal",
			TypeAttributes.NestedFamANDAssem => "private protected",
			_ => "",
		};

		static string Sig(MethodDef m) {
			var ps = m.Parameters.Where(p => p.IsNormalMethodParameter).Select(p => $"{p.Type?.FullName} {p.Name}");
			var gen = m.GenericParameters.Count > 0 ? "<" + string.Join(", ", m.GenericParameters.Select(g => g.Name)) + ">" : "";
			return $"{m.ReturnType?.FullName} {m.Name}{gen}({string.Join(", ", ps)})";
		}

		static string MethodMods(MethodDef m) {
			var l = new List<string> { Access(m) };
			if (m.IsStatic) l.Add("static");
			if (m.IsAbstract) l.Add("abstract");
			else if (m.IsVirtual) l.Add(m.IsNewSlot ? (m.IsFinal ? "sealed-virtual" : "virtual") : (m.IsFinal ? "sealed override" : "override"));
			if (m.IsPinvokeImpl) l.Add("extern(pinvoke)");
			if (m.IsInternalCall) l.Add("extern(icall)");
			return string.Join(" ", l);
		}

		static string Attrs(IHasCustomAttribute h) {
			var cas = h.CustomAttributes;
			if (cas.Count == 0)
				return "";
			return " [" + string.Join(", ", cas.Select(c => c.TypeFullName)) + "]";
		}

		string GetTypeInfo(JsonObject a) {
			var (e, m) = ctx.ResolveMember(S(a, "module"), S(a, "token"), S(a, "name"));
			var t = m as TypeDef ?? m.DeclaringType ?? throw new McpToolException("Not a type.");
			var sb = new StringBuilder();
			sb.AppendLine(DnSpyContext.Describe(e, t));
			var flags = new List<string> { Visibility(t) };
			if (t.IsAbstract && t.IsSealed) flags.Add("static");
			else {
				if (t.IsAbstract && !t.IsInterface) flags.Add("abstract");
				if (t.IsSealed && !t.IsValueType && !t.IsDelegate) flags.Add("sealed");
			}
			sb.AppendLine("flags: " + string.Join(" ", flags.Where(f => f.Length > 0)) + $" ({t.Attributes})");
			if (t.GenericParameters.Count > 0)
				sb.AppendLine("generic params: " + string.Join(", ", t.GenericParameters.Select(g => g.Name)));
			if (t.BaseType is not null)
				sb.AppendLine("base: " + t.BaseType.FullName);
			if (t.Interfaces.Count > 0)
				sb.AppendLine("interfaces: " + string.Join(", ", t.Interfaces.Select(i => i.Interface?.FullName)));
			if (t.DeclaringType is not null)
				sb.AppendLine("declaring type: " + t.DeclaringType.FullName);
			if (t.CustomAttributes.Count > 0)
				sb.AppendLine("attributes:" + Attrs(t));
			if (t.NestedTypes.Count > 0) {
				sb.AppendLine($"nested types ({t.NestedTypes.Count}):");
				foreach (var n in t.NestedTypes)
					sb.AppendLine($"  0x{n.MDToken.Raw:X8} {DnSpyContext.TypeKind(n)} {n.Name}");
			}
			if (t.Fields.Count > 0) {
				sb.AppendLine($"fields ({t.Fields.Count}):");
				foreach (var f in t.Fields) {
					var mods = Access(f) + (f.IsLiteral ? " const" : f.IsStatic ? " static" : "") + (f.IsInitOnly ? " readonly" : "");
					var cst = f.HasConstant && f.Constant?.Value is object v ? " = " + (v is string s ? "\"" + Escape(s, 120) + "\"" : v.ToString()) : "";
					var rva = f.HasFieldRVA ? $" (rva 0x{(uint)f.RVA:X})" : "";
					sb.AppendLine($"  0x{f.MDToken.Raw:X8} {mods} {f.FieldType?.FullName} {f.Name}{cst}{rva}{Attrs(f)}");
				}
			}
			if (t.Methods.Count > 0) {
				sb.AppendLine($"methods ({t.Methods.Count}):");
				foreach (var md in t.Methods) {
					string body;
					try {
						body = md.HasBody && md.Body is CilBody cb ? $" [IL {cb.Instructions.Count} instr]" : md.RVA != 0 ? $" [rva 0x{(uint)md.RVA:X}]" : "";
					}
					catch {
						body = " [invalid body]";
					}
					sb.AppendLine($"  0x{md.MDToken.Raw:X8} {MethodMods(md)} {Sig(md)}{body}{Attrs(md)}");
				}
			}
			if (t.Properties.Count > 0) {
				sb.AppendLine($"properties ({t.Properties.Count}):");
				foreach (var p in t.Properties) {
					var acc = new List<string>();
					if (p.GetMethod is not null) acc.Add($"get 0x{p.GetMethod.MDToken.Raw:X8}");
					if (p.SetMethod is not null) acc.Add($"set 0x{p.SetMethod.MDToken.Raw:X8}");
					sb.AppendLine($"  0x{p.MDToken.Raw:X8} {p.PropertySig?.RetType?.FullName} {p.Name} {{ {string.Join("; ", acc)} }}{Attrs(p)}");
				}
			}
			if (t.Events.Count > 0) {
				sb.AppendLine($"events ({t.Events.Count}):");
				foreach (var ev in t.Events)
					sb.AppendLine($"  0x{ev.MDToken.Raw:X8} {ev.EventType?.FullName} {ev.Name}{Attrs(ev)}");
			}
			return sb.ToString();
		}
		#endregion

		#region decompile
		string Decompile(JsonObject a) {
			var (e, m) = ctx.ResolveMember(S(a, "module"), S(a, "token"), S(a, "name"));
			var dec = ctx.GetDecompiler(S(a, "language"));
			var output = new StringBuilderDecompilerOutput();
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
			var dctx = new DecompilationContext {
				CancellationToken = cts.Token,
				GetDisableAssemblyLoad = () => ctx.DocumentService.DisableAssemblyLoad(),
			};
			switch (m) {
			case TypeDef t: dec.Decompile(t, output, dctx); break;
			case MethodDef md: dec.Decompile(md, output, dctx); break;
			case FieldDef f: dec.Decompile(f, output, dctx); break;
			case PropertyDef p: dec.Decompile(p, output, dctx); break;
			case EventDef ev: dec.Decompile(ev, output, dctx); break;
			default: throw new McpToolException("Unsupported member kind.");
			}
			var header = $"// {DnSpyContext.Describe(e, m)}  [{dec.UniqueNameUI}]\n";
			return Page(header + output.ToString(), I(a, "offset", 0), I(a, "max_chars", 25000));
		}
		#endregion

		#region strings & references
		List<ModuleEntry> ScanModules(string? spec, bool inclAuto) {
			var mods = ctx.SelectModules(spec);
			if (string.IsNullOrEmpty(spec) && !inclAuto)
				mods = mods.Where(m => !m.RootDocument.IsAutoLoaded).ToList();
			return mods;
		}

		string SearchStrings(JsonObject a) {
			var query = S(a, "query") ?? "";
			var match = query.Length == 0 ? (_ => true) : Matcher(query, B(a, "regex", false), B(a, "case_sensitive", false));
			var mods = ScanModules(S(a, "module"), B(a, "include_auto_loaded", false));
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
			var ct = cts.Token;
			IEnumerable<string> Results() {
				foreach (var e in mods) {
					foreach (var m in AllMethods(e.Module, ct)) {
						var instrs = TryGetInstructions(m);
						if (instrs is null)
							continue;
						foreach (var ins in instrs) {
							if (ins.OpCode.Code == Code.Ldstr && ins.Operand is string s && match(s))
								yield return $"{e.Id} 0x{m.MDToken.Raw:X8} {m.FullName} IL_{ins.Offset:X4}: \"{Escape(s)}\"";
						}
					}
				}
			}
			return Lines(Results(), I(a, "offset", 0), I(a, "limit", 200), "");
		}

		static bool SameName(UTF8String? a, UTF8String? b) => UTF8String.Equals(a, b);

		static bool IsInside(TypeDef? t, TypeDef outer) {
			for (; t is not null; t = t.DeclaringType) {
				if (t == outer)
					return true;
			}
			return false;
		}

		static TypeDef? TryResolve(ITypeDefOrRef? t) {
			try { return t?.ScopeType.ResolveTypeDef(); } catch { return null; }
		}

		string FindReferences(JsonObject a) {
			var (te, target) = ctx.ResolveMember(S(a, "module"), S(a, "token"), S(a, "name"));
			var mods = ScanModules(S(a, "scope_module"), B(a, "include_auto_loaded", false));
			using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
			var ct = cts.Token;

			// property/event -> their accessor methods
			var targetMethods = new HashSet<MethodDef>();
			FieldDef? targetField = null;
			TypeDef? targetType = null;
			switch (target) {
			case MethodDef md: targetMethods.Add(md); break;
			case FieldDef fd: targetField = fd; break;
			case PropertyDef pd:
				foreach (var x in pd.GetMethods.Concat(pd.SetMethods).Concat(pd.OtherMethods)) targetMethods.Add(x);
				break;
			case EventDef ed:
				foreach (var x in new[] { ed.AddMethod, ed.RemoveMethod, ed.InvokeMethod }.Concat(ed.OtherMethods)) if (x is not null) targetMethods.Add(x);
				break;
			case TypeDef td: targetType = td; break;
			}
			var targetMethodNames = new HashSet<string>(targetMethods.Select(x => x.Name.String));

			bool MatchOperand(object? op, out string how) {
				how = "";
				switch (op) {
				case IMethod im when targetMethods.Count > 0 && im.IsMethod: {
					var mm = im is MethodSpec ms ? ms.Method : im;
					if (mm is null || !targetMethodNames.Contains(mm.Name))
						return false;
					MethodDef? r = mm as MethodDef;
					if (r is null)
						try { r = mm.ResolveMethodDef(); } catch { }
					if (r is not null && targetMethods.Contains(r)) { how = "call"; return true; }
					return false;
				}
				case IField f when targetField is not null && f.IsField: {
					if (!SameName(f.Name, targetField.Name))
						return false;
					FieldDef? r = f as FieldDef;
					if (r is null)
						try { r = f.ResolveFieldDef(); } catch { }
					if (r == targetField) { how = "field"; return true; }
					return false;
				}
				}
				if (targetType is not null) {
					ITypeDefOrRef? tr = op switch {
						ITypeDefOrRef t => t,
						MethodSpec ms => ms.Method?.DeclaringType,
						IMethod im2 when im2.IsMethod => im2.DeclaringType,
						IField f2 when f2.IsField => f2.DeclaringType,
						_ => null,
					};
					if (tr is not null && SameName(tr.ScopeType?.Name, targetType.Name) && TryResolve(tr) == targetType) {
						how = op switch {
							ITypeDefOrRef => "type",
							MemberRef mr => mr.IsFieldRef ? "member-field" : "member-call",
							FieldDef => "member-field",
							_ => "member-call",
						};
						return true;
					}
				}
				return false;
			}

			IEnumerable<string> Results() {
				if (targetType is not null) {
					foreach (var e in mods) {
						foreach (var t in e.Module.GetTypes()) {
							ct.ThrowIfCancellationRequested();
							if (t.BaseType is not null && SameName(t.BaseType.ScopeType?.Name, targetType.Name) && TryResolve(t.BaseType) == targetType)
								yield return $"derived:   {DnSpyContext.Describe(e, t)}";
							foreach (var ii in t.Interfaces) {
								if (ii.Interface is not null && TryResolve(ii.Interface) == targetType)
									yield return $"implements: {DnSpyContext.Describe(e, t)}";
							}
						}
					}
				}
				foreach (var e in mods) {
					using (ctx.DocumentService.DisableAssemblyLoad()) {
						foreach (var m in AllMethods(e.Module, ct)) {
							// For a type target, skip the type's own methods (self-references are noise)
							if (targetType is not null && IsInside(m.DeclaringType, targetType))
								continue;
							var instrs = TryGetInstructions(m);
							if (instrs is null)
								continue;
							foreach (var ins in instrs) {
								if (ins.Operand is null || ins.Operand is string || ins.Operand is Instruction || ins.Operand is Local || ins.Operand is Parameter || ins.Operand is Instruction[])
									continue;
								if (MatchOperand(ins.Operand, out var how))
									yield return $"{e.Id} 0x{m.MDToken.Raw:X8} {m.FullName} IL_{ins.Offset:X4} {ins.OpCode.Name} ({how})";
							}
						}
					}
				}
			}
			var header = "References to " + DnSpyContext.Describe(te, target) + ":";
			return Lines(Results(), I(a, "offset", 0), I(a, "limit", 200), header);
		}

		string GetMethodCalls(JsonObject a) {
			var (e, m) = ctx.ResolveMember(S(a, "module"), S(a, "token"), S(a, "name"));
			if (m is not MethodDef md)
				throw new McpToolException("Target is not a method.");
			var instrs = TryGetInstructions(md) ?? throw new McpToolException("Method has no IL body.");
			var sb = new StringBuilder();
			sb.AppendLine(DnSpyContext.Describe(e, md));
			foreach (var ins in instrs) {
				switch (ins.Operand) {
				case string s:
					sb.AppendLine($"IL_{ins.Offset:X4} {ins.OpCode.Name} \"{Escape(s)}\"");
					break;
				case IMethod im when im.IsMethod:
					sb.AppendLine($"IL_{ins.Offset:X4} {ins.OpCode.Name} {im.FullName}" + (im is IMemberDef d && d.Module == md.Module ? $" [0x{d.MDToken.Raw:X8}]" : ""));
					break;
				case IField f when f.IsField:
					sb.AppendLine($"IL_{ins.Offset:X4} {ins.OpCode.Name} {f.FullName}" + (f is FieldDef fd && fd.Module == md.Module ? $" [0x{fd.MDToken.Raw:X8}]" : ""));
					break;
				case ITypeDefOrRef t:
					sb.AppendLine($"IL_{ins.Offset:X4} {ins.OpCode.Name} {t.FullName}");
					break;
				}
			}
			return sb.ToString();
		}
		#endregion

		#region resources
		string ListResources(JsonObject a) {
			var e = ctx.ResolveModule(S(a, "module") ?? throw new McpToolException("'module' is required."));
			var sb = new StringBuilder();
			foreach (var r in e.Module.Resources) {
				var size = r is EmbeddedResource er ? $"{er.Length} bytes" : "";
				var kind = r switch { EmbeddedResource => "embedded", AssemblyLinkedResource al => "linked -> " + al.Assembly?.FullName, LinkedResource lr => "file -> " + lr.File?.Name, _ => r.ResourceType.ToString() };
				sb.AppendLine($"{r.Name} | {kind} | {size} | {r.Visibility}");
			}
			if (sb.Length == 0)
				sb.AppendLine("(no resources)");
			return sb.ToString();
		}

		string GetResource(JsonObject a) {
			var e = ctx.ResolveModule(S(a, "module") ?? throw new McpToolException("'module' is required."));
			var name = S(a, "resource") ?? throw new McpToolException("'resource' is required.");
			var r = e.Module.Resources.FirstOrDefault(x => x.Name == name) ?? e.Module.Resources.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
			if (r is not EmbeddedResource er)
				throw new McpToolException(r is null ? $"Resource '{name}' not found." : "Resource is not embedded.");
			var data = er.CreateReader().ToArray();
			var sb = new StringBuilder();
			var saveTo = S(a, "save_to");
			if (!string.IsNullOrEmpty(saveTo)) {
				var full = Path.GetFullPath(saveTo);
				File.WriteAllBytes(full, data);
				sb.AppendLine($"Saved {data.Length} bytes to {full}");
			}
			int max = Math.Max(16, I(a, "max_bytes", 8192));
			bool isResources = data.Length >= 4 && BitConverter.ToUInt32(data, 0) == 0xBEEFCACE;
			if (isResources)
				sb.AppendLine("(.resources file: use decompile on resource consumers or save_to to extract)");
			if (LooksLikeText(data, out var text) && !isResources) {
				sb.AppendLine($"Text ({data.Length} bytes):");
				sb.Append(text.Length > max ? text.Substring(0, max) + $"\n... [{text.Length - max} more chars]" : text);
			}
			else {
				sb.AppendLine($"Binary ({data.Length} bytes), hex dump of first {Math.Min(max, data.Length)} bytes:");
				HexDump(sb, data, Math.Min(max, data.Length));
			}
			return sb.ToString();
		}

		static bool LooksLikeText(byte[] data, out string text) {
			text = "";
			if (data.Length == 0) return true;
			try {
				text = new UTF8Encoding(false, true).GetString(data);
			}
			catch {
				return false;
			}
			int bad = text.Take(4096).Count(c => char.IsControl(c) && c != '\n' && c != '\r' && c != '\t' && c != '﻿');
			return bad == 0;
		}

		static void HexDump(StringBuilder sb, byte[] data, int len) {
			for (int i = 0; i < len; i += 16) {
				sb.Append($"{i:X8}  ");
				for (int j = 0; j < 16; j++)
					sb.Append(i + j < len ? $"{data[i + j]:X2} " : "   ");
				sb.Append(' ');
				for (int j = 0; j < 16 && i + j < len; j++) {
					var c = (char)data[i + j];
					sb.Append(c >= 0x20 && c < 0x7F ? c : '.');
				}
				sb.AppendLine();
			}
		}
		#endregion

		#region UI
		string GetCurrentView(JsonObject a) {
			bool inclText = B(a, "include_text", false);
			int max = I(a, "max_chars", 20000);
			var mods = ctx.GetModules();
			return ctx.Ui(() => {
				var tab = ctx.DocumentTabService.ActiveTab;
				if (tab is null)
					return "No active tab.";
				var sb = new StringBuilder();
				sb.AppendLine("Tab: " + tab.Content.Title);
				var nodes = tab.Content.Nodes.ToArray();
				if (nodes.Length > 0) {
					sb.AppendLine("Showing:");
					foreach (var n in nodes) {
						if (n is IMDTokenNode tn && tn.Reference is object r)
							sb.AppendLine("  " + ctx.DescribeReference(r, mods));
						else
							sb.AppendLine("  " + n.GetType().Name);
					}
				}
				var viewer = tab.TryGetDocumentViewer();
				if (viewer is not null) {
					var text = viewer.Content.Text;
					int caret = viewer.Caret.Position.BufferPosition.Position;
					int line = 1;
					for (int i = 0; i < caret && i < text.Length; i++)
						if (text[i] == '\n') line++;
					sb.AppendLine($"Caret: line {line}");
					var sel = viewer.SelectedReference;
					if (sel is not null && sel.Value.Data.Reference is object sr)
						sb.AppendLine("Reference at caret: " + ctx.DescribeReference(sr, mods));
					if (!viewer.Selection.IsEmpty) {
						var selText = string.Concat(viewer.Selection.SelectedSpans.Select(s => s.GetText()));
						sb.AppendLine("Selected text:");
						sb.AppendLine(selText.Length > 4000 ? selText.Substring(0, 4000) + "..." : selText);
					}
					if (inclText) {
						sb.AppendLine("---- tab text ----");
						sb.Append(Page(text, 0, max));
					}
				}
				return sb.ToString();
			});
		}

		string Navigate(JsonObject a) {
			var (e, m) = ctx.ResolveMember(S(a, "module"), S(a, "token"), S(a, "name"));
			bool newTab = B(a, "new_tab", false);
			ctx.Ui(() => ctx.DocumentTabService.FollowReference(m, newTab, true));
			return "Opened " + DnSpyContext.Describe(e, m);
		}
		#endregion
	}
}
