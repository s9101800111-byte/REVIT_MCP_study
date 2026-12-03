using System;
using Newtonsoft.Json.Linq;

#if REVIT2025_OR_GREATER
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.UI;
using RC = Microsoft.CodeAnalysis;
using RCS = Microsoft.CodeAnalysis.CSharp;
using RCSyntax = Microsoft.CodeAnalysis.CSharp.Syntax;
using RCEmit = Microsoft.CodeAnalysis.Emit;
#endif

namespace RevitMCP.Core
{
    /// <summary>
    /// execute_csharp：把 AI 寫的 C# 原始碼在 Revit 行程內用 Roslyn 編譯（只在記憶體，不產生 DLL 檔），
    /// 載入可卸載的 AssemblyLoadContext 執行，用完卸載。
    ///
    /// 安全網：整段執行包在一個 TransactionGroup「AI Script」裡。
    ///   dryRun=false（預設）→ Assimilate，整批變更在復原清單只佔一步，Ctrl+Z 一次全部還原；
    ///   dryRun=true          → 跑完列出變更清單後 RollBack，模型不變。
    /// 程式碼本身仍須自己開 Transaction 才能寫入（Revit 規則不變）。
    ///
    /// 只支援 Revit 2025+：.NET Framework 4.8 無法卸載組件，每跑一次就殘留一份在記憶體。
    /// </summary>
    public partial class CommandExecutor
    {
#if !REVIT2025_OR_GREATER
        private object ExecuteCSharp(JObject parameters)
        {
            throw new Exception("execute_csharp 只支援 Revit 2025 以上（需要 .NET 8 的可卸載組件載入）。");
        }
#else
        private const string ScriptClassName = "AiScript";

        // 只給「方法本體」時自動包上的外殼。#line 讓編譯錯誤與例外堆疊的行號對應回使用者寫的程式碼。
        private const string ScriptPrelude =
            "using System;\n" +
            "using System.Linq;\n" +
            "using System.Collections.Generic;\n" +
            "using Autodesk.Revit.DB;\n" +
            "using Autodesk.Revit.DB.Architecture;\n" +
            "using Autodesk.Revit.UI;\n" +
            "using Newtonsoft.Json.Linq;\n" +
            "public static class AiScript\n{\n" +
            "    public static object Run(UIApplication uiapp, Document doc, JObject args)\n    {\n" +
            "#line 1 \"AiScript.cs\"\n";

        private const string ScriptPostlude =
            "\n#line default\n        return null;\n    }\n}\n";

        private const int MaxListedIds = 50;

        private object ExecuteCSharp(JObject parameters)
        {
            string code = parameters["code"]?.ToString();
            if (string.IsNullOrWhiteSpace(code))
                throw new Exception("缺少 code 參數（要執行的 C# 程式碼）。");

            bool dryRun = parameters["dryRun"]?.Value<bool>() ?? false;
            JToken argsToken = parameters["args"];
            JObject args = argsToken as JObject
                ?? (argsToken?.Type == JTokenType.String && !string.IsNullOrWhiteSpace(argsToken.ToString())
                    ? JObject.Parse(argsToken.ToString())   // 有些 client 會把物件參數序列化成字串送來
                    : new JObject());
            string label = parameters["name"]?.ToString();

            UIDocument uidoc = _uiApp.ActiveUIDocument;
            if (uidoc == null)
                throw new Exception("目前沒有開啟中的文件。");
            Document doc = uidoc.Document;

            // ── 1. 組原始碼並解析 ─────────────────────────────────────
            bool fullClass = code.Contains("class " + ScriptClassName);
            string source = fullClass ? code : ScriptPrelude + code + ScriptPostlude;
            var tree = RCS.CSharpSyntaxTree.ParseText(
                source,
                new RCS.CSharpParseOptions(RCS.LanguageVersion.Latest),
                path: "AiScript.cs",
                encoding: Encoding.UTF8);

            var sw = Stopwatch.StartNew();
            var compilation = RCS.CSharpCompilation.Create(
                "AiScript_" + Guid.NewGuid().ToString("N"),
                new[] { tree },
                CollectScriptReferences(),
                new RCS.CSharpCompilationOptions(
                    RC.OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: RC.OptimizationLevel.Debug,
                    nullableContextOptions: RC.NullableContextOptions.Disable));

            // ── 2. 審圖：擋危險呼叫與明顯的無窮迴圈（防呆，不是沙箱）──────────
            var blocked = FindBlockedUsages(compilation, tree);
            if (blocked.Count > 0)
            {
                throw new Exception(
                    "程式碼含不允許的呼叫，未執行：\n" + string.Join("\n", blocked.Distinct().Take(20)));
            }

