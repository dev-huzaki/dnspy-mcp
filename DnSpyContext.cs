using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Threading;
using dnlib.DotNet;
using dnSpy.Contracts.Decompiler;
using dnSpy.Contracts.Documents;
using dnSpy.Contracts.Documents.Tabs;

namespace dnSpy.Mcp {
	sealed class McpToolException : Exception {
		public McpToolException(string message) : base(message) { }
	}

	sealed class ModuleEntry {
		public required IDsDocument RootDocument { get; init; }
		public required IDsDocument Document { get; init; }
		public required ModuleDef Module { get; init; }
		public string Id { get; set; } = "";
		public string? FilePath => string.IsNullOrEmpty(Module.Location) ? (string.IsNullOrEmpty(Document.Filename) ? null : Document.Filename) : Module.Location;
	}

	/// <summary>
	/// Access to dnSpy services + helpers. Everything that touches UI or the document list goes through the dispatcher.
	/// dnlib metadata reading and decompilation run on worker threads (dnSpy does the same).
	/// </summary>
	sealed class DnSpyContext {
		public Dispatcher Dispatcher { get; }
		public IDsDocumentService DocumentService { get; }
		public IDecompilerService DecompilerService { get; }
		public IDocumentTabService DocumentTabService { get; }

		public DnSpyContext(Dispatcher dispatcher, IDsDocumentService documentService, IDecompilerService decompilerService, IDocumentTabService documentTabService) {
			Dispatcher = dispatcher;
			DocumentService = documentService;
			DecompilerService = decompilerService;
			DocumentTabService = documentTabService;
		}

		public T Ui<T>(Func<T> func) => Dispatcher.CheckAccess() ? func() : Dispatcher.Invoke(func);
		public void Ui(Action action) {
			if (Dispatcher.CheckAccess())
				action();
			else
				Dispatcher.Invoke(action);
		}

		public List<ModuleEntry> GetModules() {
			var list = Ui(() => {
				var res = new List<ModuleEntry>();
				foreach (var root in DocumentService.GetDocuments())
					Add(res, root, root);
				return res;
			});
			AssignIds(list);
			return list;
		}

		static void Add(List<ModuleEntry> list, IDsDocument root, IDsDocument doc) {
			// An assembly document and its manifest-module child document share the same ModuleDef
			if (doc.ModuleDef is ModuleDef mod && !list.Any(x => x.Module == mod))
				list.Add(new ModuleEntry { RootDocument = root, Document = doc, Module = mod });
			IEnumerable<IDsDocument> children;
			try {
				children = doc.Children.ToArray();
			}
			catch {
				return;
			}
			foreach (var c in children)
				Add(list, root, c);
		}

