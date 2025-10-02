using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;

namespace ce
{
    class Program
    {
        static void Main(string[] args)
        {
            if (args.Length == 0)
            {
                Console.WriteLine("使い方: ce <file.cse> [-c]");
                return;
            }

            string inputFile = args[0];
            bool compileMode = args.Contains("-c");

            if (!File.Exists(inputFile))
            {
                Console.WriteLine($"エラー: ファイル {inputFile} が存在しません。");
                return;
            }

            string cseBaseName = Path.GetFileNameWithoutExtension(inputFile);
            string code = File.ReadAllText(inputFile, Encoding.UTF8);

            // --- Translator で変換 ---
            var outputs = Translator.TranslateToFiles(code, cseBaseName);

            // --- temp フォルダ作成 ---
            string tmpDir = Path.Combine(Path.GetTempPath(), "ce_temp_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);

            foreach (var kv in outputs)
            {
                string csPath = Path.Combine(tmpDir, kv.Key);
                File.WriteAllText(csPath, kv.Value, Encoding.UTF8);
            }

            string mainCsPath = Path.Combine(tmpDir, cseBaseName + ".cs");

            if (compileMode)
            {
                Console.WriteLine("C# コンパイルモード開始...");

                string exePath = Path.Combine(Directory.GetCurrentDirectory(), cseBaseName + ".exe");

                string cscPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "Microsoft.NET",
                    "Framework64",
                    "v4.0.30319",
                    "csc.exe"
                );

                if (!File.Exists(cscPath))
                {
                    Console.WriteLine("エラー: csc.exe が見つかりません。");
                    return;
                }

                string argsCsc = $"/out:\"{exePath}\" /target:exe \"{mainCsPath}\"";
                var otherCs = Directory.EnumerateFiles(tmpDir, "*.cs")
                    .Where(p => !p.Equals(mainCsPath, StringComparison.OrdinalIgnoreCase));
                foreach (var arg in otherCs) argsCsc += $" \"{arg}\"";

                var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = cscPath,
                    Arguments = argsCsc,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                });

                proc.WaitForExit();
                Console.WriteLine(proc.StandardOutput.ReadToEnd());
                Console.WriteLine(proc.StandardError.ReadToEnd());