            // ── 3. 編譯到記憶體（PE + PDB，PDB 讓例外堆疊帶行號）────────────
            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            RCEmit.EmitResult emit = compilation.Emit(
                pe, pdb,
                options: new RCEmit.EmitOptions(debugInformationFormat: RCEmit.DebugInformationFormat.PortablePdb));

            var errors = emit.Diagnostics
                .Where(d => d.Severity == RC.DiagnosticSeverity.Error)
                .Select(FormatDiagnostic)
                .ToList();
            if (!emit.Success)
            {
                throw new Exception(
                    $"編譯失敗（{errors.Count} 個錯誤）：\n" + string.Join("\n", errors.Take(30)));
            }
            var warnings = emit.Diagnostics
                .Where(d => d.Severity == RC.DiagnosticSeverity.Warning && d.Id != "CS0162") // CS0162：外殼補的 return null 不可達，屬正常
                .Select(FormatDiagnostic)
                .Take(10)
                .ToList();
            long compileMs = sw.ElapsedMilliseconds;

            // ── 4. 載入可卸載的 AssemblyLoadContext ─────────────────────────
            var hostAlc = AssemblyLoadContext.GetLoadContext(typeof(CommandExecutor).Assembly) ?? AssemblyLoadContext.Default;
            var alc = new ScriptLoadContext(hostAlc);
            try
            {
                pe.Position = 0;
                pdb.Position = 0;
                Assembly asm = alc.LoadFromStream(pe, pdb);

                MethodInfo run = asm.GetType(ScriptClassName)?.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
                var ps = run?.GetParameters();
                if (run == null || ps.Length != 3
                    || ps[0].ParameterType != typeof(UIApplication)
                    || ps[1].ParameterType != typeof(Document)
                    || ps[2].ParameterType != typeof(JObject))
                {
                    throw new Exception(
                        "找不到進入點。完整類別寫法必須是：public static class AiScript { public static object Run(UIApplication uiapp, Document doc, JObject args) { ... } }");
                }

                // ── 5. 執行：TransactionGroup 包住，期間收集變更 ───────────────
                string groupName = string.IsNullOrWhiteSpace(label) ? "AI Script" : "AI Script: " + label;
                var collector = new ScriptChangeCollector(doc);
                object result = null;
                object changes;
                Exception scriptError = null;
                sw.Restart();

                // 不用 using：腳本若留下未結束的 Transaction，TransactionGroup 的 RollBack／Assimilate／Dispose
                // 都可能再丟例外，把真正的錯誤訊息蓋掉，所以每一步都自己判斷、自己吞掉收尾例外。
                var tg = new TransactionGroup(doc, groupName);
                try
                {
                    tg.Start();
                    _uiApp.Application.DocumentChanged += collector.OnChanged;
                    try
                    {
                        object raw = run.Invoke(null, new object[] { _uiApp, doc, args });
                        // 還原／合併之前就轉成 JSON：dryRun 還原後腳本新建的元件已不存在，
                        // LINQ 延遲查詢也必須在模型還原前列舉，否則拿到的是還原後的結果。
                        result = ToSerializableResult(raw);
                    }
                    catch (TargetInvocationException tie)
                    {
                        scriptError = tie.InnerException ?? tie;
                    }
                    catch (Exception ex)
                    {
                        scriptError = ex;
                    }
                    finally
                    {
                        _uiApp.Application.DocumentChanged -= collector.OnChanged;
                    }

                    // 腳本留下未結束的 Transaction（Start 後沒 Commit／RollBack）：此時 TransactionGroup
                    // 不能 RollBack 也不能 Assimilate（RevitAPI.xml：要等內層交易都結束），交給 Revit 收尾還原。
                    if (doc.IsModifiable)
                    {
                        string extra = scriptError == null ? "" : $"\n執行時另外發生：{scriptError.GetType().Name}: {scriptError.Message}\n{TrimStack(scriptError.StackTrace)}";
                        throw new Exception(
                            "腳本留下未結束的 Transaction（Start 後沒有 Commit 或 RollBack），變更不會保留。" +
                            "請用 using (var t = new Transaction(doc, \"...\")) { t.Start(); ...; t.Commit(); }。" + extra);
                    }

                    if (scriptError != null)
                    {
                        tg.RollBack();
                        throw new Exception(
                            $"執行失敗（模型已整批還原）：{scriptError.GetType().Name}: {scriptError.Message}\n{TrimStack(scriptError.StackTrace)}");
                    }

                    // 還原前先整理清單，否則新增的元件 RollBack 後就查不到類別與名稱。
                    changes = collector.Summarize();

                    if (dryRun) tg.RollBack();
                    else tg.Assimilate();
                }
                finally
                {
                    try
                    {
                        if (tg.HasStarted() && !tg.HasEnded() && !doc.IsModifiable) tg.RollBack();
                    }
                    catch (Exception ex) { Logger.Error("[execute_csharp] TransactionGroup 收尾 RollBack 失敗", ex); }
                    try { tg.Dispose(); }
                    catch (Exception ex) { Logger.Error("[execute_csharp] TransactionGroup Dispose 失敗", ex); }
                }
                long runMs = sw.ElapsedMilliseconds;

                return new
                {
                    Success = true,
                    DryRun = dryRun,
                    Kept = !dryRun,
                    UndoName = dryRun ? null : groupName,
                    Result = result,
                    Changes = changes,
                    Warnings = warnings,
                    CompileMs = compileMs,
                    RunMs = runMs
                };
            }
            finally
            {
                alc.Unload();
            }
        }

