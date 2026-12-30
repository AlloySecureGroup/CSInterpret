// ============================================================================
//  CsInterp.cs : a single file C# script host for .NET Framework 4.8 / C# 5
// ----------------------------------------------------------------------------
//  Features
//    * MSBuild style property functions:  $([System.DateTime]::Now.Year)
//    * C# scripts and programs run by a built in interpreter (C# 5 subset)
//    * A small MSBuild-like project runner (.proj)
//    * A REPL
//    * A COM automation server (ProgID "CsInterp.Engine")
//
//  The interpreter writes no files and starts no processes. Only your script
//  can do that. The registry is written only by --register / --unregister.
//
//  Build with the compiler that ships in Windows (no SDK, no NuGet):
//
//    set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
//    %CSC% /nologo /out:CsInterp.exe CsInterp.cs
//
//  Optional DLL build (same source, for COM only deployments):
//
//    %CSC% /nologo /target:library /out:CsInterp.dll CsInterp.cs
//
//  SECURITY: scripts, property functions and project files run with the full
//  rights of the current user. There is no sandbox. Only run input you trust.
// ============================================================================

using System;
using System.Collections;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

[assembly: AssemblyTitle("CsInterp")]
[assembly: AssemblyDescription("C# 5 script interpreter, property function evaluator and COM server")]
[assembly: AssemblyVersion("1.0.0.0")]
// Types are hidden from COM unless they opt in with [ComVisible(true)].
[assembly: ComVisible(false)]
[assembly: Guid("7C1E5B52-2F0B-4E7B-9E3A-1D6C4A8B9F10")]

namespace CsInterp
{
    // ========================================================================
    //  Text helpers
    // ========================================================================