                if (File.Exists(exePath))
                    Console.WriteLine($"コンパイル成功: {exePath}");
                else
                    Console.WriteLine("コンパイルに失敗しました。");
            }
            else
            {
                Console.WriteLine("インタプリタ実行開始...");
                try
                {
                    var provider = new Microsoft.CSharp.CSharpCodeProvider();
                    var parameters = new System.CodeDom.Compiler.CompilerParameters
                    {
                        GenerateInMemory = true,
                        TreatWarningsAsErrors = false,
                        GenerateExecutable = true
                    };
                    parameters.ReferencedAssemblies.Add("System.dll");
                    parameters.ReferencedAssemblies.Add("System.Core.dll");

                    var results = provider.CompileAssemblyFromSource(parameters, File.ReadAllText(mainCsPath, Encoding.UTF8));

                    if (results.Errors.HasErrors)
                    {
                        Console.WriteLine("コンパイルエラー:");
                        foreach (var err in results.Errors)
                            Console.WriteLine(err);
                        return;
                    }

                    var assembly = results.CompiledAssembly;
                    var entry = assembly.EntryPoint;
                    entry.Invoke(null, new object[] { new string[0] });
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"実行エラー: {ex.Message}");
                }
            }
        }
    }

    public static class Translator
    {
        private static readonly string[] DefaultUsings = new[] {
        "using System;",
        "using System.Collections.Generic;",
        "using System.Linq;",
        "using System.Text;",
        "using System.Threading.Tasks;"
    };

        public static Dictionary<string, string> TranslateToFiles(string source, string fileBaseName)
        {
            source = source.Replace("\r\n", "\n").Replace("\r", "\n");

            var classMap = ExtractClasses(source);
            string mainBody = RemoveClassBlocks(source);
            string translatedMainBody = TranslateBody(mainBody, fileBaseName, out HashSet<string> globalsDeclared);

            var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string mainCs = BuildMainFile(translatedMainBody, fileBaseName);
            outputs[fileBaseName + ".cs"] = mainCs;

            foreach (var kv in classMap)
            {
                string className = kv.Key;
                string classText = kv.Value;
                string classCs = TranslateClassToFile(className, classText, fileBaseName);
                outputs[className + ".cs"] = classCs;
            }

            return outputs;
        }

        private static Dictionary<string, string> ExtractClasses(string src)
        {
            var dict = new Dictionary<string, string>();
            var regex = new Regex(@"(^|\n)\s*class\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{", RegexOptions.Multiline);
            var matches = regex.Matches(src);
            foreach (Match m in matches)
            {
                string name = m.Groups[2].Value;
                int start = m.Index + m.Groups[1].Length;
                int braceOpen = src.IndexOf('{', start);
                if (braceOpen < 0) continue;
                int braceClose = FindMatchingBrace(src, braceOpen);
                if (braceClose < 0) continue;
                string classText = src.Substring(start, braceClose - start + 1);
                if (!dict.ContainsKey(name)) dict[name] = classText;
            }
            return dict;
        }

        private static string RemoveClassBlocks(string src)
        {
            var sb = new StringBuilder();
            var regex = new Regex(@"(^|\n)\s*class\s+([A-Za-z_][A-Za-z0-9_]*)\s*\{", RegexOptions.Multiline);
            var matches = regex.Matches(src).Cast<Match>().OrderBy(m => m.Index);
            int last = 0;
            foreach (var m in matches)
            {
                int start = m.Index + m.Groups[1].Length;
                int braceOpen = src.IndexOf('{', start);
                if (braceOpen < 0) continue;
                int braceClose = FindMatchingBrace(src, braceOpen);
                if (braceClose < 0) continue;
                sb.Append(src.Substring(last, start - last));
                last = braceClose + 1;
            }
            sb.Append(src.Substring(last));
            return sb.ToString();
        }

        private static int FindMatchingBrace(string s, int openIndex)
        {
            int depth = 0; bool inString = false; char stringChar = '\0';
            for (int i = openIndex; i < s.Length; i++)
            {
                char c = s[i];
                if (!inString && (c == '"' || c == '\''))
                {
                    inString = true; stringChar = c; continue;
                }
                else if (inString)
                {
                    if (c == stringChar)
                    {
                        int backslashes = 0; int j = i - 1;
                        while (j >= 0 && s[j] == '\\') { backslashes++; j--; }
                        if (backslashes % 2 == 0) inString = false;
                    }
                    continue;
                }

                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        private static string TranslateClassToFile(string className, string classSrc, string namespaceName)
        {
            int open = classSrc.IndexOf('{');
            if (open < 0) return "";
            int close = FindMatchingBrace(classSrc, open);
            if (close < 0) return "";
            string inner = classSrc.Substring(open + 1, close - open - 1);
            string translatedInner = TranslateClassInner(inner, className);

            var sb = new StringBuilder();
            foreach (var u in DefaultUsings) sb.AppendLine(u);
            sb.AppendLine();
            sb.AppendLine($"namespace {MakeSafeIdentifier(namespaceName)}");
            sb.AppendLine("{");
            sb.AppendLine($"    public class {MakeSafeIdentifier(className)}");
            sb.AppendLine("    {");
            foreach (var ln in translatedInner.Split('\n'))
                sb.AppendLine(ln.Length == 0 ? "" : "        " + ln);
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static string TranslateClassInner(string inner, string className)
        {
            var lines = SplitLinesPreserve(inner);
            var sb = new StringBuilder();
            var declared = new HashSet<string>(StringComparer.Ordinal);

            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line)) { sb.AppendLine(); continue; }

                var mInit = Regex.Match(line, @"^init\s*\((.*)\)\s*\{");
                if (mInit.Success)
                {
                    string args = mInit.Groups[1].Value.Trim();
                    sb.AppendLine($"public {className}({args}) {{");
                    continue;
                }

                string processed = line;
                processed = ReplacePrints(processed);
                processed = ReplaceControlShorthands(processed);

                var assign = Regex.Match(processed, @"^([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+);?$");
                if (assign.Success)
                {
                    string v = assign.Groups[1].Value;
                    if (!declared.Contains(v))
                    {
                        declared.Add(v);
                        string expr = assign.Groups[2].Value.Trim().TrimEnd(';');
                        string t = InferTypeFromExpr(expr);
                        processed = $"{t} {v} = {expr};";
                    }
                    else if (!processed.EndsWith(";")) processed = processed.TrimEnd(';') + ";";
                }
                else
                {
                    if (!processed.EndsWith("{") && !processed.EndsWith("}") && !processed.EndsWith(";"))
                        processed = processed + ";";
                }
                sb.AppendLine(processed);
            }
            return sb.ToString();
        }

        private static string TranslateBody(string body, string fileBaseName, out HashSet<string> declaredVars)
        {
            var lines = SplitLinesPreserve(body);
            var sb = new StringBuilder();
            declaredVars = new HashSet<string>(StringComparer.Ordinal);

            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line)) { sb.AppendLine(); continue; }

                if (line.StartsWith("im "))
                {
                    string rest = line.Substring(3).Trim().TrimEnd(';');
                    sb.AppendLine("using " + rest + ";");
                    continue;
                }

                if (line.StartsWith("//") || line.StartsWith("/*")) { sb.AppendLine(line); continue; }

                line = ReplacePrints(line);
                line = ReplaceControlShorthands(line);

                if (Regex.IsMatch(line, @"^(for|foreach)\s+[A-Za-z_][A-Za-z0-9_]*\s+in\s+.+\{$", RegexOptions.IgnoreCase))
                {
                    line = Regex.Replace(line, @"^(?:for|foreach)\s+([A-Za-z_][A-Za-z0-9_]*)\s+in\s+(.+)\{$", m => $"foreach (var {m.Groups[1].Value} in {m.Groups[2].Value.Trim()}) {{", RegexOptions.IgnoreCase);
                }

                var assign = Regex.Match(line, @"^([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.+);?$");
                if (assign.Success)
                {
                    string varName = assign.Groups[1].Value;
                    string expr = assign.Groups[2].Value.Trim().TrimEnd(';');
                    if (!declaredVars.Contains(varName))
                    {
                        declaredVars.Add(varName);
                        string t = InferTypeFromExpr(expr);
                        sb.AppendLine($"{t} {varName} = {expr};");
                        continue;
                    }
                    else if (!line.EndsWith(";")) line = line + ";";
                }

                if (!line.EndsWith("{") && !line.EndsWith("}") && !line.EndsWith(";")) line = line + ";";

                sb.AppendLine(line);
            }

            return sb.ToString();
        }

        private static string ReplacePrints(string line)
        {
            line = Regex.Replace(line, @"\benter\s*\((.*)\)", m => $"Console.WriteLine({m.Groups[1].Value})");
            line = Regex.Replace(line, @"\bprint\s*\((.*)\)", m => $"Console.Write({m.Groups[1].Value})");
            line = Regex.Replace(line, @"^enter\s+""([\s\S]*)""", m => $"Console.WriteLine(\"{m.Groups[1].Value}\")");
            line = Regex.Replace(line, @"^enter\s+'([\s\S]*)'", m => $"Console.WriteLine('{m.Groups[1].Value}')");
            line = Regex.Replace(line, @"^print\s+""([\s\S]*)""", m => $"Console.Write(\"{m.Groups[1].Value}\")");
            line = Regex.Replace(line, @"^print\s+'([\s\S]*)'", m => $"Console.Write('{m.Groups[1].Value}')");
            return line;
        }

        private static string ReplaceControlShorthands(string line)
        {
            line = Regex.Replace(line, @"^if\s+([^{}]+)\s*\{", m => $"if ({m.Groups[1].Value.Trim()}) {{");
            line = Regex.Replace(line, @"^while\s+([^{}]+)\s*\{", m => $"while ({m.Groups[1].Value.Trim()}) {{");
            line = Regex.Replace(line, @"^sw\s+([^{}]+)\s*\{", m => $"switch ({m.Groups[1].Value.Trim()}) {{");
            return line;
        }

        private static string InferTypeFromExpr(string expr)
        {
            expr = expr.Trim();
            if (Regex.IsMatch(expr, @"^@?\""[\s\S]*\""$") || Regex.IsMatch(expr, @"^'.*'$")) return "string";
            if (expr == "true" || expr == "false") return "bool";
            if (Regex.IsMatch(expr, @"^[+-]?\d+$")) return "int";
            if (Regex.IsMatch(expr, @"^[+-]?\d+\.\d+([eE][+-]?\d+)?$") || Regex.IsMatch(expr, @"^[+-]?\d+[eE][+-]?\d+$")) return "double";
            var mNew = Regex.Match(expr, @"^new\s+([A-Za-z_][A-Za-z0-9_<>]*)\s*\(.*\)$");
            if (mNew.Success) return mNew.Groups[1].Value;
            if (expr.StartsWith("new[]") || (expr.StartsWith("new ") && expr.Contains("{"))) return "var";
            return "var";
        }

        private static string BuildMainFile(string translatedBody, string fileBaseName)
        {
            var sb = new StringBuilder();
            foreach (var u in DefaultUsings) sb.AppendLine(u);
            sb.AppendLine();
            sb.AppendLine($"namespace {MakeSafeIdentifier(fileBaseName)}");
            sb.AppendLine("{");
            sb.AppendLine($"    public class {MakeSafeIdentifier(fileBaseName)}");
            sb.AppendLine("    {");
            sb.AppendLine("        public static void Main(string[] args)");
            sb.AppendLine("        {");
            foreach (var ln in translatedBody.Split('\n'))
                sb.AppendLine(ln.Length == 0 ? "" : "            " + ln);
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            return sb.ToString();
        }

        private static List<string> SplitLinesPreserve(string s)
        {
            var list = new List<string>();
            using (StringReader sr = new StringReader(s))
            {
                string l;
                while ((l = sr.ReadLine()) != null) list.Add(l);
            }
            return list;
        }

        private static string MakeSafeIdentifier(string s)
        {
            if (string.IsNullOrEmpty(s)) return "Program";
            var sb = new StringBuilder();
            foreach (char c in s) sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            if (!char.IsLetter(sb[0]) && sb[0] != '_') sb.Insert(0, '_');
            return sb.ToString();
        }
    }

}