		static void AssignIds(List<ModuleEntry> list) {
			string ShortId(ModuleEntry e) {
				var p = e.FilePath;
				if (!string.IsNullOrEmpty(p)) {
					try { return Path.GetFileName(p); } catch { }
				}
				return e.Module.Name?.String ?? "?";
			}
			var counts = list.GroupBy(ShortId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
			foreach (var e in list) {
				var s = ShortId(e);
				e.Id = counts[s] > 1 ? (e.FilePath ?? s) : s;
			}
		}

		public static bool ModuleMatches(ModuleEntry e, string spec) {
			var cmp = StringComparison.OrdinalIgnoreCase;
			if (string.Equals(e.Id, spec, cmp))
				return true;
			var p = e.FilePath;
			if (p is not null) {
				if (string.Equals(p, spec, cmp))
					return true;
				try {
					if (string.Equals(Path.GetFullPath(spec), p, cmp))
						return true;
				}
				catch { }
				if (string.Equals(Path.GetFileName(p), spec, cmp) || string.Equals(Path.GetFileNameWithoutExtension(p), spec, cmp))
					return true;
			}
			if (string.Equals(e.Module.Name?.String, spec, cmp))
				return true;
			if (e.Module.IsManifestModule && e.Module.Assembly is AssemblyDef asm && (string.Equals(asm.Name?.String, spec, cmp) || string.Equals(asm.FullName, spec, cmp)))
				return true;
			return false;
		}

		public ModuleEntry ResolveModule(string spec, List<ModuleEntry>? modules = null) {
			modules ??= GetModules();
			var matches = modules.Where(e => ModuleMatches(e, spec)).ToList();
			if (matches.Count == 0)
				throw new McpToolException($"Module '{spec}' is not loaded. Use list_assemblies to see loaded modules or open_assembly to load one.");
			if (matches.Count > 1) {
				// prefer user-loaded over auto-loaded
				var nonAuto = matches.Where(m => !m.RootDocument.IsAutoLoaded).ToList();
				if (nonAuto.Count == 1)
					return nonAuto[0];
				throw new McpToolException($"Module '{spec}' is ambiguous: " + string.Join(", ", matches.Select(m => m.FilePath ?? m.Id)) + ". Pass the full path.");
			}
			return matches[0];
		}

		public List<ModuleEntry> SelectModules(string? spec) {
			var all = GetModules();
			if (string.IsNullOrEmpty(spec))
				return all;
			return new List<ModuleEntry> { ResolveModule(spec, all) };
		}

		public static uint ParseToken(string s) {
			s = s.Trim();
			bool ok;
			uint v;
			if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
				ok = uint.TryParse(s.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out v);
			else if (s.Length == 8 && s.All(Uri.IsHexDigit))
				ok = uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out v);
			else
				ok = uint.TryParse(s, out v);
			if (!ok)
				throw new McpToolException($"Invalid metadata token '{s}'. Use hex like 0x06000123.");
			return v;
		}

		/// <summary>
		/// Resolves a type or member. token: metadata token (needs module). name: full type name ("Ns.Type", nested "Ns.Outer/Inner" or "Ns.Outer+Inner"),
		/// or member "Ns.Type::Member" (optionally with a signature fragment, e.g. "Ns.Type::Foo(System.String)").
		/// </summary>
		public (ModuleEntry entry, IMemberDef member) ResolveMember(string? moduleSpec, string? token, string? name) {
			var all = GetModules();
			if (!string.IsNullOrEmpty(token)) {
				if (string.IsNullOrEmpty(moduleSpec))
					throw new McpToolException("'module' is required when 'token' is used.");
				var entry = ResolveModule(moduleSpec, all);
				var t = ParseToken(token);
				var table = t >> 24;
				if (table != 0x02 && table != 0x04 && table != 0x06 && table != 0x14 && table != 0x17)
					throw new McpToolException($"Token 0x{t:X8} is not a TypeDef/Field/Method/Event/Property token.");
				var res = entry.Module.ResolveToken(t) as IMemberDef;
				if (res is null)
					throw new McpToolException($"Token 0x{t:X8} not found in {entry.Id}.");
				return (entry, res);
			}
			if (string.IsNullOrEmpty(name))
				throw new McpToolException("Pass either 'token' (+ 'module') or 'name'.");

			var candidates = string.IsNullOrEmpty(moduleSpec) ? all : new List<ModuleEntry> { ResolveModule(moduleSpec, all) };
			string typeName = name;
			string? memberPart = null;
			int sep = name.IndexOf("::", StringComparison.Ordinal);
			if (sep >= 0) {
				typeName = name.Substring(0, sep);
				memberPart = name.Substring(sep + 2);
			}
			var found = new List<(ModuleEntry, IMemberDef)>();
			foreach (var e in candidates) {
				TypeDef? td = null;
				try {
					td = e.Module.Find(typeName.Replace('+', '/'), false) ?? e.Module.Find(typeName, true);
				}
				catch { }
				if (td is null)
					continue;
				if (memberPart is null) {
					found.Add((e, td));
					continue;
				}
				foreach (var m in MembersOf(td)) {
					if (MemberNameMatches(m, memberPart))
						found.Add((e, m));
				}
			}
			if (found.Count == 0)
				throw new McpToolException($"'{name}' not found" + (string.IsNullOrEmpty(moduleSpec) ? " in any loaded module" : $" in {moduleSpec}") + ". Try the search tool.");
			if (found.Count > 1) {
				var sb = new StringBuilder();
				sb.AppendLine($"'{name}' is ambiguous ({found.Count} matches). Use module + token:");
				foreach (var (e, m) in found.Take(50))
					sb.AppendLine("  " + Describe(e, m));
				throw new McpToolException(sb.ToString());
			}
			return found[0];
		}