    internal static class Text
    {
        /// <summary>Culture invariant conversion, with MSBuild list rules for sequences.</summary>
        public static string ToText(object value)
        {
            if (value == null) return "";
            string s = value as string;
            if (s != null) return s;
            IEnumerable list = value as IEnumerable;
            if (list != null)
            {
                return string.Join(";", list.Cast<object>().Select(x => ToText(x)).ToArray());
            }
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Given the index of an opening quote, returns the index just after the
        /// closing quote. No escape processing (MSBuild quoting rules).
        /// </summary>
        public static int SkipQuoted(string s, int i)
        {
            char quote = s[i];
            int end = s.IndexOf(quote, i + 1);
            if (end < 0) throw new FormatException("Unterminated quote in: " + s);
            return end + 1;
        }

        /// <summary>Returns the index of the bracket that closes the one at 'open'.</summary>
        public static int FindClose(string s, int open)
        {
            int depth = 0;
            int i = open;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\'' || c == '"' || c == '`') { i = SkipQuoted(s, i); continue; }
                if (c == '(' || c == '[') depth++;
                else if (c == ')' || c == ']')
                {
                    depth--;
                    if (depth == 0) return i;
                }
                i++;
            }
            throw new FormatException("Unbalanced brackets in: " + s);
        }
    }

    // ========================================================================
    //  Property functions
    // ========================================================================

    /// <summary>An unquoted argument such as 42, true or null. Typed during binding.</summary>
    internal sealed class Literal
    {
        public readonly string Value;
        public Literal(string value) { Value = value; }
    }

    /// <summary>Intrinsic functions reachable as $([MSBuild]::Name(...)).</summary>
    public static class MSBuildIntrinsics
    {
        public static long Add(long a, long b) { return checked(a + b); }
        public static double Add(double a, double b) { return a + b; }
        public static long Subtract(long a, long b) { return checked(a - b); }
        public static double Subtract(double a, double b) { return a - b; }
        public static long Multiply(long a, long b) { return checked(a * b); }
        public static double Multiply(double a, double b) { return a * b; }
        public static long Divide(long a, long b) { return a / b; }
        public static double Divide(double a, double b) { return a / b; }
        public static long Modulo(long a, long b) { return a % b; }
        public static double Modulo(double a, double b) { return a % b; }
        public static int BitwiseOr(int a, int b) { return a | b; }
        public static int BitwiseAnd(int a, int b) { return a & b; }

        public static string ValueOrDefault(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value;
        }

        public static string EnsureTrailingSlash(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            char last = path[path.Length - 1];
            if (last == '\\' || last == '/') return path;
            return path + Path.DirectorySeparatorChar;
        }

        public static object GetRegistryValue(string key, string name)
        {
            return Registry.GetValue(key, name, null);
        }

        public static bool VersionEquals(string a, string b) { return Version.Parse(a) == Version.Parse(b); }
        public static bool VersionGreaterThan(string a, string b) { return Version.Parse(a) > Version.Parse(b); }
        public static bool VersionLessThan(string a, string b) { return Version.Parse(a) < Version.Parse(b); }
    }

    /// <summary>
    /// Evaluates $(Name), $(Name.Member(...)), $([Type]::Member(...)) and
    /// $(Registry:HIVE\Key@Value) by parsing the text and using reflection.
    /// Nothing is compiled, so this path is fast and allocates no assemblies.
    /// </summary>
    public sealed class PropertyEvaluator
    {
        private readonly Dictionary<string, string> _props =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public void Set(string name, string value) { _props[name] = value ?? ""; }

        /// <summary>Property lookup. Falls back to environment variables, then "".</summary>
        public string Get(string name)
        {
            string value;
            if (_props.TryGetValue(name, out value)) return value;
            return Environment.GetEnvironmentVariable(name) ?? "";
        }

        /// <summary>Replaces every $(...) in the text with its string value.</summary>
        public string Expand(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            StringBuilder result = new StringBuilder();
            int pos = 0;
            while (true)
            {
                int start = text.IndexOf("$(", pos, StringComparison.Ordinal);
                if (start < 0) break;
                int end = Text.FindClose(text, start + 1);
                result.Append(text, pos, start - pos);
                result.Append(Text.ToText(EvaluateBody(text.Substring(start + 2, end - start - 2))));
                pos = end + 1;
            }
            result.Append(text, pos, text.Length - pos);
            return result.ToString();
        }

        /// <summary>
        /// Like Expand, but when the whole input is one $(...) the raw object is
        /// returned (int, DateTime, array...) instead of its string form.
        /// </summary>
        public object Evaluate(string text)
        {
            string t = (text ?? "").Trim();
            if (t.StartsWith("$(", StringComparison.Ordinal) && Text.FindClose(t, 1) == t.Length - 1)
                return EvaluateBody(t.Substring(2, t.Length - 3));
            return Expand(text);
        }

        // ---- Parser ---------------------------------------------------------

        private object EvaluateBody(string body)
        {
            string s = body.Trim();
            if (s.StartsWith("Registry:", StringComparison.OrdinalIgnoreCase))
                return ReadRegistry(Expand(s.Substring("Registry:".Length)));

            int i = 0;
            object current;
            if (s.StartsWith("[", StringComparison.Ordinal))
            {
                // Static call: [Full.Type.Name]::Member
                int close = s.IndexOf(']');
                if (close < 0 || string.CompareOrdinal(s, close + 1, "::", 0, 2) != 0)
                    throw new FormatException("Expected [Type]::Member in $(" + body + ")");
                Type type = ResolveType(s.Substring(1, close - 1));
                i = close + 3;
                string name = ReadName(s, ref i);
                current = Member(type, null, name, ReadArguments(s, ref i, '('));
            }
            else
            {
                string name = ReadName(s, ref i);
                current = Get(name);
            }

            // Member chain: .Name  .Name(args)  [index]
            while (i < s.Length)
            {
                if (char.IsWhiteSpace(s[i])) { i++; continue; }
                if (current == null)
                    throw new InvalidOperationException("Null reference in $(" + body + ")");

                if (s[i] == '.')
                {
                    i++;
                    string name = ReadName(s, ref i);
                    current = Member(current.GetType(), current, name, ReadArguments(s, ref i, '('));
                }
                else if (s[i] == '[')
                {
                    object[] index = ReadArguments(s, ref i, '[');
                    Array array = current as Array;
                    if (array != null)
                        current = array.GetValue(int.Parse(Text.ToText(Plain(index[0])), CultureInfo.InvariantCulture));
                    else
                        current = Member(current.GetType(), current, current is string ? "Chars" : "Item", index);
                }
                else
                {
                    throw new FormatException("Unexpected '" + s[i] + "' in $(" + body + ")");
                }
            }
            return current;
        }

        private static string ReadName(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            int start = i;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '-')) i++;
            if (i == start) throw new FormatException("Expected a name in: " + s);
            return s.Substring(start, i - start);
        }

        /// <summary>Returns null when there is no argument list (property or field access).</summary>
        private object[] ReadArguments(string s, ref int i, char open)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length || s[i] != open) return null;

            int close = Text.FindClose(s, i);
            string inner = s.Substring(i + 1, close - i - 1);
            i = close + 1;

            List<object> args = new List<object>();
            if (inner.Trim().Length == 0) return args.ToArray();

            int depth = 0, from = 0, k = 0;
            while (k < inner.Length)
            {
                char c = inner[k];
                if (c == '\'' || c == '"' || c == '`') { k = Text.SkipQuoted(inner, k); continue; }
                if (c == '(' || c == '[') depth++;
                else if (c == ')' || c == ']') depth--;
                else if (c == ',' && depth == 0)
                {
                    args.Add(Argument(inner.Substring(from, k - from)));
                    from = k + 1;
                }
                k++;
            }
            args.Add(Argument(inner.Substring(from)));
            return args.ToArray();
        }

        private object Argument(string raw)
        {
            string a = raw.Trim();
            if (a.Length >= 2 && (a[0] == '\'' || a[0] == '"' || a[0] == '`') && Text.SkipQuoted(a, 0) == a.Length)
                return Expand(a.Substring(1, a.Length - 2));
            if (a.StartsWith("$(", StringComparison.Ordinal)) return Evaluate(a);
            return new Literal(Expand(a));
        }

        private static object ReadRegistry(string spec)
        {
            int at = spec.IndexOf('@');
            string key = at < 0 ? spec : spec.Substring(0, at);
            string name = at < 0 ? null : spec.Substring(at + 1);
            return Text.ToText(Registry.GetValue(key, name, null));
        }

        // ---- Reflection binder ----------------------------------------------

        private static readonly Dictionary<string, Type> Aliases = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
        {
            { "MSBuild", typeof(MSBuildIntrinsics) },
            { "string", typeof(string) }, { "int", typeof(int) }, { "long", typeof(long) },
            { "bool", typeof(bool) }, { "double", typeof(double) }, { "char", typeof(char) },
            { "decimal", typeof(decimal) }, { "object", typeof(object) }
        };

        private static Type ResolveType(string name)
        {
            name = name.Trim();
            Type type;
            if (Aliases.TryGetValue(name, out type)) return type;
            type = Type.GetType(name, false, true);
            if (type != null) return type;
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                type = asm.GetType(name, false, true);
                if (type != null) return type;
            }
            throw new TypeLoadException("Type not found: " + name);
        }

        private static object Plain(object arg)
        {
            Literal lit = arg as Literal;
            return lit == null ? arg : lit.Value;
        }

        /// <summary>Invokes a method, or reads a property or field when args is null.</summary>
        private static object Member(Type type, object target, string name, object[] args)
        {
            BindingFlags flags = BindingFlags.Public | BindingFlags.IgnoreCase | BindingFlags.FlattenHierarchy |
                                 (target == null ? BindingFlags.Static : BindingFlags.Instance);
            List<MethodBase> candidates = new List<MethodBase>();

            bool construct = target == null && args != null && name.Equals("new", StringComparison.OrdinalIgnoreCase);
            // System.String has no String(string) constructor; MSBuild allows it anyway.
            if (construct && type == typeof(string) && args.Length == 1) return Text.ToText(Plain(args[0]));

            if (construct)
            {
                candidates.AddRange(type.GetConstructors());
            }
            else
            {
                if (args == null)
                {
                    PropertyInfo prop = type.GetProperties(flags).FirstOrDefault(
                        p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && p.GetIndexParameters().Length == 0);
                    if (prop != null) return prop.GetValue(target, null);
                    FieldInfo field = type.GetField(name, flags);
                    if (field != null) return field.GetValue(target);
                }
                // Indexers appear as get_Item / get_Chars.
                bool indexer = args != null && (name == "Item" || name == "Chars");
                string wanted = indexer ? "get_" + name : name;
                candidates.AddRange(type.GetMethods(flags)
                    .Where(m => m.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    .Cast<MethodBase>());
            }

            object[] actual = args ?? new object[0];
            MethodBase best = null;
            object[] bestArgs = null;
            int bestScore = int.MaxValue;
            foreach (MethodBase method in candidates)
            {
                object[] converted;
                int score;
                if (TryBind(method, actual, out converted, out score) && score < bestScore)
                {
                    best = method;
                    bestArgs = converted;
                    bestScore = score;
                }
            }
            if (best == null)
                throw new MissingMethodException("No matching member " + type.FullName + "." + name +
                                                 " with " + actual.Length + " argument(s)");
            try
            {
                ConstructorInfo ctor = best as ConstructorInfo;
                return ctor != null ? ctor.Invoke(bestArgs) : best.Invoke(target, bestArgs);
            }
            catch (TargetInvocationException ex)
            {
                throw new InvalidOperationException(name + " failed: " + ex.InnerException.Message, ex.InnerException);
            }
        }

        /// <summary>Scores an overload. Lower is better.</summary>
        private static bool TryBind(MethodBase method, object[] args, out object[] converted, out int score)
        {
            converted = null;
            score = 0;
            if (method.ContainsGenericParameters) return false;
            ParameterInfo[] ps = method.GetParameters();
            if (ps.Any(p => p.ParameterType.IsByRef || p.ParameterType.IsPointer ||
                            p.ParameterType.Name.EndsWith("Span`1", StringComparison.Ordinal))) return false;

            bool isParams = ps.Length > 0 && ps[ps.Length - 1].IsDefined(typeof(ParamArrayAttribute), false);

            // Normal form: one argument per parameter, trailing optionals allowed.
            if (args.Length <= ps.Length)
            {
                object[] result = new object[ps.Length];
                bool ok = true;
                for (int i = 0; i < ps.Length && ok; i++)
                {
                    int cost = 0;
                    if (i < args.Length) ok = TryConvert(args[i], ps[i].ParameterType, out result[i], out cost);
                    else if (ps[i].IsOptional) { result[i] = ps[i].DefaultValue; cost = 50; }
                    else ok = false;
                    score += cost;
                }
                if (ok) { converted = result; return true; }
            }

            // Expanded form of a params array, for example Path.Combine or String.Format.
            if (isParams && args.Length >= ps.Length - 1)
            {
                int fixedCount = ps.Length - 1;
                Type element = ps[fixedCount].ParameterType.GetElementType();
                object[] result = new object[ps.Length];
                Array rest = Array.CreateInstance(element, args.Length - fixedCount);
                score = 500;
                for (int i = 0; i < args.Length; i++)
                {
                    object value;
                    int cost;
                    Type wanted = i < fixedCount ? ps[i].ParameterType : element;
                    if (!TryConvert(args[i], wanted, out value, out cost)) return false;
                    score += cost;
                    if (i < fixedCount) result[i] = value;
                    else rest.SetValue(value, i - fixedCount);
                }
                result[fixedCount] = rest;
                converted = result;
                return true;
            }
            return false;
        }

        /// <summary>Numeric preference order, used for scoring and tie breaking.</summary>
        private static readonly Type[] NumericOrder =
        {
            typeof(int), typeof(long), typeof(double), typeof(decimal), typeof(float),
            typeof(uint), typeof(ulong), typeof(short), typeof(ushort), typeof(byte), typeof(sbyte)
        };

        private static bool TryConvert(object arg, Type wanted, out object value, out int cost)
        {
            value = null;
            cost = 0;
            Type target = Nullable.GetUnderlyingType(wanted) ?? wanted;
            Literal lit = arg as Literal;
            object source = arg;

            if (lit != null)
            {
                if (lit.Value.Equals("null", StringComparison.OrdinalIgnoreCase))
                    return !wanted.IsValueType || Nullable.GetUnderlyingType(wanted) != null;

                if (target == typeof(object))
                {
                    int i; double d; bool b;
                    if (int.TryParse(lit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out i)) value = i;
                    else if (double.TryParse(lit.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) value = d;
                    else if (bool.TryParse(lit.Value, out b)) value = b;
                    else value = lit.Value;
                    cost = 500;
                    return true;
                }
                source = lit.Value;
            }

            if (source == null) return !wanted.IsValueType;

            if (source.GetType() == target)
            {
                value = source;
                // An unquoted literal prefers numeric and bool parameters over string.
                cost = lit != null ? 800 : 0;
                return true;
            }
            if (target.IsInstanceOfType(source))
            {
                value = source;
                cost = target == typeof(object) ? 500 : 100;
                return true;
            }

            string s = source as string;
            try
            {
                if (target == typeof(string))
                {
                    value = Text.ToText(source);
                    cost = 2000;
                    return true;
                }
                if (target.IsEnum)
                {
                    if (s == null) return false;
                    // Accept "Ordinal" or "System.StringComparison.Ordinal" or "A|B".
                    string names = string.Join(",", s.Split('|', ',')
                        .Select(n => n.Trim().Split('.').Last()).ToArray());
                    value = Enum.Parse(target, names, true);
                    cost = 400;
                    return true;
                }
                if (target == typeof(char))
                {
                    if (s == null || s.Length != 1) return false;
                    value = s[0];
                    cost = 300;
                    return true;
                }
                if (source is IConvertible && (target.IsPrimitive || target == typeof(decimal) || target == typeof(DateTime)))
                {
                    // Never silently round a floating point value to an integer.
                    if (source is double && target != typeof(float) && target != typeof(decimal)) return false;
                    value = Convert.ChangeType(source, target, CultureInfo.InvariantCulture);
                    int rank = Array.IndexOf(NumericOrder, target);
                    cost = (s != null && lit == null ? 1000 : 100) + (rank < 0 ? 50 : rank);
                    return true;
                }
            }
            catch (FormatException) { return false; }
            catch (OverflowException) { return false; }
            catch (ArgumentException) { return false; }
            catch (InvalidCastException) { return false; }
            return false;
        }
    }

    // ========================================================================
    //  Lexer
    // ========================================================================

    /// <summary>Syntax error, or a language feature the interpreter does not support.</summary>
    public sealed class ScriptCompileException : Exception
    {
        public ScriptCompileException(string message) : base(message) { }
    }

    internal enum Kind { Name, Number, String, Char, Symbol, End }

    internal sealed class Token
    {
        public Kind Kind;
        public string Text;   // source text of names and symbols
        public object Value;  // decoded value of literals
        public string File;
        public int Line, Column, Position, Length;

        public string Where { get { return File + "(" + Line + "," + Column + ")"; } }
    }

    internal static class Lexer
    {
        // ">>" and ">>=" are deliberately absent so that List<List<int>> lexes
        // as two closing brackets. The parser joins adjacent tokens for shifts.
        private static readonly string[] Symbols =
        {
            "<<=", "??", "++", "--", "&&", "||", "==", "!=", "<=", ">=", "+=", "-=", "*=", "/=", "%=",
            "&=", "|=", "^=", "<<", "=>", "::", "->"
        };

        public static List<Token> Lex(string s, string file, Action<string, string> directive)
        {
            List<Token> tokens = new List<Token>();
            int i = 0, line = 1, lineStart = 0;
            while (i < s.Length)
            {
                char c = s[i];
                char n = i + 1 < s.Length ? s[i + 1] : '\0';
                if (c == '\n') { i++; line++; lineStart = i; continue; }
                if (char.IsWhiteSpace(c) || c == '\uFEFF') { i++; continue; }
                if (c == '/' && n == '/')
                {
                    while (i < s.Length && s[i] != '\n') i++;
                    continue;
                }
                if (c == '/' && n == '*')
                {
                    int end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? s.Length : end + 2;
                    for (; i < end; i++) if (s[i] == '\n') { line++; lineStart = i + 1; }
                    continue;
                }
                if (c == '#' && s.Substring(lineStart, i - lineStart).Trim().Length == 0)
                {
                    // Preprocessor line: #r and #load act, everything else is ignored.
                    int end = s.IndexOf('\n', i);
                    if (end < 0) end = s.Length;
                    Match m = Regex.Match(s.Substring(i, end - i), "^#(r|load)\\s+\"([^\"]+)\"");
                    if (m.Success) directive(m.Groups[1].Value, m.Groups[2].Value);
                    else if (Regex.IsMatch(s.Substring(i, end - i), "^#(if|else|elif|endif|define|undef)\\b"))
                        throw new ScriptCompileException(file + "(" + line + ",1): error: conditional compilation is not supported");
                    i = end;
                    continue;
                }

                Token t = new Token { File = file, Line = line, Column = i - lineStart + 1, Position = i };
                int start = i;
                if (c == '@' && n == '"')
                {
                    StringBuilder sb = new StringBuilder();
                    for (i += 2; ; i++)
                    {
                        if (i >= s.Length) throw Error(t, "unterminated string");
                        if (s[i] == '"')
                        {
                            if (i + 1 < s.Length && s[i + 1] == '"') { sb.Append('"'); i++; continue; }
                            i++;
                            break;
                        }
                        if (s[i] == '\n') { line++; lineStart = i + 1; }
                        sb.Append(s[i]);
                    }
                    t.Kind = Kind.String;
                    t.Value = sb.ToString();
                }
                else if (c == '"' || c == '\'')
                {
                    StringBuilder sb = new StringBuilder();
                    for (i++; ; )
                    {
                        if (i >= s.Length || s[i] == '\n') throw Error(t, "unterminated literal");
                        if (s[i] == c) { i++; break; }
                        if (s[i] == '\\') sb.Append(Escape(s, ref i, t));
                        else sb.Append(s[i++]);
                    }
                    if (c == '"') { t.Kind = Kind.String; t.Value = sb.ToString(); }
                    else
                    {
                        if (sb.Length != 1) throw Error(t, "bad char literal");
                        t.Kind = Kind.Char;
                        t.Value = sb[0];
                    }
                }
                else if (char.IsDigit(c) || (c == '.' && char.IsDigit(n)))
                {
                    t.Kind = Kind.Number;
                    t.Value = Number(s, ref i, t);
                }
                else if (char.IsLetter(c) || c == '_' || c == '@')
                {
                    i++;
                    while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                    t.Kind = Kind.Name;
                }
                else
                {
                    string symbol = Symbols.FirstOrDefault(x => string.CompareOrdinal(s, i, x, 0, x.Length) == 0);
                    i += symbol == null ? 1 : symbol.Length;
                    t.Kind = Kind.Symbol;
                }
                t.Length = i - start;
                t.Text = s.Substring(start, t.Length);
                tokens.Add(t);
            }
            tokens.Add(new Token { Kind = Kind.End, Text = "<end>", File = file, Line = line, Column = 1, Position = i });
            return tokens;
        }

        private static ScriptCompileException Error(Token t, string message)
        {
            return new ScriptCompileException(t.Where + ": error: " + message);
        }

        private static string Escape(string s, ref int i, Token t)
        {
            if (i + 1 >= s.Length) throw Error(t, "bad escape");
            char c = s[i + 1];
            i += 2;
            switch (c)
            {
                case 'n': return "\n";
                case 'r': return "\r";
                case 't': return "\t";
                case '0': return "\0";
                case 'a': return "\a";
                case 'b': return "\b";
                case 'f': return "\f";
                case 'v': return "\v";
                case '\\': return "\\";
                case '"': return "\"";
                case '\'': return "'";
                case 'u':
                case 'x':
                    int start = i;
                    while (i < s.Length && i - start < 4 && Uri.IsHexDigit(s[i])) i++;
                    if (i == start) throw Error(t, "bad escape");
                    return ((char)Convert.ToInt32(s.Substring(start, i - start), 16)).ToString();
                default: throw Error(t, "unknown escape \\" + c);
            }
        }

        private static object Number(string s, ref int i, Token t)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            int start = i;
            bool hex = string.Compare(s, i, "0x", 0, 2, StringComparison.OrdinalIgnoreCase) == 0;
            bool real = false;
            if (hex)
            {
                i += 2;
                while (i < s.Length && Uri.IsHexDigit(s[i])) i++;
            }
            else
            {
                while (i < s.Length && char.IsDigit(s[i])) i++;
                if (i + 1 < s.Length && s[i] == '.' && char.IsDigit(s[i + 1]))
                {
                    real = true;
                    i++;
                    while (i < s.Length && char.IsDigit(s[i])) i++;
                }
                if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
                {
                    real = true;
                    i++;
                    if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
                    while (i < s.Length && char.IsDigit(s[i])) i++;
                }
            }
            string digits = s.Substring(start, i - start);
            int suffixStart = i;
            while (i < s.Length && "uUlLfFdDmM".IndexOf(s[i]) >= 0) i++;
            string suffix = s.Substring(suffixStart, i - suffixStart).ToLowerInvariant();
            try
            {
                if (suffix == "m") return decimal.Parse(digits, NumberStyles.Float, inv);
                if (suffix == "f") return float.Parse(digits, inv);
                if (suffix == "d" || real) return double.Parse(digits, inv);
                ulong value = hex ? Convert.ToUInt64(digits.Substring(2), 16) : ulong.Parse(digits, inv);
                if (suffix == "ul" || suffix == "lu") return value;
                if (suffix == "u") { if (value <= uint.MaxValue) return (uint)value; return value; }
                if (suffix == "l") { if (value <= long.MaxValue) return (long)value; return value; }
                if (value <= int.MaxValue) return (int)value;
                if (value <= uint.MaxValue) return (uint)value;
                if (value <= long.MaxValue) return (long)value;
                return value;
            }
            catch (FormatException) { throw Error(t, "bad number " + digits); }
            catch (OverflowException) { throw Error(t, "number too large " + digits); }
        }
    }

    // ========================================================================
    //  Runtime model
    // ========================================================================

    internal sealed class Variable
    {
        public object Value;
        public Type Type; // null means untyped (lambda parameter)
    }

    /// <summary>A lexical scope. Lambdas capture it, which gives closures.</summary>
    internal sealed class Scope
    {
        private readonly Scope _parent;
        private Dictionary<string, Variable> _vars;

        public Scope(Scope parent) { _parent = parent; }

        public Variable Find(string name)
        {
            for (Scope s = this; s != null; s = s._parent)
            {
                Variable v;
                if (s._vars != null && s._vars.TryGetValue(name, out v)) return v;
            }
            return null;
        }

        public Variable Declare(string name, Type type, object value)
        {
            if (_vars == null) _vars = new Dictionary<string, Variable>();
            Variable v = new Variable { Type = type, Value = value };
            _vars[name] = v;
            return v;
        }
    }

    /// <summary>Execution context of one function invocation or block.</summary>
    internal sealed class Context
    {
        public Runtime Runtime;
        public Scope Scope;
        public ScriptObject This;
        public ScriptClass Class;   // class whose members are visible unqualified
        public object ReturnValue;
        public Exception Caught;    // for "throw;"
        public int Depth;

        public Context Child()
        {
            Context c = (Context)MemberwiseClone();
            c.Scope = new Scope(Scope);
            return c;
        }
    }

    internal enum Signal { None, Break, Continue, Return }

    internal sealed class Parameter
    {
        public string Name;
        public TypeName Type;
        public bool ByRef, IsOut, IsParams;
        public Expr Default;
    }

    /// <summary>A method, constructor, accessor, local function or lambda body.</summary>
    internal sealed class Function
    {
        public string Name;
        public bool IsStatic;
        public TypeName ReturnType; // null for lambdas and constructors
        public List<Parameter> Parameters = new List<Parameter>();
        public Stmt Body;
        public Expr Expression;     // expression bodied lambda
    }

    internal sealed class Member
    {
        public string Name;
        public bool IsStatic;
        public TypeName Type;
        public Expr Initializer;
        public Function Getter, Setter; // both null for fields and auto properties
    }

    internal sealed class ScriptClass
    {
        public string Name;
        public bool IsEnum;
        public readonly List<Member> Members = new List<Member>();
        public readonly List<Function> Methods = new List<Function>();
        public readonly List<Function> Constructors = new List<Function>();
        public readonly Dictionary<string, Variable> Statics = new Dictionary<string, Variable>();
        public readonly List<ScriptEnum> Values = new List<ScriptEnum>();
        public bool StaticsReady;

        public Member FindMember(string name) { return Members.FirstOrDefault(m => m.Name == name); }
        public List<Function> FindMethods(string name) { return Methods.Where(m => m.Name == name).ToList(); }
    }

    /// <summary>A value of an enum declared in a script.</summary>
    internal sealed class ScriptEnum : IComparable
    {
        public string Name;
        public int Value;
        public ScriptClass Class;

        public override string ToString() { return Name ?? Value.ToString(CultureInfo.InvariantCulture); }
        public override int GetHashCode() { return Value; }
        public override bool Equals(object o)
        {
            ScriptEnum e = o as ScriptEnum;
            return e != null && e.Class == Class && e.Value == Value;
        }
        public int CompareTo(object o) { return Value.CompareTo(((ScriptEnum)o).Value); }
    }

    /// <summary>An instance of a class declared in a script. Not a real CLR type.</summary>
    internal sealed class ScriptObject
    {
        public ScriptClass Class;
        public Runtime Runtime;
        public readonly Dictionary<string, Variable> Fields = new Dictionary<string, Variable>();

        private bool TryCall(string name, object[] args, out object result)
        {
            result = null;
            Function f = Class.Methods.FirstOrDefault(m => m.Name == name && !m.IsStatic && m.Parameters.Count == args.Length);
            if (f == null) return false;
            result = Runtime.Call(f, Class, this, args, null, 0);
            return true;
        }

        public override string ToString()
        {
            object r;
            return TryCall("ToString", new object[0], out r) ? (string)r : Class.Name;
        }
        public override bool Equals(object o)
        {
            object r;
            return TryCall("Equals", new[] { o }, out r) ? (bool)r : ReferenceEquals(this, o);
        }
        public override int GetHashCode()
        {
            object r;
            return TryCall("GetHashCode", new object[0], out r) ? (int)r : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
        }
    }

    /// <summary>A lambda or method group: code plus the scope it closed over.</summary>
    internal sealed class Closure
    {
        public Function Function;
        public Context Context;

        public object Invoke(object[] args)
        {
            return Context.Runtime.Call(Function, Context.Class, Context.This, args, Context.Scope, Context.Depth);
        }
    }

    // Values that names can evaluate to which are not ordinary objects.
    internal sealed class TypeValue { public Type Type; public ScriptClass Script; }
    internal sealed class NamespaceValue { public string Name; }

    internal sealed class MethodGroup
    {
        public object Target;          // .NET instance, or null for static
        public Type Type;              // .NET declaring type
        public string Name;
        public Type[] TypeArguments;
        public List<Function> Script;  // script methods, when not a .NET group
        public ScriptClass Class;
        public ScriptObject This;
    }

    // ========================================================================
    //  Type names, conversions and the .NET binder
    // ========================================================================

    internal sealed class TypeName
    {
        public string Name;                               // possibly dotted
        public List<TypeName> Arguments = new List<TypeName>();
        public List<int> Arrays = new List<int>();        // ranks, outermost first
        public bool Nullable;
        public bool IsVar { get { return Name == "var" && Arrays.Count == 0; } }
    }

    internal static class Convertor
    {
        private static readonly TypeCode[] Numeric =
        {
            TypeCode.SByte, TypeCode.Byte, TypeCode.Int16, TypeCode.UInt16, TypeCode.Int32,
            TypeCode.UInt32, TypeCode.Int64, TypeCode.UInt64, TypeCode.Single, TypeCode.Double, TypeCode.Decimal
        };

        public static bool IsNumber(object o)
        {
            if (o is int || o is long || o is double || o is char) return true;
            return o != null && !o.GetType().IsEnum && Numeric.Contains(System.Type.GetTypeCode(o.GetType()));
        }

        /// <summary>Implicit conversion. Returns false when C# would need a cast.</summary>
        public static bool TryImplicit(object value, Type type, out object result, out int cost)
        {
            result = value;
            cost = 0;
            if (type == null) return true;
            if (type.IsByRef) type = type.GetElementType();
            if (value == null) return !type.IsValueType || System.Nullable.GetUnderlyingType(type) != null;
            Type source = value.GetType();
            if (source == type) return true;
            Type target = System.Nullable.GetUnderlyingType(type) ?? type;
            if (target.IsInstanceOfType(value)) { cost = target == typeof(object) ? 50 : 10; return true; }

            Closure closure = value as Closure;
            if (closure != null)
            {
                if (!typeof(Delegate).IsAssignableFrom(target) || target == typeof(Delegate)) return false;
                MethodInfo invoke = target.GetMethod("Invoke");
                if (invoke.GetParameters().Length != closure.Function.Parameters.Count) return false;
                result = MakeDelegate(closure, target);
                cost = 5;
                return true;
            }

            if (IsNumber(value) && !target.IsEnum && target != typeof(char) && Numeric.Contains(System.Type.GetTypeCode(target)))
            {
                TypeCode from = value is char ? TypeCode.UInt16 : System.Type.GetTypeCode(source);
                TypeCode to = System.Type.GetTypeCode(target);
                bool widening = to == TypeCode.Decimal ? from < TypeCode.Single : Numeric.ToList().IndexOf(to) > Numeric.ToList().IndexOf(from);
                if (from == TypeCode.UInt64 && to == TypeCode.Int64) widening = false;
                try
                {
                    result = Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
                    // An int that fits is accepted for smaller types (constant rule).
                    if (!widening && !(from == TypeCode.Int32 && Numeric.ToList().IndexOf(to) <= Numeric.ToList().IndexOf(TypeCode.UInt64)))
                        return false;
                    cost = 20 + Numeric.ToList().IndexOf(to);
                    return true;
                }
                catch (OverflowException) { return false; }
                catch (InvalidCastException) { return false; }
            }

            MethodInfo op = Operator(source, target, "op_Implicit");
            if (op != null) { result = op.Invoke(null, new[] { value }); cost = 40; return true; }

            // Lambda results are typed as object, so sequences may need retyping.
            object retyped = Retype(value, target);
            if (retyped != null) { result = retyped; cost = 200; return true; }
            return false;
        }

        public static object Implicit(object value, Type type)
        {
            object result;
            int cost;
            if (TryImplicit(value, type, out result, out cost)) return result;
            throw new InvalidCastException("Cannot convert " + Describe(value) + " to " + type.Name + " without a cast");
        }

        /// <summary>Explicit cast: (T)value.</summary>
        public static object Cast(object value, Type type)
        {
            object result;
            int cost;
            Type target = System.Nullable.GetUnderlyingType(type) ?? type;
            ScriptEnum se = value as ScriptEnum;
            if (se != null && target.IsPrimitive) value = se.Value;
            if (value != null && (target.IsEnum && IsNumber(value))) return Enum.ToObject(target, value);
            if (value != null && value.GetType().IsEnum && target.IsPrimitive)
                value = Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType()), CultureInfo.InvariantCulture);
            if (IsNumber(value) && (target.IsPrimitive || target == typeof(decimal)) && target != typeof(bool))
                return Truncate(value, target);
            if (TryImplicit(value, type, out result, out cost)) return result;
            MethodInfo op = value == null ? null : Operator(value.GetType(), target, "op_Explicit");
            if (op != null) return op.Invoke(null, new[] { value });
            throw new InvalidCastException("Cannot cast " + Describe(value) + " to " + type.Name);
        }

        private static object Truncate(object value, Type target)
        {
            unchecked
            {
                if (value is char) value = (int)(char)value;
                if (value is decimal || target == typeof(decimal))
                {
                    if (target == typeof(decimal)) return Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                    value = (double)(decimal)value;
                }
                if (target == typeof(double)) return Convert.ToDouble(value, CultureInfo.InvariantCulture);
                if (target == typeof(float)) return Convert.ToSingle(value, CultureInfo.InvariantCulture);
                long n = value is float || value is double ? (long)Convert.ToDouble(value, CultureInfo.InvariantCulture)
                    : value is ulong ? (long)(ulong)value : Convert.ToInt64(value, CultureInfo.InvariantCulture);
                if (target == typeof(int)) return (int)n;
                if (target == typeof(long)) return n;
                if (target == typeof(byte)) return (byte)n;
                if (target == typeof(sbyte)) return (sbyte)n;
                if (target == typeof(short)) return (short)n;
                if (target == typeof(ushort)) return (ushort)n;
                if (target == typeof(uint)) return (uint)n;
                if (target == typeof(ulong)) return (ulong)n;
                if (target == typeof(char)) return (char)n;
                return Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
            }
        }

        public static string Describe(object value)
        {
            if (value == null) return "null";
            if (value is Closure) return "a lambda";
            ScriptObject o = value as ScriptObject;
            return o != null ? o.Class.Name : value.GetType().Name;
        }

        private static MethodInfo Operator(Type source, Type target, string name)
        {
            return new[] { source, target }
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .FirstOrDefault(m => m.Name == name && m.ReturnType == target &&
                                     m.GetParameters()[0].ParameterType.IsAssignableFrom(source));
        }

        /// <summary>
        /// Copies a sequence of objects into the element type that is wanted.
        /// Handles arrays, List, Dictionary and the common sequence interfaces.
        /// </summary>
        private static object Retype(object value, Type target)
        {
            if (value is string || !(value is IEnumerable)) return null;
            Type[] args = target.IsArray ? new[] { target.GetElementType() }
                : target.IsGenericType ? target.GetGenericArguments() : null;
            if (args == null) return null;

            IDictionary dictionary = value as IDictionary;
            if (args.Length == 2 && dictionary != null && target.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                IDictionary copy = (IDictionary)Activator.CreateInstance(target);
                foreach (DictionaryEntry e in dictionary)
                    copy.Add(Implicit(e.Key, args[0]), Implicit(e.Value, args[1]));
                return copy;
            }
            if (args.Length != 1) return null;
            Type listType = typeof(List<>).MakeGenericType(args[0]);
            if (!target.IsArray && !target.IsAssignableFrom(listType)) return null;

            IList list = (IList)Activator.CreateInstance(listType);
            foreach (object item in (IEnumerable)value)
            {
                object converted;
                int cost;
                if (!TryImplicit(item, args[0], out converted, out cost)) return null;
                list.Add(converted);
            }
            if (!target.IsArray) return list;
            Array array = Array.CreateInstance(args[0], list.Count);
            list.CopyTo(array, 0);
            return array;
        }

        /// <summary>
        /// Wraps a script closure in a real delegate. LINQ Expressions emit the
        /// thunk into a dynamic method: in memory, no files.
        /// </summary>
        public static Delegate MakeDelegate(Closure closure, Type delegateType)
        {
            MethodInfo invoke = delegateType.GetMethod("Invoke");
            ParameterExpression[] ps = invoke.GetParameters()
                .Select(p => Expression.Parameter(p.ParameterType)).ToArray();
            Expression call = Expression.Call(
                Expression.Constant(closure), typeof(Closure).GetMethod("Invoke"),
                Expression.NewArrayInit(typeof(object), ps.Select(p => (Expression)Expression.Convert(p, typeof(object)))));
            Expression body = call;
            if (invoke.ReturnType != typeof(void))
            {
                Expression converted = Expression.Call(typeof(Convertor).GetMethod("Implicit"), call,
                                                       Expression.Constant(invoke.ReturnType, typeof(Type)));
                body = Expression.Convert(converted, invoke.ReturnType);
            }
            else body = Expression.Block(typeof(void), call);
            return Expression.Lambda(delegateType, body, ps).Compile();
        }
    }

    /// <summary>One evaluated argument. Slot is set for ref and out arguments.</summary>
    internal sealed class Argument
    {
        public object Value;
        public Variable Slot;
        public bool IsOut;
    }

    internal static class Binder
    {
        /// <summary>Picks the cheapest applicable overload and invokes it.</summary>
        public static bool TryInvoke(IEnumerable<MethodBase> methods, object target, Argument[] args,
                                     Type[] typeArguments, out object result)
        {
            result = null;
            MethodBase best = null;
            object[] bestValues = null;
            int bestScore = int.MaxValue;
            foreach (MethodBase candidate in methods)
            {
                object[] values;
                int score;
                MethodBase closed = Bind(candidate, args, typeArguments, out values, out score);
                if (closed != null && score < bestScore)
                {
                    best = closed;
                    bestValues = values;
                    bestScore = score;
                }
            }
            if (best == null) return false;
            try
            {
                ConstructorInfo ctor = best as ConstructorInfo;
                result = ctor != null ? ctor.Invoke(bestValues) : best.Invoke(target, bestValues);
            }
            catch (TargetInvocationException ex)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            }
            ParameterInfo[] ps = best.GetParameters();
            for (int i = 0; i < args.Length && i < ps.Length; i++)
                if (args[i].Slot != null) args[i].Slot.Value = bestValues[i];
            return true;
        }

        private static MethodBase Bind(MethodBase method, Argument[] args, Type[] typeArguments,
                                       out object[] values, out int score)
        {
            values = null;
            score = 0;
            MethodInfo info = method as MethodInfo;
            if (info != null && info.IsGenericMethodDefinition)
            {
                Type[] parameters = info.GetGenericArguments();
                Type[] inferred = typeArguments;
                if (inferred == null) inferred = Infer(parameters, info.GetParameters(), args);
                if (inferred == null || inferred.Length != parameters.Length) return null;
                try { method = info.MakeGenericMethod(inferred); }
                catch (ArgumentException) { return null; }
                score += 2;
            }
            else if (typeArguments != null) return null;

            ParameterInfo[] ps = method.GetParameters();
            // Pointers and stack only types (Span) cannot go through reflection.
            if (ps.Any(p => p.ParameterType.IsPointer || p.ParameterType.Name.EndsWith("Span`1", StringComparison.Ordinal)))
                return null;
            bool isParams = ps.Length > 0 && ps[ps.Length - 1].IsDefined(typeof(ParamArrayAttribute), false);

            if (args.Length <= ps.Length)
            {
                object[] result = new object[ps.Length];
                bool ok = true;
                int total = 0;
                for (int i = 0; i < ps.Length && ok; i++)
                {
                    int cost = 0;
                    if (i >= args.Length)
                    {
                        ok = ps[i].IsOptional;
                        if (ok) result[i] = ps[i].DefaultValue;
                        cost = 5;
                    }
                    else if (ps[i].ParameterType.IsByRef != (args[i].Slot != null)) ok = false;
                    else if (args[i].IsOut) result[i] = null;
                    else ok = Convertor.TryImplicit(args[i].Value, ps[i].ParameterType, out result[i], out cost);
                    total += cost;
                }
                if (ok) { values = result; score += total; return method; }
            }

            if (isParams && args.Length >= ps.Length - 1 && args.All(a => a.Slot == null))
            {
                int fixedCount = ps.Length - 1;
                Type element = ps[fixedCount].ParameterType.GetElementType();
                object[] result = new object[ps.Length];
                Array rest = Array.CreateInstance(element, args.Length - fixedCount);
                score += 1000;
                for (int i = 0; i < args.Length; i++)
                {
                    object value;
                    int cost;
                    Type wanted = i < fixedCount ? ps[i].ParameterType : element;
                    if (!Convertor.TryImplicit(args[i].Value, wanted, out value, out cost)) return null;
                    score += cost;
                    if (i < fixedCount) result[i] = value;
                    else rest.SetValue(value, i - fixedCount);
                }
                result[fixedCount] = rest;
                values = result;
                return method;
            }
            return null;
        }

        /// <summary>
        /// Simplified type inference from argument values. A type parameter that
        /// only appears in a lambda result becomes object.
        /// </summary>
        private static Type[] Infer(Type[] wanted, ParameterInfo[] ps, Argument[] args)
        {
            Dictionary<Type, Type> found = new Dictionary<Type, Type>();
            for (int i = 0; i < ps.Length && i < args.Length; i++)
            {
                object value = args[i].Value;
                if (value == null || value is Closure) continue;
                Type type = ps[i].ParameterType;
                if (type.IsByRef) type = type.GetElementType();
                if (ps[i].IsDefined(typeof(ParamArrayAttribute), false) && !(value is Array)) type = type.GetElementType();
                Unify(type, value.GetType(), found);
            }
            return wanted.Select(w => found.ContainsKey(w) ? found[w] : typeof(object)).ToArray();
        }

        private static void Unify(Type pattern, Type actual, Dictionary<Type, Type> found)
        {
            if (pattern.IsGenericParameter)
            {
                Type old;
                if (!found.TryGetValue(pattern, out old)) found[pattern] = actual;
                else if (!old.IsAssignableFrom(actual)) found[pattern] = typeof(object);
                return;
            }
            if (pattern.IsArray)
            {
                if (actual.IsArray) Unify(pattern.GetElementType(), actual.GetElementType(), found);
                return;
            }
            if (!pattern.IsGenericType) return;
            Type definition = pattern.GetGenericTypeDefinition();
            Type match = new[] { actual }.Concat(actual.GetInterfaces())
                .FirstOrDefault(t => t.IsGenericType && t.GetGenericTypeDefinition() == definition);
            for (Type b = actual.BaseType; match == null && b != null; b = b.BaseType)
                if (b.IsGenericType && b.GetGenericTypeDefinition() == definition) match = b;
            if (match == null) return;
            Type[] p = pattern.GetGenericArguments(), a = match.GetGenericArguments();
            for (int i = 0; i < p.Length; i++) Unify(p[i], a[i], found);
        }
    }

    // ========================================================================
    //  Runtime: names, members and calls
    // ========================================================================

    internal sealed class Runtime
    {
        public readonly ScriptEngine Engine;
        public readonly List<string> Namespaces = new List<string>
        {
            "System", "System.IO", "System.Linq", "System.Text",
            "System.Collections.Generic", "System.Text.RegularExpressions"
        };
        public readonly Dictionary<string, TypeName> Aliases = new Dictionary<string, TypeName>();
        public readonly Dictionary<string, ScriptClass> Classes = new Dictionary<string, ScriptClass>();
        public readonly ScriptClass Module = new ScriptClass { Name = "<script>" }; // top level methods
        public readonly Scope Globals = new Scope(null);

        private static readonly Dictionary<string, Type> Keywords = new Dictionary<string, Type>
        {
            { "object", typeof(object) }, { "string", typeof(string) }, { "bool", typeof(bool) },
            { "byte", typeof(byte) }, { "sbyte", typeof(sbyte) }, { "short", typeof(short) },
            { "ushort", typeof(ushort) }, { "int", typeof(int) }, { "uint", typeof(uint) },
            { "long", typeof(long) }, { "ulong", typeof(ulong) }, { "float", typeof(float) },
            { "double", typeof(double) }, { "decimal", typeof(decimal) }, { "char", typeof(char) },
            { "void", typeof(void) }, { "dynamic", typeof(object) }
        };

        private readonly Dictionary<string, Type> _types = new Dictionary<string, Type>();
        private readonly Dictionary<string, List<MethodBase>> _extensions = new Dictionary<string, List<MethodBase>>();

        public Runtime(ScriptEngine engine) { Engine = engine; }

        public static bool IsKeywordType(string name) { return Keywords.ContainsKey(name); }

        public void ForgetTypes() { _types.Clear(); }

        /// <summary>Looks up a .NET type by simple or full name. Returns null if unknown.</summary>
        public Type FindType(string name, int arity)
        {
            Type type;
            if (arity == 0 && Keywords.TryGetValue(name, out type)) return type;
            string key = arity == 0 ? name : name + "`" + arity;
            if (_types.TryGetValue(key, out type)) return type;

            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            foreach (string prefix in new[] { "" }.Concat(Namespaces.Select(n => n + ".")))
            {
                foreach (Assembly a in loaded)
                {
                    Type t = a.GetType(prefix + key, false);
                    if (t != null && t.IsPublic) { _types[key] = t; return t; }
                }
            }
            _types[key] = null; // remember misses: names are looked up in loops
            return null;
        }

        public Type Resolve(TypeName name)
        {
            Type type;
            TypeName alias;
            if (Aliases.TryGetValue(name.Name, out alias) && alias != name) type = Resolve(alias);
            else if (Classes.ContainsKey(name.Name))
                type = Classes[name.Name].IsEnum ? typeof(ScriptEnum) : typeof(ScriptObject);
            else
            {
                type = FindType(name.Name, name.Arguments.Count);
                if (type == null) throw new TypeLoadException("Unknown type: " + name.Name);
                if (name.Arguments.Count > 0)
                    type = type.MakeGenericType(name.Arguments.Select(a => Resolve(a)).ToArray());
            }
            if (name.Nullable && type.IsValueType) type = typeof(Nullable<>).MakeGenericType(type);
            for (int i = name.Arrays.Count - 1; i >= 0; i--)
                type = name.Arrays[i] == 1 ? type.MakeArrayType() : type.MakeArrayType(name.Arrays[i]);
            return type;
        }

        /// <summary>Declared type of a variable. null means "take whatever is assigned".</summary>
        public Type DeclaredType(TypeName name)
        {
            if (name == null || name.IsVar) return null;
            return Resolve(name);
        }

        // ---- Calls into script code ----------------------------------------

        public object Call(Function f, ScriptClass owner, ScriptObject self, object[] args, Scope closure, int depth)
        {
            Argument[] list = args.Select(a => new Argument { Value = a }).ToArray();
            return Call(f, owner, self, list, closure, depth);
        }

        public object Call(Function f, ScriptClass owner, ScriptObject self, Argument[] args, Scope closure, int depth)
        {
            if (depth >= Engine.MaxDepth)
                throw new InvalidOperationException("Script recursion is deeper than " + Engine.MaxDepth);
            // COM hosts give us a small stack: fail with a catchable exception
            // instead of letting a stack overflow kill the process.
            RuntimeHelpers.EnsureSufficientExecutionStack();
            Context c = new Context
            {
                Runtime = this,
                Class = owner,
                This = f.IsStatic ? null : self,
                Scope = new Scope(closure ?? (owner == Module ? Globals : null)),
                Depth = depth + 1
            };

            for (int i = 0; i < f.Parameters.Count; i++)
            {
                Parameter p = f.Parameters[i];
                Type type = DeclaredType(p.Type);
                if (p.ByRef && i < args.Length && args[i].Slot != null)
                {
                    Variable local = c.Scope.Declare(p.Name, type, p.IsOut ? null : args[i].Value);
                    local.Value = local.Value ?? Default(type);
                }
                else if (p.IsParams)
                {
                    object rest;
                    int cost;
                    if (!(args.Length == i + 1 && Convertor.TryImplicit(args[i].Value, type, out rest, out cost)))
                        rest = Convertor.Implicit(args.Skip(i).Select(a => a.Value).ToArray(), type);
                    c.Scope.Declare(p.Name, type, rest);
                }
                else if (i < args.Length) c.Scope.Declare(p.Name, type, Convertor.Implicit(args[i].Value, type));
                else if (p.Default != null) c.Scope.Declare(p.Name, type, Convertor.Implicit(p.Default.Eval(c), type));
                else throw new ArgumentException("Missing argument " + p.Name + " for " + f.Name);
            }

            object result;
            if (f.Expression != null) result = f.Expression.Eval(c);
            else
            {
                f.Body.Exec(c);
                result = c.ReturnValue;
            }

            for (int i = 0; i < f.Parameters.Count && i < args.Length; i++)
                if (args[i].Slot != null) args[i].Slot.Value = c.Scope.Find(f.Parameters[i].Name).Value;

            if (f.ReturnType != null && f.ReturnType.Name != "void")
                result = Convertor.Implicit(result, DeclaredType(f.ReturnType));
            return result;
        }

        public object CallScript(MethodGroup group, Argument[] args, int depth)
        {
            Function f = group.Script
                .Where(m => Fits(m, args))
                .OrderByDescending(m => Exactness(m, args))
                .FirstOrDefault();
            if (f == null) throw new MissingMethodException("No overload of " + group.Name + " takes these arguments");
            return Call(f, group.Class, group.This, args, null, depth);
        }

        private bool Fits(Function f, Argument[] args)
        {
            int required = f.Parameters.Count(p => p.Default == null && !p.IsParams);
            bool isParams = f.Parameters.Count > 0 && f.Parameters[f.Parameters.Count - 1].IsParams;
            if (args.Length < required || (!isParams && args.Length > f.Parameters.Count)) return false;
            for (int i = 0; i < args.Length && i < f.Parameters.Count; i++)
            {
                Parameter p = f.Parameters[i];
                object value;
                int cost;
                if (p.ByRef != (args[i].Slot != null)) return false;
                if (!p.IsParams && !args[i].IsOut &&
                    !Convertor.TryImplicit(args[i].Value, DeclaredType(p.Type), out value, out cost)) return false;
            }
            return true;
        }

        private int Exactness(Function f, Argument[] args)
        {
            int n = 0;
            for (int i = 0; i < args.Length && i < f.Parameters.Count; i++)
                if (args[i].Value != null && args[i].Value.GetType() == DeclaredType(f.Parameters[i].Type)) n++;
            return n;
        }

        public static object Default(Type type)
        {
            return type != null && type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }

        // ---- Script classes -------------------------------------------------

        public void EnsureStatics(ScriptClass cls)
        {
            if (cls.StaticsReady) return;
            cls.StaticsReady = true;
            Context c = new Context { Runtime = this, Class = cls, Scope = new Scope(cls == Module ? Globals : null) };
            foreach (Member m in cls.Members.Where(x => x.IsStatic && x.Getter == null && x.Setter == null))
                InitializeField(cls.Statics, m, c);
            foreach (Function f in cls.Constructors.Where(x => x.IsStatic))
                Call(f, cls, null, new Argument[0], null, 0);
        }

        private void InitializeField(Dictionary<string, Variable> fields, Member m, Context c)
        {
            Type type = DeclaredType(m.Type);
            Variable v = new Variable { Type = type, Value = Default(type) };
            fields[m.Name] = v;
            if (m.Initializer != null) v.Value = Convertor.Implicit(m.Initializer.Eval(c), type);
        }

        public ScriptObject Construct(ScriptClass cls, Argument[] args, int depth)
        {
            if (cls.IsEnum) throw new InvalidOperationException("Cannot construct an enum");
            EnsureStatics(cls);
            ScriptObject o = new ScriptObject { Class = cls, Runtime = this };
            Context c = new Context { Runtime = this, Class = cls, This = o, Scope = new Scope(null), Depth = depth };
            foreach (Member m in cls.Members.Where(x => !x.IsStatic && x.Getter == null && x.Setter == null))
                InitializeField(o.Fields, m, c);

            List<Function> ctors = cls.Constructors.Where(x => !x.IsStatic).ToList();
            if (ctors.Count > 0)
                CallScript(new MethodGroup { Script = ctors, Class = cls, This = o, Name = cls.Name }, args, depth);
            else if (args.Length > 0)
                throw new MissingMethodException(cls.Name + " has no constructor with arguments");
            return o;
        }

        /// <summary>Field, property or method of a script class. False if absent.</summary>
        public bool TryScriptMember(ScriptClass cls, ScriptObject self, string name, Context c, out Ref reference)
        {
            reference = null;
            EnsureStatics(cls);
            Member m = cls.FindMember(name);
            if (m != null)
            {
                if (!m.IsStatic && self == null)
                    throw new InvalidOperationException(name + " needs an instance of " + cls.Name);
                if (m.Getter == null && m.Setter == null)
                {
                    reference = Ref.To(m.IsStatic ? cls.Statics[name] : self.Fields[name]);
                    return true;
                }
                reference = new Ref
                {
                    Get = () =>
                    {
                        if (m.Getter == null) throw new InvalidOperationException(name + " has no getter");
                        return Call(m.Getter, cls, self, new Argument[0], null, c.Depth);
                    },
                    Set = value =>
                    {
                        if (m.Setter == null) throw new InvalidOperationException(name + " is read only");
                        Call(m.Setter, cls, self, new[] { new Argument { Value = value } }, null, c.Depth);
                    }
                };
                return true;
            }
            List<Function> methods = cls.FindMethods(name);
            if (methods.Count == 0) return false;
            MethodGroup group = new MethodGroup { Script = methods, Class = cls, This = self, Name = name };
            reference = new Ref { Get = () => group };
            return true;
        }

        // ---- .NET members ----------------------------------------------------

        private const BindingFlags Instance = BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy;
        private const BindingFlags Static = BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy;

        /// <summary>Resolves target.name into something that can be read, written or called.</summary>
        public Ref MemberOf(object target, string name, Type[] typeArguments, Context c)
        {
            // A boxed Nullable<T> is either null or a plain T.
            if (target == null && name == "HasValue") return new Ref { Get = () => false };
            if (target == null) throw new NullReferenceException("Cannot read ." + name + " of null");

            NamespaceValue ns = target as NamespaceValue;
            if (ns != null)
            {
                string full = ns.Name + "." + name;
                Type t = FindType(full, typeArguments == null ? 0 : typeArguments.Length);
                if (t != null && typeArguments != null) t = t.MakeGenericType(typeArguments);
                object v = t != null ? (object)new TypeValue { Type = t } : new NamespaceValue { Name = full };
                return new Ref { Get = () => v };
            }

            TypeValue tv = target as TypeValue;
            if (tv != null && tv.Script != null)
            {
                if (tv.Script.IsEnum)
                {
                    ScriptEnum value = tv.Script.Values.FirstOrDefault(x => x.Name == name);
                    if (value == null) throw new MissingFieldException(tv.Script.Name + "." + name);
                    return new Ref { Get = () => value };
                }
                Ref r;
                if (TryScriptMember(tv.Script, null, name, c, out r)) return r;
                throw new MissingMemberException(tv.Script.Name + " has no member " + name);
            }

            ScriptObject so = target as ScriptObject;
            if (so != null)
            {
                Ref r;
                if (TryScriptMember(so.Class, so, name, c, out r)) return r;
            }

            IDictionary<string, object> bag = target as ExpandoObject;
            if (bag != null)
            {
                return new Ref
                {
                    Get = () =>
                    {
                        object v;
                        if (bag.TryGetValue(name, out v)) return v;
                        throw new MissingMemberException("No variable or property named " + name);
                    },
                    Set = v => bag[name] = v
                };
            }

            Type type = tv != null ? tv.Type : target.GetType();
            object instance = tv != null ? null : target;
            BindingFlags flags = tv != null ? Static : Instance;

            if (tv != null)
            {
                Type nested = type.GetNestedType(name, BindingFlags.Public);
                if (nested != null) return new Ref { Get = () => new TypeValue { Type = nested } };
            }

            PropertyInfo prop = type.GetProperties(flags)
                .Where(p => p.Name == name && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.DeclaringType == type ? 0 : 1).FirstOrDefault();
            if (prop == null && type.IsInterface) prop = type.GetProperty(name);
            if (prop != null)
            {
                return new Ref
                {
                    Type = prop.PropertyType,
                    Get = () =>
                    {
                        try { return prop.GetValue(instance, null); }
                        catch (TargetInvocationException ex) { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); return null; }
                    },
                    Set = v =>
                    {
                        if (prop.GetSetMethod() == null) throw new InvalidOperationException(name + " is read only");
                        try { prop.SetValue(instance, v, null); }
                        catch (TargetInvocationException ex) { ExceptionDispatchInfo.Capture(ex.InnerException).Throw(); }
                    }
                };
            }
            FieldInfo field = type.GetField(name, flags);
            if (field != null)
            {
                return new Ref
                {
                    Type = field.FieldType,
                    Get = () => field.IsLiteral ? field.GetValue(null) : field.GetValue(instance),
                    Set = v =>
                    {
                        if (field.IsInitOnly || field.IsLiteral) throw new InvalidOperationException(name + " is read only");
                        field.SetValue(instance, v);
                    }
                };
            }
            if (instance != null && type.IsValueType && (name == "HasValue" || name == "Value"))
                return new Ref { Get = () => name == "Value" ? instance : (object)true };
            EventInfo ev = type.GetEvent(name, flags);
            if (ev != null) return new Ref { Event = ev, EventTarget = instance, Get = () => null };

            MethodGroup group = new MethodGroup { Target = instance, Type = type, Name = name, TypeArguments = typeArguments };
            return new Ref { Get = () => group };
        }

        public object Invoke(object callee, Argument[] args, Context c)
        {
            MethodGroup g = callee as MethodGroup;
            if (g != null)
            {
                if (g.Script != null) return CallScript(g, args, c.Depth);
                return InvokeNet(g, args);
            }
            Closure closure = callee as Closure;
            if (closure != null) return Call(closure.Function, closure.Context.Class, closure.Context.This,
                                             args, closure.Context.Scope, c.Depth);
            Delegate d = callee as Delegate;
            if (d != null)
            {
                object result;
                if (Binder.TryInvoke(new MethodBase[] { d.GetType().GetMethod("Invoke") }, d, args, null, out result))
                    return result;
            }
            throw new InvalidOperationException("Cannot call " + Convertor.Describe(callee));
        }

        private object InvokeNet(MethodGroup g, Argument[] args)
        {
            object result;
            Type type = g.Type;
            BindingFlags flags = g.Target == null ? Static : Instance;
            IEnumerable<MethodBase> methods = type.GetMethods(flags).Where(m => m.Name == g.Name).Cast<MethodBase>();
            if (type.IsInterface)
                methods = methods.Concat(type.GetInterfaces().SelectMany(i => i.GetMethods()).Where(m => m.Name == g.Name));
            if (g.Target != null)
                methods = methods.Concat(typeof(object).GetMethods(Instance).Where(m => m.Name == g.Name));
            if (Binder.TryInvoke(methods, g.Target, args, g.TypeArguments, out result)) return result;

            // A non public runtime class (for example a LINQ iterator) still
            // exposes its members through public interfaces.
            if (g.Target != null)
            {
                IEnumerable<MethodBase> viaInterface = type.GetInterfaces()
                    .SelectMany(i => i.GetMethods()).Where(m => m.Name == g.Name);
                if (Binder.TryInvoke(viaInterface, g.Target, args, g.TypeArguments, out result)) return result;
                if (TryExtension(g, args, out result)) return result;
            }
            throw new MissingMethodException("No method " + type.Name + "." + g.Name + " accepts " +
                                             args.Length + " argument(s) of these types");
        }

        private bool TryExtension(MethodGroup g, Argument[] args, out object result)
        {
            List<MethodBase> extensions;
            string cacheKey = g.Name + "|" + Namespaces.Count + "|" + Engine.LoadedReferences.Count;
            if (!_extensions.TryGetValue(cacheKey, out extensions))
                _extensions[cacheKey] = extensions = AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => a == typeof(Enumerable).Assembly || Engine.LoadedReferences.Contains(a))
                .SelectMany(a => a.GetExportedTypes())
                .Where(t => t.IsSealed && t.IsAbstract && Namespaces.Contains(t.Namespace ?? ""))
                .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                .Where(m => m.Name == g.Name && m.IsDefined(typeof(ExtensionAttribute), false))
                .Cast<MethodBase>().ToList();
            result = null;
            if (extensions.Count == 0) return false;

            object source = g.Target;
            bool aggregate = g.Name == "Sum" || g.Name == "Average" || g.Name == "Min" || g.Name == "Max";
            if (aggregate && args.Length == 1 && args[0].Value is Closure)
            {
                // source.Sum(selector) becomes source.Select(selector).Sum()
                Closure selector = (Closure)args[0].Value;
                source = ((IEnumerable)source).Cast<object>().Select(x => selector.Invoke(new[] { x })).ToList();
                args = new Argument[0];
            }

            Argument[] all = new[] { new Argument { Value = source } }.Concat(args).ToArray();
            if (Binder.TryInvoke(extensions, null, all, g.TypeArguments, out result)) return true;

            // Numeric operators need a typed sequence: retype object elements.
            IEnumerable sequence = source as IEnumerable;
            if (sequence == null) return false;
            List<object> items = sequence.Cast<object>().ToList();
            List<Type> kinds = items.Where(x => x != null).Select(x => x.GetType()).Distinct().ToList();
            if (kinds.Count > 1) return false;
            Type element = kinds.Count == 1 ? kinds[0] : typeof(int);
            Array typed = Array.CreateInstance(element, items.Count);
            for (int i = 0; i < items.Count; i++) typed.SetValue(items[i], i);
            all[0] = new Argument { Value = typed };
            return Binder.TryInvoke(extensions, null, all, g.TypeArguments, out result);
        }
    }

    /// <summary>A readable and possibly writable location.</summary>
    internal sealed class Ref
    {
        public Func<object> Get;
        public Action<object> Set;
        public Type Type;
        public Variable Variable;
        public EventInfo Event;
        public object EventTarget;

        public static Ref To(Variable v)
        {
            return new Ref { Variable = v, Type = v.Type, Get = () => v.Value, Set = x => v.Value = x };
        }

        public void Assign(object value)
        {
            if (Set == null) throw new InvalidOperationException("The left side cannot be assigned");
            Set(Convertor.Implicit(value, Type));
        }
    }

    // ========================================================================
    //  Expressions
    // ========================================================================

    internal abstract class Expr
    {
        public abstract object Eval(Context c);
        public virtual Ref Locate(Context c)
        {
            throw new InvalidOperationException("The expression cannot be assigned or passed by ref");
        }
    }

    internal sealed class Constant : Expr
    {
        public object Value;
        public override object Eval(Context c) { return Value; }
    }

    internal sealed class NameExpr : Expr
    {
        public string Name;
        public List<TypeName> TypeArguments;

        public override object Eval(Context c) { return Locate(c).Get(); }

        /// <summary>Order: local, class member, top level method, built in, type, namespace.</summary>
        public override Ref Locate(Context c)
        {
            Runtime r = c.Runtime;
            Variable v = c.Scope.Find(Name);
            if (v != null) return Ref.To(v);

            Ref reference;
            if (c.Class != null && r.TryScriptMember(c.Class, c.This, Name, c, out reference)) return reference;
            if (c.Class != r.Module && r.TryScriptMember(r.Module, null, Name, c, out reference)) return reference;

            object value = null;
            Type[] args = TypeArguments == null ? null : TypeArguments.Select(t => r.Resolve(t)).ToArray();
            ScriptClass cls;
            TypeName alias;
            if (r.Classes.TryGetValue(Name, out cls)) value = new TypeValue { Script = cls };
            else if (r.Aliases.TryGetValue(Name, out alias)) value = new TypeValue { Type = r.Resolve(alias) };
            else
            {
                Type type = r.FindType(Name, args == null ? 0 : args.Length);
                if (type != null)
                    value = new TypeValue { Type = args == null ? type : type.MakeGenericType(args) };
                else if (Name == "Print" || Name == "Expand" || Name == "Eval")
                    value = new MethodGroup { Target = r.Engine, Type = typeof(ScriptEngine), Name = Name };
                else if (AppDomain.CurrentDomain.GetAssemblies().Any(a => IsNamespaceRoot(a, Name)))
                    value = new NamespaceValue { Name = Name };
                else throw new MissingMemberException("The name '" + Name + "' does not exist in the current context");
            }
            return new Ref { Get = () => value };
        }

        private static bool IsNamespaceRoot(Assembly a, string name)
        {
            return name == "System" || name == "Microsoft" ||
                   (!a.IsDynamic && a.GetExportedTypes().Any(t => t.Namespace != null &&
                       (t.Namespace == name || t.Namespace.StartsWith(name + ".", StringComparison.Ordinal))));
        }
    }

    internal sealed class ThisExpr : Expr
    {
        public override object Eval(Context c)
        {
            if (c.This == null) throw new InvalidOperationException("'this' is not available here");
            return c.This;
        }
    }

    internal sealed class MemberExpr : Expr
    {
        public Expr Target;
        public string Name;
        public List<TypeName> TypeArguments;

        public override object Eval(Context c) { return Locate(c).Get(); }
        public override Ref Locate(Context c)
        {
            object target = Target.Eval(c);
            Type[] args = TypeArguments == null ? null : TypeArguments.Select(t => c.Runtime.Resolve(t)).ToArray();
            return c.Runtime.MemberOf(target, Name, args, c);
        }
    }

    internal sealed class IndexExpr : Expr
    {
        public Expr Target;
        public Expr[] Indexes;

        public override object Eval(Context c) { return Locate(c).Get(); }

        public override Ref Locate(Context c)
        {
            object target = Target.Eval(c);
            if (target == null) throw new NullReferenceException("Cannot index null");
            object[] keys = Indexes.Select(x => x.Eval(c)).ToArray();

            Array array = target as Array;
            if (array != null)
            {
                int[] at = keys.Select(k => (int)Convertor.Implicit(k, typeof(int))).ToArray();
                return new Ref
                {
                    Type = array.GetType().GetElementType(),
                    Get = () => array.GetValue(at),
                    Set = v => array.SetValue(v, at)
                };
            }

            Type type = target.GetType();
            string name = target is string ? "Chars" : "Item";
            DefaultMemberAttribute def = (DefaultMemberAttribute)Attribute.GetCustomAttribute(type, typeof(DefaultMemberAttribute));
            if (def != null) name = def.MemberName;
            PropertyInfo[] props = type.GetProperties().Where(p => p.Name == name && p.GetIndexParameters().Length > 0).ToArray();
            if (props.Length == 0) throw new InvalidOperationException(type.Name + " cannot be indexed");
            Argument[] args = keys.Select(k => new Argument { Value = k }).ToArray();
            return new Ref
            {
                Type = props[0].PropertyType,
                Get = () =>
                {
                    object result;
                    if (Binder.TryInvoke(props.Select(p => (MethodBase)p.GetGetMethod()).Where(m => m != null),
                                         target, args, null, out result)) return result;
                    throw new InvalidOperationException("Wrong index type for " + type.Name);
                },
                Set = v =>
                {
                    object ignored;
                    Argument[] withValue = args.Concat(new[] { new Argument { Value = v } }).ToArray();
                    if (!Binder.TryInvoke(props.Select(p => (MethodBase)p.GetSetMethod()).Where(m => m != null),
                                          target, withValue, null, out ignored))
                        throw new InvalidOperationException("Cannot set this index on " + type.Name);
                }
            };
        }
    }

    internal sealed class ArgumentExpr
    {
        public Expr Value;
        public bool ByRef, IsOut;

        public Argument Evaluate(Context c)
        {
            if (!ByRef) return new Argument { Value = Value.Eval(c) };
            Ref r = Value.Locate(c);
            // ref to a property or array element works through a temporary.
            Variable slot = r.Variable ?? new Variable { Type = r.Type, Value = IsOut ? null : r.Get() };
            return new Argument { Value = slot.Value, Slot = slot, IsOut = IsOut };
        }
    }

    internal sealed class CallExpr : Expr
    {
        public Expr Callee;
        public ArgumentExpr[] Arguments;

        public override object Eval(Context c)
        {
            object callee = Callee.Eval(c);
            Argument[] args = Arguments.Select(a => a.Evaluate(c)).ToArray();
            return c.Runtime.Invoke(callee, args, c);
        }
    }

    internal sealed class NewExpr : Expr
    {
        public TypeName Type;               // null for anonymous and implicit arrays
        public ArgumentExpr[] Arguments;
        public Expr[] Lengths;              // array creation
        public List<KeyValuePair<string, Expr>> Members; // object initializer
        public List<Expr[]> Items;          // collection or array initializer

        public override object Eval(Context c)
        {
            Runtime r = c.Runtime;
            if (Type == null && Members != null)
            {
                IDictionary<string, object> anonymous = new ExpandoObject();
                foreach (KeyValuePair<string, Expr> m in Members) anonymous[m.Key] = m.Value.Eval(c);
                return anonymous;
            }
            if (Type == null || Type.Arrays.Count > 0) return NewArray(c);

            object result;
            Argument[] args = Arguments.Select(a => a.Evaluate(c)).ToArray();
            ScriptClass cls;
            if (r.Classes.TryGetValue(Type.Name, out cls)) result = r.Construct(cls, args, c.Depth);
            else
            {
                Type type = r.Resolve(Type);
                if (typeof(Delegate).IsAssignableFrom(type) && args.Length == 1)
                {
                    MethodGroup g = args[0].Value as MethodGroup;
                    object source = g != null ? Lambdas.FromGroup(g, type, c) : args[0].Value;
                    return Convertor.Implicit(source, type);
                }
                if (type.IsAbstract || type.IsInterface)
                    throw new InvalidOperationException("Cannot create " + type.Name);
                if (args.Length == 0 && type.IsValueType) result = Activator.CreateInstance(type);
                else if (!Binder.TryInvoke(type.GetConstructors(), null, args, null, out result))
                    throw new MissingMethodException("No constructor of " + type.Name + " accepts these arguments");
            }

            if (Members != null)
                foreach (KeyValuePair<string, Expr> m in Members)
                    r.MemberOf(result, m.Key, null, c).Assign(m.Value.Eval(c));
            if (Items != null)
            {
                foreach (Expr[] item in Items)
                {
                    MethodGroup add = new MethodGroup { Target = result, Type = result.GetType(), Name = "Add" };
                    r.Invoke(add, item.Select(x => new Argument { Value = x.Eval(c) }).ToArray(), c);
                }
            }
            return result;
        }

        private object NewArray(Context c)
        {
            object[] values = Items == null ? null : Items.Select(i => i[0].Eval(c)).ToArray();
            Type element;
            if (Type == null)
            {
                List<Type> kinds = values.Where(v => v != null).Select(v => v.GetType()).Distinct().ToList();
                element = kinds.Count == 1 ? kinds[0] : typeof(object);
                if (kinds.Count > 1 && kinds.All(k => k.IsPrimitive) && values.All(Convertor.IsNumber))
                    element = kinds.Contains(typeof(double)) ? typeof(double)
                        : kinds.Contains(typeof(long)) ? typeof(long) : typeof(int);
            }
            else
            {
                Type full = c.Runtime.Resolve(Type);
                element = full.GetElementType();
            }

            if (values == null)
            {
                if (Lengths == null) throw new InvalidOperationException("Array needs a size or initializer");
                int[] sizes = Lengths.Select(x => (int)Convertor.Implicit(x.Eval(c), typeof(int))).ToArray();
                return Array.CreateInstance(element, sizes);
            }
            Array array = Array.CreateInstance(element, values.Length);
            for (int i = 0; i < values.Length; i++) array.SetValue(Convertor.Implicit(values[i], element), i);
            return array;
        }
    }

    internal sealed class LambdaExpr : Expr
    {
        public Function Function;
        public override object Eval(Context c) { return new Closure { Function = Function, Context = c }; }
    }

    internal static class Lambdas
    {
        /// <summary>Turns a method group into a closure that matches a delegate type.</summary>
        public static object FromGroup(MethodGroup g, Type delegateType, Context c)
        {
            ParameterInfo[] ps = delegateType.GetMethod("Invoke").GetParameters();
            Function f = new Function { Name = g.Name };
            List<ArgumentExpr> pass = new List<ArgumentExpr>();
            for (int i = 0; i < ps.Length; i++)
            {
                string name = "<p" + i + ">";
                f.Parameters.Add(new Parameter { Name = name });
                pass.Add(new ArgumentExpr { Value = new NameExpr { Name = name } });
            }
            f.Expression = new CallExpr { Callee = new Constant { Value = g }, Arguments = pass.ToArray() };
            return new Closure { Function = f, Context = c };
        }
    }

    internal sealed class UnaryExpr : Expr
    {
        public string Op; // ! - + ~ ++ -- p++ p--
        public Expr Operand;

        public override object Eval(Context c)
        {
            if (Op == "++" || Op == "--" || Op == "p++" || Op == "p--")
            {
                Ref r = Operand.Locate(c);
                object old = r.Get();
                object next = Operators.Binary(Op.EndsWith("++", StringComparison.Ordinal) ? "+" : "-", old, 1);
                next = Convertor.Cast(next, r.Type ?? old.GetType());
                r.Set(next);
                return Op[0] == 'p' ? old : next;
            }
            object v = Operand.Eval(c);
            if (Op == "!") return !(bool)Convertor.Implicit(v, typeof(bool));
            return Operators.Unary(Op, v);
        }
    }

    internal sealed class BinaryExpr : Expr
    {
        public string Op;
        public Expr Left, Right;

        public override object Eval(Context c)
        {
            object l = Left.Eval(c);
            if (Op == "&&") return (bool)l && (bool)Right.Eval(c);
            if (Op == "||") return (bool)l || (bool)Right.Eval(c);
            if (Op == "??") return l ?? Right.Eval(c);
            return Operators.Binary(Op, l, Right.Eval(c));
        }
    }

    internal sealed class AssignExpr : Expr
    {
        public string Op; // "=" or a compound operator without '='
        public Expr Left, Right;

        public override object Eval(Context c)
        {
            Ref r = Left.Locate(c);
            object value = Right.Eval(c);

            if (r.Event != null)
            {
                Delegate handler = value as Delegate;
                MethodGroup g = value as MethodGroup;
                if (g != null) value = Lambdas.FromGroup(g, r.Event.EventHandlerType, c);
                if (handler == null) handler = (Delegate)Convertor.Implicit(value, r.Event.EventHandlerType);
                if (Op == "+") r.Event.AddEventHandler(r.EventTarget, handler);
                else r.Event.RemoveEventHandler(r.EventTarget, handler);
                return null;
            }

            MethodGroup group = value as MethodGroup;
            if (group != null && r.Type != null) value = Lambdas.FromGroup(group, r.Type, c);
            if (Op != "=")
            {
                object old = r.Get();
                Delegate d = old as Delegate;
                if (d != null)
                {
                    Delegate other = (Delegate)Convertor.Implicit(value, d.GetType());
                    value = Op == "+" ? Delegate.Combine(d, other) : Delegate.Remove(d, other);
                }
                else
                {
                    value = Operators.Binary(Op, old, value);
                    Type type = r.Type ?? (old == null ? null : old.GetType());
                    if (type != null && Convertor.IsNumber(value)) value = Convertor.Cast(value, type);
                }
            }
            r.Assign(value);
            return r.Get();
        }
    }

    internal sealed class ConditionalExpr : Expr
    {
        public Expr Test, Then, Else;
        public override object Eval(Context c) { return (bool)Test.Eval(c) ? Then.Eval(c) : Else.Eval(c); }
    }

    /// <summary>is, as, casts, typeof and default.</summary>
    internal sealed class TypeExpr : Expr
    {
        public string Op;
        public TypeName Type;
        public Expr Operand;

        public override object Eval(Context c)
        {
            Type type = c.Runtime.Resolve(Type);
            if (Op == "typeof") return type;
            if (Op == "default") return Runtime.Default(type);
            object v = Operand.Eval(c);
            if (Op == "cast")
            {
                if (c.Runtime.Classes.ContainsKey(Type.Name) && !IsInstance(v, type, c) && v != null)
                {
                    ScriptClass cls = c.Runtime.Classes[Type.Name];
                    if (cls.IsEnum) return cls.Values.FirstOrDefault(x => x.Value == (int)v) ??
                                           new ScriptEnum { Class = cls, Value = (int)v };
                    throw new InvalidCastException("Cannot cast to " + cls.Name);
                }
                return Convertor.Cast(v, type);
            }
            bool match = IsInstance(v, type, c);
            return Op == "is" ? (object)match : (match ? v : null);
        }

        private bool IsInstance(object v, Type type, Context c)
        {
            ScriptClass cls;
            if (c.Runtime.Classes.TryGetValue(Type.Name, out cls))
            {
                ScriptObject o = v as ScriptObject;
                ScriptEnum e = v as ScriptEnum;
                return (o != null && o.Class == cls) || (e != null && e.Class == cls);
            }
            return (System.Nullable.GetUnderlyingType(type) ?? type).IsInstanceOfType(v);
        }
    }

    /// <summary>C# binary numeric promotion applied to runtime values.</summary>
    internal static class Operators
    {
        public static object Binary(string op, object a, object b)
        {
            // Fast path for the most common loop arithmetic.
            if (a is int && b is int)
            {
                int m = (int)a, n = (int)b;
                if (op == "+") return unchecked(m + n);
                if (op == "-") return unchecked(m - n);
                if (op == "<") return m < n;
            }
            if (op == "+" && (a is string || b is string)) return Text(a) + Text(b);

            if (op == "==" || op == "!=")
            {
                bool equal = AreEqual(a, b);
                return op == "==" ? equal : !equal;
            }

            if (a is bool && b is bool)
            {
                bool x = (bool)a, y = (bool)b;
                if (op == "&") return x & y;
                if (op == "|") return x | y;
                if (op == "^") return x ^ y;
            }

            if (Convertor.IsNumber(a) && Convertor.IsNumber(b)) return Numbers(op, a, b);

            // Enum arithmetic and flags go through the underlying integer.
            Type enumType = a != null && a.GetType().IsEnum ? a.GetType()
                : b != null && b.GetType().IsEnum ? b.GetType() : null;
            if (enumType != null)
            {
                object result = Numbers(op, Raw(a), Raw(b));
                if (result is bool) return result;
                bool difference = op == "-" && a.GetType() == b.GetType();
                return difference ? result : Enum.ToObject(enumType, result);
            }
            if (a is ScriptEnum || b is ScriptEnum) return Numbers(op, Raw(a), Raw(b));

            // User defined operators on .NET types (DateTime, TimeSpan, BigInteger...).
            string name = OperatorName(op);
            if (name != null && (a != null || b != null))
            {
                IEnumerable<MethodBase> methods = new[] { a, b }.Where(x => x != null).Select(x => x.GetType()).Distinct()
                    .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    .Where(m => m.Name == name).Cast<MethodBase>();
                object result;
                if (Binder.TryInvoke(methods, null, new[] { new Argument { Value = a }, new Argument { Value = b } },
                                     null, out result)) return result;
            }
            throw new InvalidOperationException("Operator " + op + " cannot be applied to " +
                                                Convertor.Describe(a) + " and " + Convertor.Describe(b));
        }

        private static string Text(object o)
        {
            return o == null ? "" : Convert.ToString(o, CultureInfo.CurrentCulture);
        }

        private static object Raw(object o)
        {
            ScriptEnum e = o as ScriptEnum;
            if (e != null) return e.Value;
            if (o != null && o.GetType().IsEnum)
                return Convert.ChangeType(o, Enum.GetUnderlyingType(o.GetType()), CultureInfo.InvariantCulture);
            return o;
        }

        private static bool AreEqual(object a, object b)
        {
            if (a == null || b == null) return a == b;
            if (Convertor.IsNumber(a) && Convertor.IsNumber(b)) return (bool)Numbers("==", a, b);
            if (a is string || a.GetType().IsValueType) return a.Equals(b);
            MethodInfo op = a.GetType().GetMethod("op_Equality", new[] { a.GetType(), b.GetType() });
            return op != null ? (bool)op.Invoke(null, new[] { a, b }) : ReferenceEquals(a, b);
        }

        private static object Numbers(string op, object a, object b)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            if (a is char) a = (int)(char)a;
            if (b is char) b = (int)(char)b;

            // Shift counts do not take part in promotion.
            if (op == "<<" || op == ">>")
            {
                int n = Convert.ToInt32(b, inv);
                bool left = op == "<<";
                if (a is long) return left ? (long)a << n : (long)a >> n;
                if (a is ulong) return left ? (ulong)a << n : (ulong)a >> n;
                if (a is uint) return left ? (uint)a << n : (uint)a >> n;
                int v = Convert.ToInt32(a, inv);
                return left ? v << n : v >> n;
            }

            unchecked
            {
                if (a is decimal || b is decimal)
                {
                    if (a is double || b is double || a is float || b is float)
                        throw new InvalidOperationException("Cannot mix decimal and floating point");
                    decimal x = Convert.ToDecimal(a, inv), y = Convert.ToDecimal(b, inv);
                    switch (op)
                    {
                        case "+": return x + y;
                        case "-": return x - y;
                        case "*": return x * y;
                        case "/": return x / y;
                        case "%": return x % y;
                        default: return Compare(op, x.CompareTo(y));
                    }
                }
                if (a is double || b is double || a is float || b is float)
                {
                    double x = Convert.ToDouble(a, inv), y = Convert.ToDouble(b, inv);
                    bool single = !(a is double || b is double);
                    double r;
                    switch (op)
                    {
                        case "+": r = x + y; break;
                        case "-": r = x - y; break;
                        case "*": r = x * y; break;
                        case "/": r = x / y; break;
                        case "%": r = x % y; break;
                        case "<": return x < y;
                        case ">": return x > y;
                        case "<=": return x <= y;
                        case ">=": return x >= y;
                        case "==": return x == y;
                        default: throw new InvalidOperationException("Bad operator " + op);
                    }
                    return single ? (object)(float)r : r;
                }
                if (a is ulong || b is ulong)
                {
                    ulong x = Convert.ToUInt64(a, inv), y = Convert.ToUInt64(b, inv);
                    switch (op)
                    {
                        case "+": return x + y;
                        case "-": return x - y;
                        case "*": return x * y;
                        case "/": return x / y;
                        case "%": return x % y;
                        case "&": return x & y;
                        case "|": return x | y;
                        case "^": return x ^ y;
                        default: return Compare(op, x.CompareTo(y));
                    }
                }
                bool unsigned = (a is uint || b is uint) && !(a is int || b is int || a is short || b is short || a is sbyte || b is sbyte);
                if (a is long || b is long || a is uint || b is uint)
                {
                    long x = Convert.ToInt64(a, inv), y = Convert.ToInt64(b, inv);
                    object r = Longs(op, x, y);
                    return unsigned && !(a is long || b is long) && r is long ? (object)(uint)(long)r : r;
                }
                int i = Convert.ToInt32(a, inv), j = Convert.ToInt32(b, inv);
                switch (op)
                {
                    case "+": return i + j;
                    case "-": return i - j;
                    case "*": return i * j;
                    case "/": return i / j;
                    case "%": return i % j;
                    case "&": return i & j;
                    case "|": return i | j;
                    case "^": return i ^ j;
                    default: return Compare(op, i.CompareTo(j));
                }
            }
        }

        private static object Longs(string op, long x, long y)
        {
            unchecked
            {
                switch (op)
                {
                    case "+": return x + y;
                    case "-": return x - y;
                    case "*": return x * y;
                    case "/": return x / y;
                    case "%": return x % y;
                    case "&": return x & y;
                    case "|": return x | y;
                    case "^": return x ^ y;
                    default: return Compare(op, x.CompareTo(y));
                }
            }
        }

        private static bool Compare(string op, int order)
        {
            switch (op)
            {
                case "<": return order < 0;
                case ">": return order > 0;
                case "<=": return order <= 0;
                case ">=": return order >= 0;
                case "==": return order == 0;
                default: throw new InvalidOperationException("Bad operator " + op);
            }
        }

        public static object Unary(string op, object v)
        {
            if (v != null && v.GetType().IsEnum && op == "~")
                return Enum.ToObject(v.GetType(), ~Convert.ToInt64(v, CultureInfo.InvariantCulture));
            if (op == "~")
            {
                if (v is long) return ~(long)v;
                if (v is ulong) return ~(ulong)v;
                if (v is uint) return ~(uint)v;
                return ~Convert.ToInt32(v, CultureInfo.InvariantCulture);
            }
            if (op == "+") return v;
            if (v is int) return unchecked(-(int)v);
            if (v is long) return unchecked(-(long)v);
            if (v is double) return -(double)v;
            if (v is decimal) return -(decimal)v;
            if (v is float) return -(float)v;
            if (v is uint) return -(long)(uint)v;
            if (Convertor.IsNumber(v)) return -Convert.ToInt32(v, CultureInfo.InvariantCulture);
            return Binary("-", TimeSpan.Zero, v);
        }

        private static string OperatorName(string op)
        {
            switch (op)
            {
                case "+": return "op_Addition";
                case "-": return "op_Subtraction";
                case "*": return "op_Multiply";
                case "/": return "op_Division";
                case "%": return "op_Modulus";
                case "<": return "op_LessThan";
                case ">": return "op_GreaterThan";
                case "<=": return "op_LessThanOrEqual";
                case ">=": return "op_GreaterThanOrEqual";
                case "&": return "op_BitwiseAnd";
                case "|": return "op_BitwiseOr";
                default: return null;
            }
        }
    }

    // ========================================================================
    //  Statements
    // ========================================================================

    internal abstract class Stmt
    {
        public string Where;

        public Signal Exec(Context c)
        {
            try { return Run(c); }
            catch (Exception ex)
            {
                // Remember the innermost script location without changing the type.
                if (Where != null && !ex.Data.Contains("CsInterp.Where")) ex.Data["CsInterp.Where"] = Where;
                throw;
            }
        }

        protected abstract Signal Run(Context c);

        protected static bool Test(Expr e, Context c) { return (bool)Convertor.Implicit(e.Eval(c), typeof(bool)); }
    }

    internal sealed class ExprStmt : Stmt
    {
        public Expr Expression;
        protected override Signal Run(Context c) { Expression.Eval(c); return Signal.None; }
    }

    internal sealed class DeclStmt : Stmt
    {
        public TypeName Type;
        public readonly List<KeyValuePair<string, Expr>> Variables = new List<KeyValuePair<string, Expr>>();

        protected override Signal Run(Context c)
        {
            Type type = c.Runtime.DeclaredType(Type);
            foreach (KeyValuePair<string, Expr> v in Variables)
            {
                object value = v.Value == null ? Runtime.Default(type) : v.Value.Eval(c);
                MethodGroup g = value as MethodGroup;
                if (g != null && type != null) value = Lambdas.FromGroup(g, type, c);
                value = Convertor.Implicit(value, type);
                // "var" fixes the type from the first value.
                Type fixedType = type;
                if (fixedType == null && (value is ValueType || value is string)) fixedType = value.GetType();
                c.Scope.Declare(v.Key, fixedType, value);
            }
            return Signal.None;
        }
    }

    internal sealed class Block : Stmt
    {
        public readonly List<Stmt> Statements = new List<Stmt>();

        protected override Signal Run(Context c)
        {
            Context inner = c.Child();
            Signal s = RunList(Statements, inner);
            c.ReturnValue = inner.ReturnValue;
            return s;
        }

        public static Signal RunList(List<Stmt> statements, Context c)
        {
            foreach (Stmt statement in statements)
            {
                Signal s = statement.Exec(c);
                if (s != Signal.None) return s;
            }
            return Signal.None;
        }
    }

    internal sealed class IfStmt : Stmt
    {
        public Expr Condition;
        public Stmt Then, Else;

        protected override Signal Run(Context c)
        {
            Stmt branch = Test(Condition, c) ? Then : Else;
            return branch == null ? Signal.None : branch.Exec(c);
        }
    }

    /// <summary>while, do and for.</summary>
    internal sealed class LoopStmt : Stmt
    {
        public Stmt Init, Body;
        public Expr Condition;
        public List<Expr> Step = new List<Expr>();
        public bool TestAfter;

        protected override Signal Run(Context c)
        {
            Context loop = c.Child();
            if (Init != null) Init.Exec(loop);
            bool first = TestAfter;
            while (first || Condition == null || Test(Condition, loop))
            {
                first = false;
                Signal s = Body.Exec(loop);
                if (s == Signal.Break) break;
                if (s == Signal.Return) { c.ReturnValue = loop.ReturnValue; return s; }
                foreach (Expr e in Step) e.Eval(loop);
            }
            return Signal.None;
        }
    }

    internal sealed class ForeachStmt : Stmt
    {
        public TypeName Type;
        public string Name;
        public Expr Source;
        public Stmt Body;

        protected override Signal Run(Context c)
        {
            IEnumerable source = Source.Eval(c) as IEnumerable;
            if (source == null) throw new InvalidOperationException("foreach needs a non null sequence");
            Type type = c.Runtime.DeclaredType(Type);
            foreach (object item in source)
            {
                Context inner = c.Child(); // fresh variable per iteration, as in C# 5
                inner.Scope.Declare(Name, type, type == null ? item : Convertor.Cast(item, type));
                Signal s = Body.Exec(inner);
                if (s == Signal.Break) break;
                if (s == Signal.Return) { c.ReturnValue = inner.ReturnValue; return s; }
            }
            return Signal.None;
        }
    }

    internal sealed class SwitchStmt : Stmt
    {
        public Expr Value;
        public readonly List<KeyValuePair<List<Expr>, List<Stmt>>> Sections = new List<KeyValuePair<List<Expr>, List<Stmt>>>();

        protected override Signal Run(Context c)
        {
            object value = Value.Eval(c);
            Context inner = c.Child();
            // A null label expression marks "default".
            var section = Sections.FirstOrDefault(s => s.Key.Any(
                              l => l != null && (bool)Operators.Binary("==", value, l.Eval(inner))));
            if (section.Value == null) section = Sections.FirstOrDefault(s => s.Key.Contains(null));
            if (section.Value == null) return Signal.None;
            Signal signal = Block.RunList(section.Value, inner);
            c.ReturnValue = inner.ReturnValue;
            return signal == Signal.Break ? Signal.None : signal;
        }
    }

    internal sealed class JumpStmt : Stmt
    {
        public Signal Signal;
        public Expr Value;

        protected override Signal Run(Context c)
        {
            if (Signal == Signal.Return) c.ReturnValue = Value == null ? null : Value.Eval(c);
            return Signal;
        }
    }

    internal sealed class ThrowStmt : Stmt
    {
        public Expr Value;

        protected override Signal Run(Context c)
        {
            if (Value == null) ExceptionDispatchInfo.Capture(c.Caught).Throw();
            Exception ex = Value.Eval(c) as Exception;
            if (ex == null) throw new InvalidOperationException("Only exceptions can be thrown");
            throw ex;
        }
    }

    internal sealed class Catch
    {
        public TypeName Type;
        public string Name;
        public Stmt Body;
    }

    internal sealed class TryStmt : Stmt
    {
        public Stmt Body, Finally;
        public readonly List<Catch> Catches = new List<Catch>();

        protected override Signal Run(Context c)
        {
            try
            {
                return Body.Exec(c);
            }
            catch (Exception ex)
            {
                foreach (Catch handler in Catches)
                {
                    if (handler.Type != null && !c.Runtime.Resolve(handler.Type).IsInstanceOfType(ex)) continue;
                    Context inner = c.Child();
                    inner.Caught = ex;
                    if (handler.Name != null) inner.Scope.Declare(handler.Name, null, ex);
                    Signal s = handler.Body.Exec(inner);
                    c.ReturnValue = inner.ReturnValue;
                    return s;
                }
                throw;
            }
            finally
            {
                if (Finally != null) Finally.Exec(c);
            }
        }
    }

    /// <summary>using (...) body  and  lock (...) body.</summary>
    internal sealed class GuardStmt : Stmt
    {
        public bool IsLock;
        public Stmt Declaration;
        public Expr Resource;
        public Stmt Body;

        protected override Signal Run(Context c)
        {
            Context inner = c.Child();
            Signal s;
            if (IsLock)
            {
                lock (Resource.Eval(inner)) s = Body.Exec(inner);
            }
            else
            {
                List<IDisposable> owned = new List<IDisposable>();
                try
                {
                    if (Declaration != null)
                    {
                        Declaration.Exec(inner);
                        foreach (KeyValuePair<string, Expr> v in ((DeclStmt)Declaration).Variables)
                            owned.Add((IDisposable)inner.Scope.Find(v.Key).Value);
                    }
                    else owned.Add((IDisposable)Resource.Eval(inner));
                    s = Body.Exec(inner);
                }
                finally
                {
                    for (int i = owned.Count - 1; i >= 0; i--)
                        if (owned[i] != null) owned[i].Dispose();
                }
            }
            c.ReturnValue = inner.ReturnValue;
            return s;
        }
    }

    // ========================================================================
    //  Parser (recursive descent)
    // ========================================================================

    internal sealed class Parser
    {
        private static readonly string[] Modifiers =
            { "public", "private", "protected", "internal", "static", "readonly", "volatile", "sealed", "partial", "const" };

        private static readonly string[] Unsupported =
            { "yield", "await", "async", "goto", "unsafe", "fixed", "stackalloc", "interface", "struct",
              "delegate", "event", "operator", "implicit", "explicit", "abstract", "virtual", "override", "extern",
              "checked", "unchecked", "from", "base" };

        private static readonly string[][] Precedence =
        {
            new[] { "||" }, new[] { "&&" }, new[] { "|" }, new[] { "^" }, new[] { "&" }, new[] { "==", "!=" },
            new[] { "<", ">", "<=", ">=", "is", "as" }, new[] { "<<", ">>" }, new[] { "+", "-" }, new[] { "*", "/", "%" }
        };

        private readonly List<Token> _t;
        private int _p;

        public readonly List<Stmt> Statements = new List<Stmt>();
        public readonly List<ScriptClass> Classes = new List<ScriptClass>();
        public readonly List<Function> Functions = new List<Function>();
        public readonly List<Member> Properties = new List<Member>();
        public readonly List<string> Usings = new List<string>();
        public readonly Dictionary<string, TypeName> Aliases = new Dictionary<string, TypeName>();
        public Expr Result; // trailing expression without ';'

        public Parser(List<Token> tokens) { _t = tokens; }

        // ---- Token helpers --------------------------------------------------

        private Token Peek { get { return _t[_p]; } }
        private Token At(int offset) { return _t[Math.Min(_p + offset, _t.Count - 1)]; }
        private Token Next() { Token t = _t[_p]; if (_p < _t.Count - 1) _p++; return t; }
        private bool Is(string text) { return Peek.Text == text && Peek.Kind != Kind.String; }

        private bool Accept(string text)
        {
            if (!Is(text)) return false;
            Next();
            return true;
        }

        private Token Expect(string text)
        {
            if (!Is(text)) throw Fail("expected '" + text + "' but found '" + Peek.Text + "'");
            return Next();
        }

        private ScriptCompileException Fail(string message)
        {
            return new ScriptCompileException(Peek.Where + ": error: " + message);
        }

        private string Identifier()
        {
            if (Peek.Kind != Kind.Name) throw Fail("expected a name but found '" + Peek.Text + "'");
            Reject();
            return Next().Text.TrimStart('@');
        }

        private void Reject()
        {
            // "from" is only rejected where it starts a query expression.
            if (!Unsupported.Contains(Peek.Text)) return;
            if (Peek.Text == "from" && !(At(1).Kind == Kind.Name && At(2).Text == "in")) return;
            throw Fail("'" + Peek.Text + "' is not supported by this interpreter");
        }

        // ---- Top level -------------------------------------------------------

        public void ParseUnit()
        {
            while (Peek.Kind != Kind.End) TopLevel();
        }

        private void TopLevel()
        {
            SkipAttributes();
            if (Is("using") && At(1).Text != "(")
            {
                Next();
                TypeName name = Type();
                if (Accept("=")) Aliases[name.Name] = Type();
                else Usings.Add(name.Name);
                Expect(";");
                return;
            }
            if (Accept("namespace"))
            {
                Type();
                Expect("{");
                while (!Accept("}")) TopLevel();
                return;
            }

            int start = _p;
            bool isStatic = false;
            while (Modifiers.Contains(Peek.Text) && Peek.Text != "const") isStatic |= Next().Text == "static";
            if (Is("class") || Is("enum"))
            {
                Classes.Add(Class(Classes));
                return;
            }
            // "static int x;" at top level is just a variable in this interpreter.
            TypeName type = TryDeclarationHead();
            if (type != null && (At(1).Text == "(" || At(1).Text == "<"))
            {
                Function f = Method(type, Identifier(), true);
                Functions.Add(f);
                return;
            }
            if (type != null && At(1).Text == "{")
            {
                string name = Identifier();
                Expect("{");
                Properties.Add(Property(type, name, true));
                return;
            }
            _p = start;
            while (Modifiers.Contains(Peek.Text) && Peek.Text != "const") Next();

            Stmt s = Statement(true);
            Statements.Add(s);
        }

        private void SkipAttributes()
        {
            while (Is("["))
            {
                int depth = 0;
                do
                {
                    if (Is("[")) depth++;
                    else if (Is("]")) depth--;
                    if (Peek.Kind == Kind.End) throw Fail("unterminated attribute");
                    Next();
                } while (depth > 0);
            }
        }

        /// <summary>At "Type name" returns the type and stops before the name.</summary>
        private TypeName TryDeclarationHead()
        {
            int start = _p;
            TypeName type = TryType(true);
            if (type != null && Peek.Kind == Kind.Name)
            {
                string after = At(1).Text;
                if (after == "=" || after == ";" || after == "," || after == "(" || after == "<" ||
                    after == "{" || after == "in")
                    return type;
            }
            _p = start;
            return null;
        }

        private ScriptClass Class(List<ScriptClass> all)
        {
            bool isEnum = Next().Text == "enum";
            ScriptClass cls = new ScriptClass { Name = Identifier(), IsEnum = isEnum };
            if (Is(":") || Is("<") || Is("where")) throw Fail("inheritance, interfaces and generic classes are not supported");
            Expect("{");
            if (isEnum)
            {
                int next = 0;
                while (!Accept("}"))
                {
                    SkipAttributes();
                    string name = Identifier();
                    if (Accept("="))
                    {
                        bool negative = Accept("-");
                        if (!(Peek.Value is int)) throw Fail("enum values must be int literals");
                        next = (int)Next().Value;
                        if (negative) next = -next;
                    }
                    cls.Values.Add(new ScriptEnum { Class = cls, Name = name, Value = next++ });
                    if (!Accept(",")) { Expect("}"); break; }
                }
                Accept(";");
                return cls;
            }

            while (!Accept("}"))
            {
                SkipAttributes();
                bool isStatic = false;
                while (Modifiers.Contains(Peek.Text)) { string m = Next().Text; isStatic |= m == "static" || m == "const"; }
                if (Is("class") || Is("enum")) { all.Add(Class(all)); continue; }

                if (Peek.Text == cls.Name && At(1).Text == "(")
                {
                    Next();
                    Function ctor = new Function { Name = cls.Name, IsStatic = isStatic };
                    ctor.Parameters = Parameters();
                    if (Is(":")) throw Fail("constructor chaining is not supported");
                    ctor.Body = BlockStatement();
                    cls.Constructors.Add(ctor);
                    continue;
                }

                // "override" is allowed for the three methods of System.Object.
                if (Is("override") && (At(2).Text == "ToString" || At(2).Text == "Equals" || At(2).Text == "GetHashCode")) Next();
                TypeName type = Type();
                if (Is("this")) throw Fail("indexers are not supported");
                string member = Identifier();
                if (Is("(") || Is("<"))
                {
                    cls.Methods.Add(Method(type, member, isStatic));
                }
                else if (Accept("{"))
                {
                    cls.Members.Add(Property(type, member, isStatic));
                }
                else
                {
                    while (true)
                    {
                        Member field = new Member { Name = member, Type = type, IsStatic = isStatic };
                        if (Accept("=")) field.Initializer = Is("{") ? ArrayInitializer(type) : Expression();
                        cls.Members.Add(field);
                        if (!Accept(",")) break;
                        member = Identifier();
                    }
                    Expect(";");
                }
            }
            Accept(";");
            return cls;
        }

        private Member Property(TypeName type, string name, bool isStatic)
        {
            Member p = new Member { Name = name, Type = type, IsStatic = isStatic };
            while (!Accept("}"))
            {
                while (Modifiers.Contains(Peek.Text)) Next();
                string kind = Identifier();
                if (kind != "get" && kind != "set") throw Fail("expected get or set");
                if (Accept(";")) continue; // auto accessor
                Function f = new Function { Name = name, IsStatic = isStatic };
                if (kind == "get") { f.ReturnType = type; p.Getter = f; }
                else
                {
                    f.Parameters.Add(new Parameter { Name = "value", Type = type });
                    p.Setter = f;
                }
                f.Body = BlockStatement();
            }
            return p;
        }

        private Function Method(TypeName returnType, string name, bool isStatic)
        {
            Function f = new Function { Name = name, ReturnType = returnType, IsStatic = isStatic };
            List<string> generics = new List<string>();
            if (Accept("<"))
            {
                do generics.Add(Identifier()); while (Accept(","));
                Expect(">");
            }
            f.Parameters = Parameters();
            while (Is("where")) while (!Is("{") && Peek.Kind != Kind.End) Next();
            // Type parameters are erased to object.
            if (generics.Contains(returnType.Name)) f.ReturnType = null;
            foreach (Parameter p in f.Parameters)
                if (generics.Contains(p.Type.Name) || p.Type.Arguments.Any(a => generics.Contains(a.Name))) p.Type = null;
            f.Body = BlockStatement();
            return f;
        }

        private List<Parameter> Parameters()
        {
            List<Parameter> list = new List<Parameter>();
            Expect("(");
            while (!Accept(")"))
            {
                SkipAttributes();
                Parameter p = new Parameter();
                if (Is("this")) throw Fail("extension methods are not supported");
                if (Accept("ref")) p.ByRef = true;
                else if (Accept("out")) p.ByRef = p.IsOut = true;
                else if (Accept("params")) p.IsParams = true;
                p.Type = Type();
                p.Name = Identifier();
                if (Accept("=")) p.Default = Expression();
                list.Add(p);
                if (!Accept(",")) { Expect(")"); break; }
            }
            return list;
        }

        // ---- Types -----------------------------------------------------------

        private TypeName Type()
        {
            TypeName t = TryType(true);
            if (t == null) throw Fail("expected a type but found '" + Peek.Text + "'");
            return t;
        }

        /// <summary>Speculative: returns null and restores the position on failure.</summary>
        private TypeName TryType(bool suffixes)
        {
            int start = _p;
            if (Peek.Kind != Kind.Name || Unsupported.Contains(Peek.Text)) return null;
            TypeName t = new TypeName { Name = Next().Text };
            while (Is(".") && At(1).Kind == Kind.Name)
            {
                Next();
                t.Name += "." + Next().Text;
            }
            if (Is("<"))
            {
                Next();
                do
                {
                    TypeName a = TryType(true);
                    if (a == null) { _p = start; return null; }
                    t.Arguments.Add(a);
                } while (Accept(","));
                if (!Accept(">")) { _p = start; return null; }
            }
            if (!suffixes) return t;
            if (Is("?") && NullableFollows()) { Next(); t.Nullable = true; }
            while (Is("[") && (At(1).Text == "]" || At(1).Text == ","))
            {
                Next();
                int rank = 1;
                while (Accept(",")) rank++;
                if (!Accept("]")) { _p = start; return null; }
                t.Arrays.Add(rank);
            }
            return t;
        }

        private bool NullableFollows()
        {
            Token n = At(1);
            if (n.Text == ")" || n.Text == ">" || n.Text == "," || n.Text == "[") return true;
            if (n.Kind != Kind.Name) return false;
            string after = At(2).Text;
            return after == "=" || after == ";" || after == "," || after == "(" || after == ")" || after == "in" || after == "{";
        }

        // ---- Statements ------------------------------------------------------

        private Stmt BlockStatement()
        {
            Block b = new Block { Where = Peek.Where };
            Expect("{");
            while (!Accept("}"))
            {
                if (Peek.Kind == Kind.End) throw Fail("missing }");
                b.Statements.Add(Statement(false));
            }
            return b;
        }

        private Stmt Statement(bool topLevel)
        {
            string where = Peek.Where;
            Stmt s = StatementCore(topLevel);
            s.Where = where;
            return s;
        }

        private Stmt StatementCore(bool topLevel)
        {
            if (Is("{")) return BlockStatement();
            if (Accept(";")) return new Block();
            if (Accept("if"))
            {
                IfStmt s = new IfStmt { Condition = Parenthesized(), Then = Statement(false) };
                if (Accept("else")) s.Else = Statement(false);
                return s;
            }
            if (Accept("while")) return new LoopStmt { Condition = Parenthesized(), Body = Statement(false) };
            if (Accept("do"))
            {
                LoopStmt s = new LoopStmt { TestAfter = true, Body = Statement(false) };
                Expect("while");
                s.Condition = Parenthesized();
                Expect(";");
                return s;
            }
            if (Accept("for"))
            {
                LoopStmt s = new LoopStmt();
                Expect("(");
                if (!Accept(";"))
                {
                    TypeName type = TryDeclarationHead();
                    if (type != null) s.Init = Declaration(type);
                    else
                    {
                        Block init = new Block();
                        do init.Statements.Add(new ExprStmt { Expression = Expression() }); while (Accept(","));
                        // Run in the loop scope, not a nested one.
                        s.Init = init;
                    }
                    Expect(";");
                }
                if (!Is(";")) s.Condition = Expression();
                Expect(";");
                if (!Is(")"))
                    do s.Step.Add(Expression()); while (Accept(","));
                Expect(")");
                s.Body = Statement(false);
                return s;
            }
            if (Accept("foreach"))
            {
                Expect("(");
                ForeachStmt s = new ForeachStmt { Type = Type(), Name = Identifier() };
                Expect("in");
                s.Source = Expression();
                Expect(")");
                s.Body = Statement(false);
                return s;
            }
            if (Accept("switch")) return Switch();
            if (Accept("break")) { Expect(";"); return new JumpStmt { Signal = Signal.Break }; }
            if (Accept("continue")) { Expect(";"); return new JumpStmt { Signal = Signal.Continue }; }
            if (Accept("return"))
            {
                JumpStmt s = new JumpStmt { Signal = Signal.Return };
                if (!Is(";")) s.Value = Expression();
                Expect(";");
                return s;
            }
            if (Accept("throw"))
            {
                ThrowStmt s = new ThrowStmt();
                if (!Is(";")) s.Value = Expression();
                Expect(";");
                return s;
            }
            if (Accept("try"))
            {
                TryStmt s = new TryStmt { Body = BlockStatement() };
                while (Accept("catch"))
                {
                    Catch h = new Catch();
                    if (Accept("("))
                    {
                        h.Type = Type();
                        if (!Is(")")) h.Name = Identifier();
                        Expect(")");
                    }
                    h.Body = BlockStatement();
                    s.Catches.Add(h);
                }
                if (Accept("finally")) s.Finally = BlockStatement();
                if (s.Catches.Count == 0 && s.Finally == null) throw Fail("try needs catch or finally");
                return s;
            }
            if (Accept("using"))
            {
                GuardStmt s = new GuardStmt();
                Expect("(");
                TypeName type = TryDeclarationHead();
                if (type != null) s.Declaration = Declaration(type);
                else s.Resource = Expression();
                Expect(")");
                s.Body = Statement(false);
                return s;
            }
            if (Accept("lock")) return new GuardStmt { IsLock = true, Resource = Parenthesized(), Body = Statement(false) };

            Reject();
            bool constant = Accept("const");
            TypeName declared = TryDeclarationHead();
            if (declared != null && At(1).Text != "(" && At(1).Text != "<")
            {
                Stmt d = Declaration(declared);
                Expect(";");
                return d;
            }
            if (constant || declared != null) throw Fail("local functions and local types are not C# 5");

            Expr e = Expression();
            if (topLevel && Peek.Kind == Kind.End)
            {
                Result = e;
                return new Block();
            }
            Expect(";");
            return new ExprStmt { Expression = e };
        }

        private DeclStmt Declaration(TypeName type)
        {
            DeclStmt d = new DeclStmt { Type = type, Where = Peek.Where };
            do
            {
                string name = Identifier();
                Expr value = null;
                if (Accept("=")) value = Is("{") ? ArrayInitializer(type) : Expression();
                d.Variables.Add(new KeyValuePair<string, Expr>(name, value));
            } while (Accept(","));
            return d;
        }

        private Stmt Switch()
        {
            SwitchStmt s = new SwitchStmt { Value = Parenthesized() };
            Expect("{");
            while (!Accept("}"))
            {
                List<Expr> labels = new List<Expr>();
                while (Is("case") || Is("default"))
                {
                    if (Accept("default")) labels.Add(null);
                    else { Next(); labels.Add(Expression()); }
                    Expect(":");
                }
                if (labels.Count == 0) throw Fail("expected case or default");
                List<Stmt> body = new List<Stmt>();
                while (!Is("case") && !Is("default") && !Is("}")) body.Add(Statement(false));
                s.Sections.Add(new KeyValuePair<List<Expr>, List<Stmt>>(labels, body));
            }
            return s;
        }

        // ---- Expressions -----------------------------------------------------

        private Expr Parenthesized()
        {
            Expect("(");
            Expr e = Expression();
            Expect(")");
            return e;
        }

        private Expr Expression()
        {
            if (IsLambda()) return Lambda();
            Expr left = Conditional();

            string op = Peek.Text;
            if (op == "=" || op == "+=" || op == "-=" || op == "*=" || op == "/=" || op == "%=" ||
                op == "&=" || op == "|=" || op == "^=" || op == "<<=")
            {
                Next();
                return new AssignExpr { Left = left, Op = op == "=" ? "=" : op.Substring(0, op.Length - 1), Right = Expression() };
            }
            if (op == ">" && Adjacent(">="))
            {
                Next();
                Next();
                return new AssignExpr { Left = left, Op = ">>", Right = Expression() };
            }
            return left;
        }

        private bool Adjacent(string second)
        {
            return At(1).Text == second && At(1).Position == Peek.Position + Peek.Length;
        }

        private bool IsLambda()
        {
            if (Peek.Kind == Kind.Name && At(1).Text == "=>") return true;
            if (!Is("(")) return false;
            int depth = 0;
            for (int i = 0; At(i).Kind != Kind.End; i++)
            {
                if (At(i).Text == "(") depth++;
                else if (At(i).Text == ")" && --depth == 0) return At(i + 1).Text == "=>";
            }
            return false;
        }

        private Expr Lambda()
        {
            Function f = new Function { Name = "lambda" };
            if (Peek.Kind == Kind.Name) f.Parameters.Add(new Parameter { Name = Identifier() });
            else
            {
                Expect("(");
                while (!Accept(")"))
                {
                    Parameter p = new Parameter();
                    if (At(1).Text != "," && At(1).Text != ")") p.Type = Type();
                    p.Name = Identifier();
                    f.Parameters.Add(p);
                    if (!Accept(",")) { Expect(")"); break; }
                }
            }
            Expect("=>");
            if (Is("{")) f.Body = BlockStatement();
            else f.Expression = Expression();
            return new LambdaExpr { Function = f };
        }

        private Expr Conditional()
        {
            Expr test = Coalesce();
            if (!Accept("?")) return test;
            Expr then = Expression();
            Expect(":");
            return new ConditionalExpr { Test = test, Then = then, Else = Expression() };
        }

        private Expr Coalesce()
        {
            Expr left = Binary(0);
            if (!Accept("??")) return left;
            return new BinaryExpr { Op = "??", Left = left, Right = Coalesce() };
        }

        private Expr Binary(int level)
        {
            if (level == Precedence.Length) return Unary();
            Expr left = Binary(level + 1);
            while (true)
            {
                string op = Peek.Text;
                int width = 1;
                // Rebuild ">>" from two touching '>' tokens.
                if (op == ">" && Adjacent(">")) { op = ">>"; width = 2; }
                else if (op == ">" && Adjacent(">=")) return left; // ">>=" assignment
                if (Peek.Kind == Kind.String || !Precedence[level].Contains(op)) return left;
                for (int i = 0; i < width; i++) Next();

                if (op == "is" || op == "as")
                    left = new TypeExpr { Op = op, Operand = left, Type = Type() };
                else
                    left = new BinaryExpr { Op = op, Left = left, Right = Binary(level + 1) };
            }
        }

        private Expr Unary()
        {
            string op = Peek.Text;
            if (op == "!" || op == "-" || op == "+" || op == "~" || op == "++" || op == "--")
            {
                Next();
                return new UnaryExpr { Op = op, Operand = Unary() };
            }
            if (op == "(")
            {
                Expr cast = TryCast();
                if (cast != null) return cast;
            }
            return Postfix(Primary());
        }

        private Expr TryCast()
        {
            int start = _p;
            Next();
            TypeName type = TryType(true);
            if (type != null && Accept(")"))
            {
                bool certain = Runtime.IsKeywordType(type.Name) || type.Nullable || type.Arrays.Count > 0;
                Token n = Peek;
                bool operand = n.Kind == Kind.Name ? n.Text != "is" && n.Text != "as"
                    : n.Kind != Kind.Symbol && n.Kind != Kind.End;
                if (n.Text == "(" || n.Text == "!" || n.Text == "~") operand = true;
                if (certain && (n.Text == "-" || n.Text == "+")) operand = true;
                if (operand) return new TypeExpr { Op = "cast", Type = type, Operand = Unary() };
            }
            _p = start;
            return null;
        }

        private Expr Primary()
        {
            Token t = Peek;
            if (t.Kind == Kind.Number || t.Kind == Kind.String || t.Kind == Kind.Char)
            {
                Next();
                return new Constant { Value = t.Value };
            }
            if (t.Text == "(") return Parenthesized();
            if (t.Kind != Kind.Name) throw Fail("unexpected '" + t.Text + "'");

            if (Accept("true")) return new Constant { Value = true };
            if (Accept("false")) return new Constant { Value = false };
            if (Accept("null")) return new Constant { Value = null };
            if (Accept("this")) return new ThisExpr();
            if (Accept("new")) return New();
            if (Is("typeof") || Is("default"))
            {
                string op = Next().Text;
                Expect("(");
                TypeExpr e = new TypeExpr { Op = op, Type = Type() };
                Expect(")");
                return e;
            }
            NameExpr name = new NameExpr { Name = Identifier() };
            name.TypeArguments = TryTypeArguments();
            return name;
        }

        /// <summary>Distinguishes F&lt;int&gt;(x) from a less than comparison.</summary>
        private List<TypeName> TryTypeArguments()
        {
            if (!Is("<")) return null;
            int start = _p;
            Next();
            List<TypeName> list = new List<TypeName>();
            do
            {
                TypeName a = TryType(true);
                if (a == null) { _p = start; return null; }
                list.Add(a);
            } while (Accept(","));
            if (Accept(">") && (Is("(") || Is(")") || Is(".") || Is(";") || Is(",") || Is("]"))) return list;
            _p = start;
            return null;
        }

        private Expr Postfix(Expr e)
        {
            while (true)
            {
                if (Accept("."))
                {
                    MemberExpr m = new MemberExpr { Target = e, Name = Identifier() };
                    m.TypeArguments = TryTypeArguments();
                    e = m;
                }
                else if (Accept("("))
                {
                    e = new CallExpr { Callee = e, Arguments = Arguments(")") };
                }
                else if (Accept("["))
                {
                    e = new IndexExpr { Target = e, Indexes = Arguments("]").Select(a => a.Value).ToArray() };
                }
                else if (Is("++") || Is("--"))
                {
                    e = new UnaryExpr { Op = "p" + Next().Text, Operand = e };
                }
                else return e;
            }
        }

        private ArgumentExpr[] Arguments(string close)
        {
            List<ArgumentExpr> list = new List<ArgumentExpr>();
            while (!Accept(close))
            {
                ArgumentExpr a = new ArgumentExpr();
                if (Accept("ref")) a.ByRef = true;
                else if (Accept("out")) a.ByRef = a.IsOut = true;
                if (Peek.Kind == Kind.Name && At(1).Text == ":") throw Fail("named arguments are not supported");
                a.Value = Expression();
                list.Add(a);
                if (!Accept(",")) { Expect(close); break; }
            }
            return list.ToArray();
        }

        private Expr New()
        {
            NewExpr n = new NewExpr { Arguments = new ArgumentExpr[0] };
            if (Accept("["))
            {
                Expect("]");
                n.Items = ItemList();
                return n;
            }
            if (Is("{"))
            {
                Next();
                n.Members = new List<KeyValuePair<string, Expr>>();
                while (!Accept("}"))
                {
                    string name = Peek.Text;
                    Expr value;
                    if (At(1).Text == "=") { Next(); Next(); value = Expression(); }
                    else
                    {
                        value = Expression();
                        MemberExpr m = value as MemberExpr;
                        NameExpr plain = value as NameExpr;
                        if (m == null && plain == null) throw Fail("anonymous member needs a name");
                        name = m != null ? m.Name : plain.Name;
                    }
                    n.Members.Add(new KeyValuePair<string, Expr>(name, value));
                    if (!Accept(",")) { Expect("}"); break; }
                }
                return n;
            }

            TypeName type = TryType(false);
            if (type == null) throw Fail("expected a type after new");
            n.Type = type;
            if (Is("?")) { Next(); type.Nullable = true; }

            if (Accept("["))
            {
                if (!Is("]") && !Is(",")) n.Lengths = Arguments("]").Select(a => a.Value).ToArray();
                else
                {
                    int rank = 1;
                    while (Accept(",")) rank++;
                    Expect("]");
                    type.Arrays.Add(rank);
                }
                if (n.Lengths != null) type.Arrays.Add(n.Lengths.Length);
                while (Is("["))
                {
                    Next();
                    Expect("]");
                    type.Arrays.Add(1);
                }
                if (Is("{")) n.Items = ItemList();
                return n;
            }

            if (Accept("(")) n.Arguments = Arguments(")");
            if (Is("{"))
            {
                if (At(1).Kind == Kind.Name && At(2).Text == "=")
                {
                    Next();
                    n.Members = new List<KeyValuePair<string, Expr>>();
                    while (!Accept("}"))
                    {
                        string name = Identifier();
                        Expect("=");
                        n.Members.Add(new KeyValuePair<string, Expr>(name, Expression()));
                        if (!Accept(",")) { Expect("}"); break; }
                    }
                }
                else n.Items = ItemList();
            }
            return n;
        }

        private List<Expr[]> ItemList()
        {
            List<Expr[]> items = new List<Expr[]>();
            Expect("{");
            while (!Accept("}"))
            {
                if (Accept("{"))
                {
                    List<Expr> group = new List<Expr>();
                    do group.Add(Expression()); while (Accept(","));
                    Expect("}");
                    items.Add(group.ToArray());
                }
                else items.Add(new[] { Expression() });
                if (!Accept(",")) { Expect("}"); break; }
            }
            return items;
        }

        private Expr ArrayInitializer(TypeName type)
        {
            if (type.Arrays.Count == 0) throw Fail("only arrays can use a bare { } initializer");
            return new NewExpr { Type = type, Arguments = new ArgumentExpr[0], Items = ItemList() };
        }
    }

    // ========================================================================
    //  Engine
    // ========================================================================

    /// <summary>
    /// Parses script text into a tree and walks it. Nothing is written to disk
    /// and no process is started by the engine itself.
    /// </summary>
    public sealed class ScriptEngine
    {
        public readonly PropertyEvaluator Properties = new PropertyEvaluator();
        public readonly List<string> References = new List<string>();
        /// <summary>Script call depth limit. Low by default because hosts have small stacks.</summary>
        public int MaxDepth = 200;
        internal readonly List<Assembly> LoadedReferences = new List<Assembly>();
        private readonly ExpandoObject _variables = new ExpandoObject();
        private Runtime _session; // state kept between REPL submissions

        static ScriptEngine()
        {
            // Make common framework types resolvable by short name.
            foreach (string name in new[] { "System", "System.Core", "System.Xml", "System.Xml.Linq" })
                LoadAssembly(name);
        }

        public IDictionary<string, object> Variables { get { return _variables; } }

        // Script visible functions.
        public void Print(object value) { Console.WriteLine(Text.ToText(value)); }
        public string Expand(string text) { return Properties.Expand(text); }
        public object Eval(string text) { return Properties.Evaluate(text); }

        /// <summary>
        /// Runs script or program text. Returns the value of a trailing expression,
        /// of a "return x;" statement, or of an int Main.
        /// </summary>
        public object Execute(string code, string fileName, string[] args)
        {
            return Run(new Runtime(this), code, fileName, args ?? new string[0]);
        }

        public object ExecuteFile(string path, string[] args)
        {
            string full = Path.GetFullPath(path);
            Properties.Set("ScriptFile", full);
            Properties.Set("ScriptDirectory", Path.GetDirectoryName(full));
            return Execute(File.ReadAllText(full), full, args);
        }

        /// <summary>Like Execute, but variables and declarations persist.</summary>
        public object Submit(string code)
        {
            return Submit(code, "repl");
        }

        /// <summary>Submit with the file name to show in error messages.</summary>
        public object Submit(string code, string fileName)
        {
            if (_session == null) _session = new Runtime(this);
            return Run(_session, code, fileName, new string[0]);
        }

        private object Run(Runtime runtime, string code, string fileName, string[] args)
        {
            List<Parser> units = new List<Parser>();
            List<string> refs = new List<string>(References);
            Parse(code, fileName, units, refs, new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            foreach (string r in refs)
            {
                Assembly a = LoadAssembly(r);
                if (!LoadedReferences.Contains(a)) LoadedReferences.Add(a);
            }
            runtime.ForgetTypes();
            runtime.Globals.Declare("Args", typeof(string[]), args);
            runtime.Globals.Declare("V", null, _variables);

            foreach (Parser unit in units)
            {
                runtime.Namespaces.AddRange(unit.Usings);
                foreach (KeyValuePair<string, TypeName> a in unit.Aliases) runtime.Aliases[a.Key] = a.Value;
                foreach (ScriptClass cls in unit.Classes) runtime.Classes[cls.Name] = cls;
                foreach (Member p in unit.Properties)
                {
                    runtime.Module.Members.RemoveAll(m => m.Name == p.Name);
                    runtime.Module.Members.Add(p);
                }
                foreach (Function f in unit.Functions)
                {
                    // A redeclaration with the same parameter count replaces the old one.
                    runtime.Module.Methods.RemoveAll(m => m.Name == f.Name && m.Parameters.Count == f.Parameters.Count);
                    runtime.Module.Methods.Add(f);
                }
            }

            Context c = new Context { Runtime = runtime, Scope = runtime.Globals, Class = runtime.Module };
            object result = null;
            bool hasStatements = units.Any(u => u.Statements.Count > 0 || u.Result != null);
            foreach (Parser unit in units)
            {
                if (Block.RunList(unit.Statements, c) == Signal.Return) return Unwrap(c.ReturnValue);
                if (unit.Result != null)
                {
                    result = unit.Result.Eval(c);
                    if (result is MethodGroup || result is TypeValue || result is NamespaceValue || result is Closure)
                        throw new ScriptCompileException("The final expression is not a value");
                }
            }

            // No top level statements but a static Main: run it as a program.
            if (!hasStatements)
            {
                // Only classes from this submission, so an earlier Main is not run again.
                ScriptClass cls = units.SelectMany(u => u.Classes).FirstOrDefault(x => x.Methods.Any(m => m.Name == "Main" && m.IsStatic));
                if (cls != null)
                {
                    Function main = cls.Methods.First(m => m.Name == "Main" && m.IsStatic);
                    runtime.EnsureStatics(cls);
                    object[] passed = main.Parameters.Count == 0 ? new object[0] : new object[] { args };
                    result = runtime.Call(main, cls, null, passed, null, 0);
                }
            }
            return Unwrap(result);
        }

        private static object Unwrap(object value)
        {
            ScriptEnum e = value as ScriptEnum;
            return e != null ? (object)e.ToString() : value;
        }

        /// <summary>Parses a file and, first, everything it #loads.</summary>
        private static void Parse(string code, string fileName, List<Parser> units, List<string> refs, HashSet<string> loaded)
        {
            string dir = File.Exists(fileName) ? Path.GetDirectoryName(Path.GetFullPath(fileName)) : Environment.CurrentDirectory;
            List<Token> tokens = Lexer.Lex(code, fileName, (kind, raw) =>
            {
                string value = Environment.ExpandEnvironmentVariables(raw);
                string local = Path.Combine(dir, value);
                if (kind == "r") refs.Add(File.Exists(local) ? Path.GetFullPath(local) : value);
                else
                {
                    string full = Path.GetFullPath(local);
                    if (loaded.Add(full)) Parse(File.ReadAllText(full), full, units, refs, loaded);
                }
            });
            Parser parser = new Parser(tokens);
            parser.ParseUnit();
            units.Add(parser);
        }

        /// <summary>Loads by path or by name. Read only: nothing is copied or compiled.</summary>
        private static Assembly LoadAssembly(string reference)
        {
            if (File.Exists(reference)) return Assembly.LoadFrom(Path.GetFullPath(reference));
            string name = reference.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? reference.Substring(0, reference.Length - 4) : reference;
#pragma warning disable 618
            Assembly a = Assembly.LoadWithPartialName(name);
#pragma warning restore 618
            if (a == null) throw new FileNotFoundException("Reference not found: " + reference);
            return a;
        }
    }

    // ========================================================================
    //  Project files (a small MSBuild dialect)
    // ========================================================================

    /// <summary>
    /// Supports PropertyGroup, Target (DependsOnTargets), Message, Condition and
    /// Script (inline C# or File=), either inside a Target or directly under the
    /// root element. This is not MSBuild.
    /// </summary>
    public sealed class ProjectRunner
    {
        private readonly ScriptEngine _engine;
        private readonly HashSet<string> _done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _globals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _directory;
        private string _file;
        private List<int> _lines;

        public ProjectRunner(ScriptEngine engine) { _engine = engine; }

        public void Run(string path, string target, IDictionary<string, string> globals)
        {
            _file = Path.GetFullPath(path);
            _directory = Path.GetDirectoryName(_file);
            _done.Clear();

            PropertyEvaluator p = _engine.Properties;
            p.Set("MSBuildThisFileDirectory", _directory + Path.DirectorySeparatorChar);
            p.Set("MSBuildThisFile", Path.GetFileName(_file));
            foreach (KeyValuePair<string, string> g in globals)
            {
                p.Set(g.Key, g.Value);
                _globals.Add(g.Key); // command line values win over the file
            }

            XmlDocument doc = new XmlDocument();
            doc.XmlResolver = null; // no external DTD or entity loading
            doc.Load(_file);
            XmlElement root = doc.DocumentElement;

            foreach (XmlElement group in Children(root, "PropertyGroup"))
                ApplyProperties(group);

            // Scripts directly under the root run first, in document order, and
            // share variables, methods and classes with each other.
            _lines = CodeLines(_file);
            foreach (XmlElement script in Children(root, "Script"))
                if (Condition(script)) RunScript(script, root, true);

            List<XmlElement> targets = Children(root, "Target").ToList();
            if (targets.Count == 0) return;
            string name = target;
            if (string.IsNullOrEmpty(name)) name = root.GetAttribute("DefaultTargets");
            if (string.IsNullOrEmpty(name)) name = targets[0].GetAttribute("Name");
            foreach (string n in SplitList(name)) RunTarget(n, targets);
        }

        private static IEnumerable<XmlElement> Children(XmlElement parent, string localName)
        {
            return parent.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == localName);
        }

        private static IEnumerable<string> SplitList(string list)
        {
            return list.Split(';').Select(s => s.Trim()).Where(s => s.Length > 0);
        }

        private void ApplyProperties(XmlElement group)
        {
            if (!Condition(group)) return;
            foreach (XmlElement e in group.ChildNodes.OfType<XmlElement>())
            {
                if (_globals.Contains(e.LocalName) || !Condition(e)) continue;
                _engine.Properties.Set(e.LocalName, _engine.Properties.Expand(e.InnerText));
            }
        }

        private void RunTarget(string name, List<XmlElement> targets)
        {
            // Marking before running also stops dependency cycles.
            if (!_done.Add(name)) return;
            XmlElement target = targets.FirstOrDefault(
                t => t.GetAttribute("Name").Equals(name, StringComparison.OrdinalIgnoreCase));
            if (target == null) throw new ArgumentException("Target not found: " + name);
            if (!Condition(target)) return;

            foreach (string dep in SplitList(_engine.Properties.Expand(target.GetAttribute("DependsOnTargets"))))
                RunTarget(dep, targets);

            foreach (XmlElement task in target.ChildNodes.OfType<XmlElement>())
            {
                if (task.LocalName == "PropertyGroup") { ApplyProperties(task); continue; }
                if (!Condition(task)) continue;
                if (task.LocalName == "Message")
                {
                    Console.WriteLine(_engine.Properties.Expand(task.GetAttribute("Text")));
                }
                else if (task.LocalName == "Script")
                {
                    RunScript(task, target.OwnerDocument.DocumentElement, false);
                }
                else
                {
                    throw new NotSupportedException("Unknown task: " + task.LocalName);
                }
            }
        }

        private void RunScript(XmlElement script, XmlElement root, bool shared)
        {
            // Inline code is NOT $(...) expanded: use Expand() inside the script.
            string file = _engine.Properties.Expand(script.GetAttribute("File"));
            string name = _file, code;
            if (file.Length > 0)
            {
                name = Path.Combine(_directory, file);
                code = File.ReadAllText(name);
            }
            else
            {
                // Pad with blank lines so errors report the line in the XML file.
                int index = root.OwnerDocument.GetElementsByTagName("*").OfType<XmlElement>()
                    .Where(e => e.LocalName == "Script").ToList().IndexOf(script);
                code = new string('\n', _lines[index] - 1) + script.InnerText;
            }
            if (shared) _engine.Submit(code, name);
            else _engine.Execute(code, name, null);
        }

        /// <summary>Line on which the code of each Script element starts.</summary>
        private static List<int> CodeLines(string path)
        {
            return XDocument.Load(path, LoadOptions.SetLineInfo).Descendants()
                .Where(e => e.Name.LocalName == "Script")
                .Select(e => ((IXmlLineInfo)(e.Nodes().FirstOrDefault() ?? (XNode)e)).LineNumber)
                .ToList();
        }

        private bool Condition(XmlElement e)
        {
            string text = e.GetAttribute("Condition");
            return text.Trim().Length == 0 || new ConditionParser(text, _engine.Properties, _directory).Parse();
        }
    }

    /// <summary>
    /// Recursive descent parser for conditions. Operands are expanded one by one,
    /// so property values can never change the structure of the expression.
    /// </summary>
    internal sealed class ConditionParser
    {
        private readonly List<string> _tokens = new List<string>();
        private readonly PropertyEvaluator _props;
        private readonly string _directory;
        private int _pos;

        public ConditionParser(string text, PropertyEvaluator props, string directory)
        {
            _props = props;
            _directory = directory;
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                int start = i;
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '\'') i = Text.SkipQuoted(text, i);
                else if (c == '$' && i + 1 < text.Length && text[i + 1] == '(') i = Text.FindClose(text, i + 1) + 1;
                else if (c == '(' || c == ')') i++;
                else if ("=!<>".IndexOf(c) >= 0)
                {
                    i++;
                    if (i < text.Length && text[i] == '=') i++;
                }
                else
                {
                    while (i < text.Length && !char.IsWhiteSpace(text[i]) && "()=!<>'".IndexOf(text[i]) < 0) i++;
                }
                _tokens.Add(text.Substring(start, i - start));
            }
        }

        public bool Parse()
        {
            bool result = Or();
            if (_pos != _tokens.Count) throw new FormatException("Unexpected token in condition: " + Peek());
            return result;
        }

        private string Peek() { return _pos < _tokens.Count ? _tokens[_pos] : ""; }

        private string Next()
        {
            if (_pos >= _tokens.Count) throw new FormatException("Condition ended unexpectedly");
            return _tokens[_pos++];
        }

        private bool Accept(string token)
        {
            if (!Peek().Equals(token, StringComparison.OrdinalIgnoreCase)) return false;
            _pos++;
            return true;
        }

        private bool Or()
        {
            bool value = And();
            while (Accept("or")) value |= And(); // |= always evaluates the right side
            return value;
        }

        private bool And()
        {
            bool value = Unary();
            while (Accept("and")) value &= Unary();
            return value;
        }

        private bool Unary()
        {
            if (Accept("!")) return !Unary();
            if (Accept("("))
            {
                bool inner = Or();
                if (!Accept(")")) throw new FormatException("Missing ) in condition");
                return inner;
            }
            if (Accept("Exists"))
            {
                if (!Accept("(")) throw new FormatException("Expected ( after Exists");
                string path = Path.Combine(_directory, Value(Next()));
                if (!Accept(")")) throw new FormatException("Missing ) after Exists");
                return File.Exists(path) || Directory.Exists(path);
            }

            string left = Value(Next());
            string op = Peek();
            if (op != "==" && op != "!=" && op != "<" && op != ">" && op != "<=" && op != ">=")
                return left.Equals("true", StringComparison.OrdinalIgnoreCase);
            _pos++;
            string right = Value(Next());
            if (op == "==") return left.Equals(right, StringComparison.OrdinalIgnoreCase);
            if (op == "!=") return !left.Equals(right, StringComparison.OrdinalIgnoreCase);

            double a = double.Parse(left, CultureInfo.InvariantCulture);
            double b = double.Parse(right, CultureInfo.InvariantCulture);
            if (op == "<") return a < b;
            if (op == ">") return a > b;
            return op == "<=" ? a <= b : a >= b;
        }

        private string Value(string token)
        {
            if (token.Length >= 2 && token[0] == '\'') token = token.Substring(1, token.Length - 2);
            return _props.Expand(token);
        }
    }

    // ========================================================================
    //  COM server
    // ========================================================================

    /// <summary>
    /// The automation contract. InterfaceIsDual gives both vtable calls (C++)
    /// and IDispatch late binding (VBScript, JScript, VBA). Never reorder or
    /// renumber members after release: publish a new interface instead.
    /// </summary>
    [ComVisible(true)]
    [Guid("B3A0E6C1-5D42-4F8E-9C77-2A1B6E0D4F21")]
    [InterfaceType(ComInterfaceType.InterfaceIsDual)]
    public interface ICsEngine
    {
        [DispId(1)] object Eval(string expression);
        [DispId(2)] object Run(string code);
        [DispId(3)] object RunFile(string path, [Optional] object args);
        [DispId(4)] string Expand(string text);
        [DispId(5)] void SetVariable(string name, object value);
        [DispId(6)] object GetVariable(string name);
        [DispId(7)] void SetProperty(string name, string value);
        [DispId(8)] void AddReference(string assemblyPath);
        [DispId(9)] string Output { get; }
    }

    /// <summary>COM coclass. COM requires a public parameterless constructor.</summary>
    [ComVisible(true)]
    [Guid(ComEngine.ClassId)]
    [ProgId(ComEngine.ProgIdName)]
    [ClassInterface(ClassInterfaceType.None)]
    [ComDefaultInterface(typeof(ICsEngine))]
    public sealed class ComEngine : ICsEngine
    {
        public const string ClassId = "E5F2D9A4-8B13-4C6A-B0E5-93C7F1A2D8B6";
        public const string ProgIdName = "CsInterp.Engine";

        private static readonly object ConsoleLock = new object();
        private readonly ScriptEngine _engine = new ScriptEngine();
        private string _output = "";

        /// <summary>Console text written by the most recent Eval, Run or RunFile.</summary>
        public string Output { get { return _output; } }

        /// <summary>Evaluates a $(...) property expression or a C# expression.</summary>
        public object Eval(string expression)
        {
            return Capture(() => expression.TrimStart().StartsWith("$(", StringComparison.Ordinal)
                ? _engine.Properties.Evaluate(expression)
                : _engine.Execute(expression, "com", null));
        }

        public object Run(string code)
        {
            return Capture(() => _engine.Execute(code, "com", null));
        }

        public object RunFile(string path, [Optional] object args)
        {
            // Accept a single value or a SAFEARRAY. An omitted argument arrives as
            // Type.Missing or null depending on the caller.
            string[] list;
            if (args == null || args == Type.Missing || args is DBNull) list = new string[0];
            else if (args is Array) list = ((Array)args).Cast<object>().Select(x => Text.ToText(x)).ToArray();
            else list = new[] { Text.ToText(args) };
            return Capture(() => _engine.ExecuteFile(path, list));
        }

        public string Expand(string text) { return _engine.Properties.Expand(text); }
        public void SetVariable(string name, object value) { _engine.Variables[name] = value; }

        public object GetVariable(string name)
        {
            object value;
            return _engine.Variables.TryGetValue(name, out value) ? ToCom(value) : null;
        }

        public void SetProperty(string name, string value) { _engine.Properties.Set(name, value); }
        public void AddReference(string assemblyPath) { _engine.References.Add(assemblyPath); }

        /// <summary>Redirects Console so hosts without a console can read the text.</summary>
        private object Capture(Func<object> action)
        {
            lock (ConsoleLock)
            {
                TextWriter previous = Console.Out;
                StringWriter writer = new StringWriter();
                Console.SetOut(writer);
                try { return ToCom(action()); }
                finally
                {
                    Console.SetOut(previous);
                    _output = writer.ToString();
                }
            }
        }

        /// <summary>Adjusts values that script languages cannot consume from a VARIANT.</summary>
        private static object ToCom(object value)
        {
            if (value is long) return (double)(long)value;     // VBScript has no VT_I8
            if (value is ulong) return (double)(ulong)value;
            if (value is char) return value.ToString();
            if (value is ScriptObject || value is ScriptEnum || value is Closure) return value.ToString();
            if (value is Enum || value is Guid || value is TimeSpan || value is Version) return value.ToString();
            Array array = value as Array;
            if (array != null && array.Rank == 1)              // VBScript needs Variant()
                return array.Cast<object>().Select(x => ToCom(x)).ToArray();
            return value;
        }
    }

    /// <summary>
    /// Writes the same registry entries regasm /codebase would, but can do it per
    /// user (no elevation). Both registry views are written so that 32 bit and
    /// 64 bit hosts can create the object.
    /// </summary>
    internal static class ComRegistration
    {
        public static void Register(bool machine)
        {
            Type type = typeof(ComEngine);
            Assembly asm = type.Assembly;
            string clsid = "{" + ComEngine.ClassId + "}";

            foreach (RegistryView view in Views())
            {
                using (RegistryKey root = OpenClasses(machine, view))
                {
                    using (RegistryKey key = root.CreateSubKey(ComEngine.ProgIdName))
                    {
                        key.SetValue(null, type.FullName);
                        using (RegistryKey sub = key.CreateSubKey("CLSID")) sub.SetValue(null, clsid);
                    }
                    using (RegistryKey key = root.CreateSubKey("CLSID\\" + clsid))
                    {
                        key.SetValue(null, type.FullName);
                        using (RegistryKey sub = key.CreateSubKey("ProgId")) sub.SetValue(null, ComEngine.ProgIdName);
                        // Category "managed component".
                        using (key.CreateSubKey("Implemented Categories\\{62C8FE65-4EBB-45e7-B440-6E39B2CDBF29}")) { }

                        using (RegistryKey server = key.CreateSubKey("InprocServer32"))
                        {
                            // mscoree.dll is the native shim that starts the CLR.
                            server.SetValue(null, "mscoree.dll");
                            server.SetValue("ThreadingModel", "Both");
                            WriteManaged(server, type, asm);
                            using (RegistryKey ver = server.CreateSubKey(asm.GetName().Version.ToString()))
                                WriteManaged(ver, type, asm);
                        }
                    }
                }
            }
        }

        public static void Unregister(bool machine)
        {
            foreach (RegistryView view in Views())
            {
                using (RegistryKey root = OpenClasses(machine, view))
                {
                    root.DeleteSubKeyTree(ComEngine.ProgIdName, false);
                    root.DeleteSubKeyTree("CLSID\\{" + ComEngine.ClassId + "}", false);
                }
            }
        }

        private static void WriteManaged(RegistryKey key, Type type, Assembly asm)
        {
            key.SetValue("Class", type.FullName);
            key.SetValue("Assembly", asm.FullName);
            key.SetValue("RuntimeVersion", "v4.0.30319");
            key.SetValue("CodeBase", new Uri(asm.Location).AbsoluteUri);
        }

        private static IEnumerable<RegistryView> Views()
        {
            if (!Environment.Is64BitOperatingSystem) return new[] { RegistryView.Registry32 };
            return new[] { RegistryView.Registry64, RegistryView.Registry32 };
        }

        private static RegistryKey OpenClasses(bool machine, RegistryView view)
        {
            RegistryHive hive = machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser;
            using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                return baseKey.CreateSubKey("Software\\Classes");
        }
    }

    // ========================================================================
    //  Command line
    // ========================================================================

    internal static class Program
    {
        private const string Usage =
@"CsInterp : C# 5 script host for .NET Framework 4.8

  CsInterp script.csx [args...]          run a script or a program with Main
  CsInterp -e ""code""                     evaluate C# code and print the result
  CsInterp -p ""$(...)""                   expand property functions
  CsInterp build.proj [/t:Name] [/p:K=V] run a project file
  CsInterp -i                            interactive REPL
  CsInterp --register   [--machine]      register the COM object
  CsInterp --unregister [--machine]      remove the COM registration

  -r:file.dll   add a reference (place before the script or -e)

Exit codes: 0 ok, 1 runtime error, 2 compile error, or the int a script returns.";

        private static int Main(string[] argv)
        {
            // Tree walking recursion needs a deep stack. STA lets scripts use
            // the clipboard, dialogs and STA COM objects.
            int code = 0;
            Thread worker = new Thread(() => code = Start(argv), 64 * 1024 * 1024);
            if (Environment.OSVersion.Platform == PlatformID.Win32NT) worker.SetApartmentState(ApartmentState.STA);
            worker.Start();
            worker.Join();
            return code;
        }

        private static int Start(string[] argv)
        {
            try
            {
                return Dispatch(argv);
            }
            catch (ScriptCompileException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return 2;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(Describe(ex));
                return 1;
            }
        }

        private static string Describe(Exception ex)
        {
            string where = ex.Data["CsInterp.Where"] as string;
            return (where == null ? "" : where + ": ") + "error: " + ex.GetType().Name + ": " + ex.Message;
        }

        private static int Dispatch(string[] argv)
        {
            ScriptEngine engine = new ScriptEngine();
            engine.MaxDepth = 2000; // safe on the 64 MB thread created by Main
            int i = 0;
            while (i < argv.Length && argv[i].StartsWith("-r:", StringComparison.OrdinalIgnoreCase))
            {
                string r = argv[i++].Substring(3);
                engine.References.Add(File.Exists(r) ? Path.GetFullPath(r) : r);
            }
            if (i >= argv.Length)
            {
                Console.WriteLine(Usage);
                return 0;
            }

            string command = argv[i++];
            string[] rest = argv.Skip(i).ToArray();
            bool machine = rest.Contains("--machine");

            switch (command)
            {
                case "-h":
                case "--help":
                case "/?":
                    Console.WriteLine(Usage);
                    return 0;
                case "--register":
                    ComRegistration.Register(machine);
                    Console.WriteLine("Registered " + ComEngine.ProgIdName + (machine ? " (machine)" : " (current user)"));
                    return 0;
                case "--unregister":
                    ComRegistration.Unregister(machine);
                    Console.WriteLine("Unregistered " + ComEngine.ProgIdName);
                    return 0;
                case "-i":
                    Repl(engine);
                    return 0;
                case "-e":
                    Require(rest, "-e needs code");
                    object value = engine.Execute(rest[0], "cmdline", rest.Skip(1).ToArray());
                    if (value != null) Console.WriteLine(Text.ToText(value));
                    return 0;
                case "-p":
                    Require(rest, "-p needs an expression");
                    Console.WriteLine(engine.Properties.Expand(rest[0]));
                    return 0;
            }

            string extension = Path.GetExtension(command).ToLowerInvariant();
            if (extension == ".proj" || extension == ".xml" || extension == ".targets")
            {
                RunProject(engine, command, rest);
                return 0;
            }

            object result = engine.ExecuteFile(command, rest);
            return result is int ? (int)result : 0;
        }

        private static void Require(string[] rest, string message)
        {
            if (rest.Length == 0) throw new ArgumentException(message);
        }

        private static void RunProject(ScriptEngine engine, string path, string[] options)
        {
            string target = null;
            Dictionary<string, string> globals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string o in options)
            {
                if (o.StartsWith("/t:", StringComparison.OrdinalIgnoreCase)) target = o.Substring(3);
                else if (o.StartsWith("/p:", StringComparison.OrdinalIgnoreCase) && o.IndexOf('=') > 3)
                    globals[o.Substring(3, o.IndexOf('=') - 3)] = o.Substring(o.IndexOf('=') + 1);
                else throw new ArgumentException("Unknown project option: " + o);
            }
            new ProjectRunner(engine).Run(path, target, globals);
        }

        private static void Repl(ScriptEngine engine)
        {
            Console.WriteLine("CsInterp REPL. Blank line submits incomplete input. :q quits.");
            StringBuilder buffer = new StringBuilder();
            while (true)
            {
                Console.Write(buffer.Length == 0 ? "> " : ". ");
                string line = Console.ReadLine();
                if (line == null || (buffer.Length == 0 && line.Trim() == ":q")) return;
                buffer.AppendLine(line);

                string code = buffer.ToString().Trim();
                if (code.Length == 0) { buffer.Length = 0; continue; }
                // Keep reading while braces are open, unless the user sends a blank line.
                if (line.Length > 0 && code.Count(c => c == '{') > code.Count(c => c == '}')) continue;
                buffer.Length = 0;

                try
                {
                    object result = code.StartsWith("$(", StringComparison.Ordinal)
                        ? engine.Properties.Evaluate(code)
                        : engine.Submit(code);
                    if (result != null) Console.WriteLine(Text.ToText(result));
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex is ScriptCompileException ? ex.Message : Describe(ex));
                }
            }
        }
    }
}