        /// <summary>
        /// 參照組件：Revit／本外掛／.NET 框架。依簡單名稱去重，本外掛實際載入的版本優先
        /// （例如 Newtonsoft.Json 必須與外掛用的是同一份，否則 JObject 型別對不上）。
        /// </summary>
        // 同一個 Revit 執行期間參照清單不變（外掛載入後才會用到），快取起來，
        // 免得每次呼叫都在 UI 執行緒上重讀幾百個組件的中繼資料。
        private static List<RC.MetadataReference> _scriptReferences;

        private static List<RC.MetadataReference> CollectScriptReferences()
        {
            return _scriptReferences ??= BuildScriptReferences();
        }

        private static List<RC.MetadataReference> BuildScriptReferences()
        {
            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void Add(string path)
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                string name = Path.GetFileNameWithoutExtension(path);
                if (!byName.ContainsKey(name)) byName[name] = path;
            }

            Add(typeof(object).Assembly.Location);
            Add(typeof(Document).Assembly.Location);
            Add(typeof(UIApplication).Assembly.Location);
            Add(typeof(JObject).Assembly.Location);

            if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
            {
                foreach (string p in tpa.Split(Path.PathSeparator)) Add(p);
            }

            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic) continue;
                string loc;
                try { loc = a.Location; } catch { continue; }
                Add(loc);
            }

            var refs = new List<RC.MetadataReference>();
            foreach (string path in byName.Values)
            {
                try { refs.Add(RC.MetadataReference.CreateFromFile(path)); }
                catch { /* 非受控或讀不到的檔案略過 */ }
            }
            return refs;
        }

        private static readonly string[] BlockedNamespacePrefixes =
        {
            "System.Net", "Microsoft.Win32", "System.Reflection.Emit", "System.Runtime.InteropServices"
        };

        private static readonly HashSet<string> BlockedTypes = new HashSet<string>
        {
            "System.Diagnostics.Process",
            "System.IO.FileStream", "System.IO.StreamWriter", "System.IO.BinaryWriter",
            // 強制回應對話框會卡住 MCP 回應，直到有人在 Revit 裡按掉
            "Autodesk.Revit.UI.TaskDialog", "System.Windows.MessageBox", "System.Windows.Forms.MessageBox"
        };

        private static readonly HashSet<string> FileSystemTypes = new HashSet<string>
        {
            "System.IO.File", "System.IO.Directory", "System.IO.FileInfo", "System.IO.DirectoryInfo"
        };

        private static readonly string[] AllowedFileMemberPrefixes =
        {
            "Read", "Exists", "Get", "Enumerate", "OpenRead", "OpenText"
        };

        private static List<string> FindBlockedUsages(RCS.CSharpCompilation compilation, RC.SyntaxTree tree)
        {
            var found = new List<string>();
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var node in root.DescendantNodes().OfType<RCSyntax.SimpleNameSyntax>())
            {
                RC.ISymbol sym = RC.ModelExtensions.GetSymbolInfo(model, node).Symbol;
                if (sym == null) continue;

                string ns = sym.ContainingNamespace?.ToDisplayString() ?? "";
                string typeName = sym is RC.INamedTypeSymbol nt ? nt.ToDisplayString() : sym.ContainingType?.ToDisplayString() ?? "";
                string where = Where(node);

                if (BlockedNamespacePrefixes.Any(p => ns == p || ns.StartsWith(p + ".")))
                    found.Add($"{where} 不允許使用 {ns}（網路、登錄檔、動態產生程式碼等）");
                else if (BlockedTypes.Contains(typeName))
                    found.Add($"{where} 不允許使用 {typeName}");
                else if (FileSystemTypes.Contains(typeName) && sym.Kind == RC.SymbolKind.Method
                         && !AllowedFileMemberPrefixes.Any(p => sym.Name.StartsWith(p)))
                    found.Add($"{where} 不允許寫入、刪除或搬移檔案：{typeName}.{sym.Name}");
                else if (sym.Kind == RC.SymbolKind.Method && typeName == "Autodesk.Revit.UI.Selection.Selection" && sym.Name.StartsWith("Pick"))
                    found.Add($"{where} 不允許 Selection.{sym.Name}：要等使用者在 Revit 裡點選，會卡住回應。請先選好元件，再用 uidoc.Selection.GetElementIds() 讀取");
                else if (sym.Kind == RC.SymbolKind.Method && sym.Name == "ShowDialog")
                    found.Add($"{where} 不允許 {typeName}.ShowDialog：強制回應視窗會卡住回應，直到有人在 Revit 裡關掉");
                else if (typeName == "System.Environment" && (sym.Name == "Exit" || sym.Name == "FailFast"))
                    found.Add($"{where} 不允許關閉程式：Environment.{sym.Name}");
            }

            // 明顯的無窮迴圈：Revit 主執行緒上沒辦法中止，只能強制關 Revit
            foreach (var w in root.DescendantNodes().OfType<RCSyntax.WhileStatementSyntax>())
                if (RC.CSharpExtensions.IsKind(w.Condition, RCS.SyntaxKind.TrueLiteralExpression))
                    found.Add($"{Where(w)} 不允許 while (true)，請改用有上限的迴圈");
            foreach (var d in root.DescendantNodes().OfType<RCSyntax.DoStatementSyntax>())
                if (RC.CSharpExtensions.IsKind(d.Condition, RCS.SyntaxKind.TrueLiteralExpression))
                    found.Add($"{Where(d)} 不允許 do ... while (true)，請改用有上限的迴圈");
            foreach (var f in root.DescendantNodes().OfType<RCSyntax.ForStatementSyntax>())
                if (f.Condition == null)
                    found.Add($"{Where(f)} 不允許沒有條件的 for (;;)，請改用有上限的迴圈");

            return found;
        }

        private static string Where(RC.SyntaxNode node)
        {
            var span = node.GetLocation().GetMappedLineSpan();
            return $"第 {span.StartLinePosition.Line + 1} 行";
        }

        private static string FormatDiagnostic(RC.Diagnostic d)
        {
            var span = d.Location.GetMappedLineSpan();
            string pos = d.Location.IsInSource
                ? $"第 {span.StartLinePosition.Line + 1} 行第 {span.StartLinePosition.Character + 1} 欄"
                : "（無位置）";
            return $"{pos} {d.Id}: {d.GetMessage()}";
        }

        private static string TrimStack(string stack)
        {
            if (string.IsNullOrEmpty(stack)) return "";
            // 只留腳本自己的堆疊框，並截掉反射呼叫之後的外掛框架
            var lines = stack.Split('\n')
                .Where(l => l.Contains(ScriptClassName))
                .Select(l => l.Trim())
                .Take(10)
                .ToList();
            return lines.Count > 0 ? string.Join("\n", lines) : stack.Split('\n').FirstOrDefault()?.Trim() ?? "";
        }

        private const int MaxResultDepth = 6;
        private const int MaxResultItems = 1000;

        /// <summary>
        /// 把回傳值轉成 JToken，讓它不再引用腳本組件裡的型別（之後才能卸載）。
        /// 刻意不用 JToken.FromObject：Newtonsoft 的預設 contract 快取是靜態的，會一直抓住腳本裡的
        /// 匿名型別，ALC 就永遠卸載不掉；它也會沿 Element → Document 遞迴走完所有屬性。
        /// Revit 物件一律轉成簡短描述（Element → Id／名稱／類別，ElementId → 數字，XYZ → [x,y,z] 英尺）。
        /// </summary>
        private static JToken ToSerializableResult(object value) => ToJson(value, 0);

        private static JToken ToJson(object value, int depth)
        {
            switch (value)
            {
                case null: return JValue.CreateNull();
                case string s: return new JValue(s);
                case bool or char or byte or sbyte or short or ushort or int or uint or long or ulong
                    or float or double or decimal or DateTime: return new JValue(value);
                case Enum e: return new JValue(e.ToString());
                case ElementId id: return new JValue(id.Value);
                case XYZ p: return new JArray(p.X, p.Y, p.Z);
                case Element el:
                    try { return new JObject { ["Id"] = el.Id.Value, ["Name"] = el.Name, ["Category"] = el.Category?.Name }; }
                    catch (Exception ex) { return new JValue("(無法讀取的元件：" + ex.Message + ")"); }
                case APIObject api: return new JValue(api.GetType().Name);
            }

            if (depth >= MaxResultDepth) return new JValue("(層數過深，已截斷)");

            if (value is System.Collections.IDictionary dict)
            {
                var o = new JObject();
                foreach (System.Collections.DictionaryEntry kv in dict)
                {
                    if (o.Count >= MaxResultItems) { o["…"] = "(超過 1000 筆，已截斷)"; break; }
                    o[kv.Key?.ToString() ?? "null"] = ToJson(kv.Value, depth + 1);
                }
                return o;
            }

            if (value is System.Collections.IEnumerable seq)
            {
                var a = new JArray();
                foreach (object item in seq)
                {
                    if (a.Count >= MaxResultItems) { a.Add("(超過 1000 筆，已截斷)"); break; }
                    a.Add(ToJson(item, depth + 1));
                }
                return a;
            }

            // 匿名物件或一般類別：讀公開實例屬性
            var obj = new JObject();
            foreach (PropertyInfo prop in value.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0) continue;
                try { obj[prop.Name] = ToJson(prop.GetValue(value), depth + 1); }
                catch (Exception ex) { obj[prop.Name] = "(讀取失敗：" + (ex.InnerException ?? ex).Message + ")"; }
            }
            return obj.Count > 0 ? obj : new JValue(value.ToString());
        }

        /// <summary>腳本專用的可卸載載入區；相依組件一律交給外掛自己的載入區解析，確保型別一致。</summary>
        private sealed class ScriptLoadContext : AssemblyLoadContext
        {
            private readonly AssemblyLoadContext _host;

            public ScriptLoadContext(AssemblyLoadContext host) : base("RevitMCP.AiScript", isCollectible: true)
            {
                _host = host;
            }

            protected override Assembly Load(AssemblyName assemblyName)
            {
                try { return _host.LoadFromAssemblyName(assemblyName); }
                catch { return null; }
            }
        }

        /// <summary>收集執行期間 DocumentChanged 回報的新增／修改／刪除元件。</summary>
        private sealed class ScriptChangeCollector
        {
            private readonly Document _doc;
            private readonly HashSet<long> _added = new HashSet<long>();
            private readonly HashSet<long> _modified = new HashSet<long>();
            private readonly HashSet<long> _deleted = new HashSet<long>();
            private readonly List<string> _transactions = new List<string>();

            public ScriptChangeCollector(Document doc) { _doc = doc; }

            public void OnChanged(object sender, DocumentChangedEventArgs e)
            {
                if (!e.GetDocument().Equals(_doc)) return;
                foreach (var id in e.GetAddedElementIds()) _added.Add(id.Value);
                foreach (var id in e.GetModifiedElementIds()) _modified.Add(id.Value);
                foreach (var id in e.GetDeletedElementIds()) _deleted.Add(id.Value);
                _transactions.AddRange(e.GetTransactionNames());
            }

            public object Summarize()
            {
                _modified.ExceptWith(_added);
                _modified.ExceptWith(_deleted);
                _added.ExceptWith(_deleted);

                return new
                {
                    AddedCount = _added.Count,
                    ModifiedCount = _modified.Count,
                    DeletedCount = _deleted.Count,
                    Transactions = _transactions.Distinct().ToList(),
                    Added = Describe(_added),
                    Modified = Describe(_modified),
                    Deleted = _deleted.Take(MaxListedIds).ToList(),
                    Truncated = _added.Count > MaxListedIds || _modified.Count > MaxListedIds || _deleted.Count > MaxListedIds
                };
            }

            private List<object> Describe(IEnumerable<long> ids)
            {
                var list = new List<object>();
                foreach (long id in ids.Take(MaxListedIds))
                {
                    Element el = _doc.GetElement(new ElementId(id));
                    list.Add(el == null
                        ? (object)new { Id = id }
                        : new { Id = id, Category = el.Category?.Name, Name = el.Name });
                }
                return list;
            }
        }
#endif
    }
}