		static bool MemberNameMatches(IMemberDef m, string part) {
			int paren = part.IndexOf('(');
			if (paren < 0)
				return m.Name == part;
			var simple = part.Substring(0, paren);
			if (m.Name != simple)
				return false;
			var fn = m.FullName;
			int i = fn.IndexOf("::", StringComparison.Ordinal);
			var tail = i >= 0 ? fn.Substring(i + 2) : fn;
			return tail.Replace(" ", "") == part.Replace(" ", "") || tail.Contains(part, StringComparison.Ordinal);
		}

		public static IEnumerable<IMemberDef> MembersOf(TypeDef td) {
			foreach (var f in td.Fields) yield return f;
			foreach (var m in td.Methods) yield return m;
			foreach (var p in td.Properties) yield return p;
			foreach (var e in td.Events) yield return e;
			foreach (var n in td.NestedTypes) yield return n;
		}

		public static string Kind(IMemberDef m) => m switch {
			TypeDef t => TypeKind(t),
			MethodDef md => md.IsConstructor ? "ctor" : "method",
			FieldDef => "field",
			PropertyDef => "property",
			EventDef => "event",
			_ => "member",
		};

		public static string TypeKind(TypeDef t) {
			if (t.IsInterface) return "interface";
			if (t.IsEnum) return "enum";
			if (t.IsDelegate) return "delegate";
			if (t.IsValueType) return "struct";
			return "class";
		}

		public static string Describe(ModuleEntry e, IMemberDef m) =>
			$"{e.Id} 0x{m.MDToken.Raw:X8} {Kind(m)} {m.FullName}";

		public string DescribeReference(object? r, List<ModuleEntry>? modules = null) {
			switch (r) {
			case null:
				return "(none)";
			case IMemberDef md: {
				modules ??= GetModules();
				var e = modules.FirstOrDefault(x => x.Module == md.Module);
				return e is not null ? Describe(e, md) : $"0x{md.MDToken.Raw:X8} {Kind(md)} {md.FullName}";
			}
			case IMemberRef mr:
				return $"ref {mr.FullName}" + (mr.Module is ModuleDef rm ? $" (in {rm.Name})" : "");
			case ModuleDef mod:
				return "module " + mod.Name + (string.IsNullOrEmpty(mod.Location) ? "" : $" ({mod.Location})");
			case AssemblyDef asm:
				return "assembly " + asm.FullName;
			default:
				return r.GetType().Name + ": " + r;
			}
		}

		public IDecompiler GetDecompiler(string? language) {
			var all = DecompilerService.AllDecompilers.ToArray();
			if (string.IsNullOrWhiteSpace(language))
				language = "C#";
			var d = all.FirstOrDefault(x => string.Equals(x.UniqueNameUI, language, StringComparison.OrdinalIgnoreCase))
				?? all.FirstOrDefault(x => string.Equals(x.GenericNameUI, language, StringComparison.OrdinalIgnoreCase))
				?? all.FirstOrDefault(x => x.UniqueNameUI.StartsWith(language, StringComparison.OrdinalIgnoreCase));
			if (d is null)
				throw new McpToolException($"Unknown language '{language}'. Available: " + string.Join(", ", all.Select(x => x.UniqueNameUI)));
			return d;
		}

		public string[] DecompilerNames() => DecompilerService.AllDecompilers.Select(x => x.UniqueNameUI).ToArray();
	}
}
