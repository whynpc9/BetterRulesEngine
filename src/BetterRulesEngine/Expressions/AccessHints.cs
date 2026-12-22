using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;

namespace BetterRulesEngine
{
    /// <summary>
    /// Says what to write instead when <c>.</c> or <c>[ ]</c> is used on a value that does not support it, or when a value
    /// without a known type is used as if it had one. Only used on expressions that are invalid.
    /// </summary>
    internal sealed class AccessHints
    {
        /// <summary>Stands for every character of a text literal, so that what is in it is not taken for code.</summary>
        private const char Masked = '\u0001';

        private static readonly Regex Literal = new Regex(@"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        private static readonly Regex Integer = new Regex(@"^[0-9]+$", RegexOptions.CultureInvariant);
        private static readonly Regex LambdaStart = new Regex(@"(?<![\w@])(?<name>[\w@]+)\s*=>", RegexOptions.CultureInvariant);
        private static readonly Regex NumberAsMember = new Regex(@"\.\s*(?<number>[0-9]+)(?!\w)", RegexOptions.CultureInvariant);

        private static readonly Regex UndefinedOperator =
            new Regex(@"^The binary operator (?<name>\w+) is not defined for the types '(?<left>.+)' and '(?<right>.+)'\.$", RegexOptions.CultureInvariant);
        private static readonly Regex IncompatibleOperator =
            new Regex(@"^Operator '(?<symbol>.+)' incompatible with operand types '(?<left>.+)' and '(?<right>.+)'$", RegexOptions.CultureInvariant);

        // Alternatives of each operator, not part of a longer one.
        private static readonly Dictionary<string, Regex> Operators = new Dictionary<string, Regex>
        {
            ["Equal"] = new Regex(@"(?<![<>!=])==?(?![=>])|\beq\b", RegexOptions.IgnoreCase),
            ["NotEqual"] = new Regex(@"!=|<>|\b(?:ne|neq)\b", RegexOptions.IgnoreCase),
            ["GreaterThan"] = new Regex(@"(?<![<=>-])>(?![=>])|\bgt\b", RegexOptions.IgnoreCase),
            ["GreaterThanOrEqual"] = new Regex(@">=|\b(?:ge|gte)\b", RegexOptions.IgnoreCase),
            ["LessThan"] = new Regex(@"(?<!<)<(?![=<>])|\blt\b", RegexOptions.IgnoreCase),
            ["LessThanOrEqual"] = new Regex(@"<=|\b(?:le|lte)\b", RegexOptions.IgnoreCase),
        };

        private static readonly Dictionary<string, string> Conversions = new Dictionary<string, string>
        {
            ["Boolean"] = "bool", ["Int32"] = "int", ["Int64"] = "long", ["Decimal"] = "decimal", ["Double"] = "double", ["Single"] = "float",
            ["String"] = "string", ["DateTime"] = "DateTime", ["DateTimeOffset"] = "DateTimeOffset", ["TimeSpan"] = "TimeSpan", ["Guid"] = "Guid",
        };

        private readonly string _text;
        private readonly string _code; // the text with its literals masked
        private readonly ExpressionSource _source;
        private readonly Func<string, IEnumerable<ParameterExpression>, Expression> _parse;
        private List<(ParameterExpression Parameter, int Start, int End)>? _lambdas;

        /// <param name="source">The invalid expression.</param>
        /// <param name="parse">Parses a part of it.</param>
        public AccessHints(ExpressionSource source, Func<string, IEnumerable<ParameterExpression>, Expression> parse)
        {
            _source = source;
            _parse = parse;
            _text = source.Text;
            _code = Literal.Replace(_text, m => new string(Masked, m.Length));
        }

        private StringComparison Comparison => _source.Types.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

        /// <summary>For a name after a dot that the value before the dot does not have.</summary>
        public Hint? ForMember(string name, int position, string? suggestion)
        {
            if (!(FindOwnerOfMember(position) is { } owner) || !(GetTypeOf(owner, position) is { } type)) return null;
            var isCall = NextCode(position + name.Length) == '(';
            string Access(string found) => found + (isCall ? "(...)" : "");

            if (IsJson(type)) return suggestion != null ? null : JsonHint(owner, name);

            if (Nullable.GetUnderlyingType(type) is { } underlying)
            {
                return FindMember(underlying, name) is { } member
                    ? new Hint($"`{owner}` may be null. Check `{owner} != null`, then use `{owner}.Value.{Access(member)}`.", position)
                    : null;
            }

            if (isCall && type.GetProperties().FirstOrDefault(p => string.Equals(p.Name, name, Comparison)) is { } property)
            {
                return new Hint($"`{property.Name}` is not a method, so leave out the parentheses: `{owner}.{property.Name}`.", position);
            }

            if (!(ReferenceCollector.GetItemType(type) is { } item)) return null;
            var itemMember = FindMember(item, name);
            if ((itemMember == null || item == typeof(string)) && !isCall && IsSize(name)) return new Hint(null, position, GetSize(type));
            if (itemMember == null && suggestion != null) return null;
            itemMember ??= ParseErrorAnalyzer.FindClosest(name, GetMemberNames(item));
            if (itemMember == null) return null;
            var first = IsList(type) ? $"{owner}[0]" : $"{owner}.First()";
            var variable = GetFreeName();
            return new Hint($"`{owner}` is a list. Use `{first}.{Access(itemMember)}` for its first item, or " +
                $"`{owner}.Any({variable} => {variable}.{Access(itemMember)}{(isCall ? "" : " == ...")})` to look for one that matches.", position);
        }

        /// <summary>For an index that the value before it does not accept.</summary>
        /// <param name="bracket">The position of <c>[</c>.</param>
        public Hint? ForIndex(int bracket)
        {
            if (bracket >= _code.Length || _code[bracket] != '[') return null;
            var end = FindClosing(bracket);
            if (end < 0 || !(FindOwner(bracket) is { } owner) || !(GetTypeOf(owner, bracket) is { } type)) return null;
            var index = _text.Substring(bracket + 1, end - bracket - 1).Trim();
            var literal = GetLiteral(index);
            var hasSeveral = HasComma(bracket + 1, end);
            return new Hint(GetText(), bracket);

            string GetText()
            {
                if (IsJson(type)) return JsonHint(owner, literal ?? "...").Text!;

                if (GetKeyType(type) is { } key)
                {
                    if (key == typeof(string)) return $"The keys of `{owner}` are text{(Integer.IsMatch(index) ? $": `{owner}[\"{index}\"]`" : "")}.";
                    return literal != null && Integer.IsMatch(literal) && key.IsPrimitive
                        ? $"The keys of `{owner}` are numbers, so leave out the quotes: `{owner}[{literal}]`."
                        : $"The keys of `{owner}` are of type {ExpressionPrinter.TypeName(key)}.";
                }

                if (IsList(type))
                {
                    if (hasSeveral) return $"`{owner}` takes a single index, as in `{owner}[0]`.";
                    if (literal != null && Integer.IsMatch(literal)) return $"The index is a number, so leave out the quotes: `{owner}[{literal}]`.";
                    var variable = GetFreeName();
                    return $"The index must be a whole number, as in `{owner}[0]`." +
                        (literal == null || type == typeof(string) ? "" : $" To find an item by its content, use `{owner}.First({variable} => ...)`.");
                }

                if (literal != null && (FindMember(type, literal) ?? ParseErrorAnalyzer.FindClosest(literal, GetMemberNames(type))) is { } member)
                {
                    return $"Use `{owner}.{member}`.";
                }

                if (ReferenceCollector.GetItemType(type) != null)
                {
                    return $"The items of `{owner}` have no index. Use `{owner}.{(Integer.IsMatch(index) && index.Trim('0') != "" ? $"Skip({index})." : "")}First()`.";
                }

                return $"`[ ]` is for lists and dictionaries, and `{owner}` is of type {ExpressionPrinter.TypeName(type)}.";
            }
        }

        /// <summary>For an unknown name that is all there is between <c>[</c> and <c>]</c>, and may be a key without quotes.</summary>
        public Hint? ForKey(string name, int position)
        {
            var bracket = PreviousCode(position);
            if (bracket < 0 || _code[bracket] != '[' || NextCode(position + name.Length) != ']') return null;
            if (!(FindOwner(bracket) is { } owner) || !(GetTypeOf(owner, bracket) is { } type)) return null;
            if (GetKeyType(type) == typeof(string)) return new Hint($"A key that is text needs quotes: `{owner}[\"{name}\"]`.", position);
            return !IsList(type) && FindMember(type, name) is { } member ? new Hint($"Use `{owner}.{member}`.", bracket) : null;
        }

        /// <summary>For an operator, or a condition, that got a value that is only known to be an object.</summary>
        public Hint? ForUntypedValue(string message, int? position)
        {
            if (message == "Expression of type 'Boolean' expected")
            {
                return GetTypeOf(_text, 0) == typeof(object) ? UntypedHint(_text.Trim(), "Boolean", 0) : null;
            }

            var match = IncompatibleOperator.Match(message);
            if (match.Success && position is int at) return Check(at, match.Groups["symbol"].Length);

            match = UndefinedOperator.Match(message);
            if (!match.Success || !Operators.TryGetValue(match.Groups["name"].Value, out var symbols)) return null;
            return symbols.Matches(_code).Cast<Match>().Select(m => Check(m.Index, m.Length)).FirstOrDefault(h => h != null);

            Hint? Check(int start, int length)
            {
                // The message does not say which operator it is about, so both sides must have the types it names.
                string left = ShortName(match.Groups["left"].Value), right = ShortName(match.Groups["right"].Value);
                if (left != nameof(Object) && right != nameof(Object)) return null;
                var leftStart = FindStart(start);
                var rightStart = SkipSpace(start + length);
                var rightEnd = FindEnd(rightStart);
                if (leftStart < 0 || rightEnd < 0) return null;
                var leftText = _text.Substring(leftStart, start - leftStart).Trim();
                var rightText = _text.Substring(rightStart, rightEnd - rightStart).Trim();
                if (left == nameof(Object))
                {
                    if (GetTypeOf(leftText, start) != typeof(object) || !position.HasValue && TypeNameOf(rightText, start) != right) return null;
                    return UntypedHint(leftText, right, leftStart);
                }

                if (GetTypeOf(rightText, start) != typeof(object) || !position.HasValue && TypeNameOf(leftText, start) != left) return null;
                return UntypedHint(rightText, left, rightStart);
            }

            string? TypeNameOf(string text, int at) => GetTypeOf(text, at) is { } type ? ShortName(ExpressionPrinter.TypeName(type)) : null;
        }

        /// <summary>For text that does not even have the form of an expression.</summary>
        public Hint? ForSyntax(string message, int? position)
        {
            if (message == "Character literal must contain exactly one character" && position is int start)
            {
                var literal = Literal.Match(_text, Math.Min(start, _text.Length));
                if (literal.Success && literal.Index == start) return new Hint($"Text needs double quotes: `\"{literal.Value.Trim('\'')}\"`.", start);
            }

            var open = FindUnclosedBracket();
            if (open >= 0) return new Hint("This `[` has no matching `]`.", open);

            foreach (Match match in NumberAsMember.Matches(_code))
            {
                if (!(FindOwner(match.Index) is { } owner) || char.IsDigit(owner[0])) continue;
                var number = match.Groups["number"].Value;
                var type = GetTypeOf(owner, match.Index);
                var index = type != null && GetKeyType(type) == typeof(string) ? $"[\"{number}\"]" : $"[{number}]";
                return new Hint($"Use `{owner}{index}`.", match.Groups["number"].Index);
            }

            return Find(@"\.\s*\.", "There is a `.` too many.") ??
                Find(@"\.(?=\s*\[)", "There must be no `.` before `[`.") ??
                Find(@"\?(?=\s*\[)", "`?[` is not supported. Put `np(...)` around the whole path instead.") ??
                Find(@"(?<!\bnew\s*)\[\s*\]", "The index is missing between `[` and `]`.") ??
                Find(@"(?<=\])(?!(?:and|or|eq|neq?|gte?|ge|lte?|le|in|mod|as)\b)[A-Za-z_]", "There must be a `.` between `]` and a name.") ??
                Find(@"(?<=[\w\)\]]\s*)\.(?=\s*(?:$|[^\w\s\[.]))", "There must be a name after this `.`.");

            Hint? Find(string pattern, string text)
            {
                var match = Regex.Match(_code, pattern, RegexOptions.CultureInvariant);
                return match.Success ? new Hint(text, match.Index) : null;
            }
        }

        private static Hint JsonHint(string owner, string name) =>
            new Hint($"`{owner}` is a JsonElement, whose fields are not members. Use `{owner}.GetProperty(\"{name}\")` and then `GetString()`, " +
                "`GetDecimal()` or the like, or convert the input with an IInputAdapter.", null);

        private static Hint UntypedHint(string value, string neededType, int position) =>
            new Hint($"The type of `{value}` is not known in advance. Convert it first" +
                (Conversions.TryGetValue(neededType, out var conversion) ? $": `{conversion}({value})`." : "."), position);

        private static string ShortName(string type) => type.Substring(type.LastIndexOf('.') + 1).TrimEnd('?');

        /// <summary>A name for a lambda parameter that is not taken.</summary>
        private string GetFreeName() => new[] { "x", "i", "item" }.FirstOrDefault(n =>
            !_source.Parameters.Any(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase)) && !Regex.IsMatch(_code, $@"\b{n}\b", RegexOptions.IgnoreCase)) ?? "item1";

        // Types

        /// <summary>The type of a part of the text at a position, or null if it cannot be parsed on its own.</summary>
        private Type? GetTypeOf(string part, int position)
        {
            _lambdas ??= FindLambdas();
            return Parse(part, position, _lambdas);
        }

        private Type? Parse(string part, int position, IEnumerable<(ParameterExpression Parameter, int Start, int End)> lambdas)
        {
            // An inner lambda hides an outer one that uses the same name.
            var parameters = lambdas.Where(l => l.Start < position && position < l.End).GroupBy(l => l.Parameter.Name).Select(g => g.Last().Parameter);
            try
            {
                return _parse(part, _source.Parameters.Concat(parameters)).Type;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>The lambda parameters, typed by the items of the list each lambda is used on, and where they are visible.</summary>
        private List<(ParameterExpression, int, int)> FindLambdas()
        {
            var found = new List<(ParameterExpression, int, int)>();
            foreach (Match lambda in LambdaStart.Matches(_code)) // outer ones first, which inner ones may use
            {
                var open = PreviousCode(lambda.Index);
                if (open < 0 || _code[open] != '(') continue;
                var close = FindClosing(open);
                var method = open;
                while (method > 0 && IsWord(_code[method - 1])) method--;
                if (!(FindOwnerOfMember(method) is { } list) || !(Parse(list, method, found) is { } type)) continue;
                var item = ReferenceCollector.GetItemType(type);
                if (item != null) found.Add((Expression.Parameter(item, lambda.Groups["name"].Value), open, close < 0 ? int.MaxValue : close));
            }

            return found;
        }

        private static bool IsJson(Type type) => type.FullName == "System.Text.Json.JsonElement";

        private static bool IsSize(string name) => new[] { "Length", "Count", "Size" }.Contains(name, StringComparer.OrdinalIgnoreCase);

        private static string GetSize(Type type) => type.IsArray ? "Length" : type.GetProperty("Count") != null ? "Count" : "Count()";

        private static IEnumerable<Type> GetGenericInterfaces(Type type) =>
            type.GetInterfaces().Append(type).Where(i => i.IsInterface && i.IsGenericType);

        private static bool IsList(Type type) => type.IsArray || type == typeof(string) || GetGenericInterfaces(type).Any(i =>
            i.GetGenericTypeDefinition() == typeof(IList<>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyList<>));

        private static Type? GetKeyType(Type type) => GetGenericInterfaces(type).FirstOrDefault(i =>
            i.GetGenericTypeDefinition() == typeof(IDictionary<,>) || i.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))?.GetGenericArguments()[0];

        private string? FindMember(Type type, string name) => GetMemberNames(type).FirstOrDefault(m => string.Equals(m, name, Comparison));

        private static IEnumerable<string> GetMemberNames(Type type) => type.GetProperties().Where(p => p.GetIndexParameters().Length == 0).Cast<MemberInfo>()
            .Concat(type.GetFields()).Concat(type.GetMethods().Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))).Select(m => m.Name);

        // Text

        private static string? GetLiteral(string text)
        {
            var match = Literal.Match(text);
            return match.Success && match.Length == text.Length ? text.Substring(1, text.Length - 2) : null;
        }

        private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@' || c == Masked;

        private int PreviousCode(int position)
        {
            do position--; while (position >= 0 && char.IsWhiteSpace(_code[position]));
            return position;
        }

        private int SkipSpace(int position)
        {
            while (position < _code.Length && char.IsWhiteSpace(_code[position])) position++;
            return position;
        }

        private char NextCode(int position)
        {
            position = SkipSpace(position);
            return position < _code.Length ? _code[position] : '\0';
        }

        /// <summary>The value before the dot before a position, or null if there is no dot.</summary>
        private string? FindOwnerOfMember(int position)
        {
            var dot = PreviousCode(Math.Min(position, _code.Length));
            return dot >= 0 && _code[dot] == '.' ? FindOwner(dot) : null;
        }

        /// <summary>The value that ends before a position, such as <c>order.Lines</c>.</summary>
        private string? FindOwner(int end)
        {
            var start = FindStart(end);
            if (start < 0) return null;
            var owner = _text.Substring(start, end - start).Trim();
            // The columns of a decision table are put in parentheses.
            var inner = owner[0] == '(' ? owner.Substring(1, owner.Length - 2).Trim() : "";
            return Regex.IsMatch(inner, @"^[\w.@]+$") ? inner : owner;
        }

        /// <summary>Goes back over names, dots, calls and indexes. Returns -1 if there are none.</summary>
        private int FindStart(int end)
        {
            var start = -1;
            for (var i = PreviousCode(end); i >= 0; i = PreviousCode(start))
            {
                if (_code[i] == ')' || _code[i] == ']')
                {
                    start = FindOpening(i);
                    if (start < 0) return -1;
                    var before = start > 0 ? _code[start - 1] : ' ';
                    if (IsWord(before) || before == ')' || before == ']') continue; // what is called or indexed
                    return _code[start] == '(' ? start : -1;
                }

                if (!IsWord(_code[i])) return -1;
                start = i;
                while (start > 0 && IsWord(_code[start - 1])) start--;
                var dot = PreviousCode(start);
                if (dot < 0 || _code[dot] != '.') return start;
                start = dot;
            }

            return -1;
        }

        /// <summary>Goes forward over the same, and a minus sign before it.</summary>
        private int FindEnd(int start)
        {
            var i = start < _code.Length && _code[start] == '-' ? start + 1 : start;
            var end = -1;
            while (i < _code.Length)
            {
                if (_code[i] == '(' || _code[i] == '[' && end >= 0)
                {
                    end = FindClosing(i) + 1;
                    if (end == 0) return -1;
                }
                else if (IsWord(_code[i]) && (end < 0 || _code[end] == '.'))
                {
                    while (i < _code.Length && IsWord(_code[i])) i++;
                    end = i;
                }
                else
                {
                    break;
                }

                i = end;
                if (i < _code.Length && _code[i] == '.') i++;
            }

            return end;
        }

        private int FindClosing(int open)
        {
            var depth = 0;
            for (var i = open; i < _code.Length; i++)
            {
                if (_code[i] == '(' || _code[i] == '[') depth++;
                else if ((_code[i] == ')' || _code[i] == ']') && --depth == 0) return i;
            }

            return -1;
        }

        private int FindOpening(int close)
        {
            var depth = 0;
            for (var i = close; i >= 0; i--)
            {
                if (_code[i] == ')' || _code[i] == ']') depth++;
                else if ((_code[i] == '(' || _code[i] == '[') && --depth == 0) return i;
            }

            return -1;
        }

        private int FindUnclosedBracket()
        {
            var open = new Stack<int>();
            for (var i = 0; i < _code.Length; i++)
            {
                if (_code[i] == '[') open.Push(i);
                else if (_code[i] == ']' && open.Count > 0) open.Pop();
            }

            return open.Count == 0 ? -1 : open.Peek();
        }

        /// <summary>Whether there is a comma between two positions, other than in a call or index.</summary>
        private bool HasComma(int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                if (_code[i] == ',') return true;
                if (_code[i] == '(' || _code[i] == '[') i = FindClosing(i);
            }

            return false;
        }
    }

    /// <summary>How to correct an expression: an explanation, or just the right name.</summary>
    internal sealed class Hint
    {
        public Hint(string? text, int? position, string? suggestion = null)
        {
            Text = text;
            Position = position;
            Suggestion = suggestion;
        }

        public string? Text { get; }
        public int? Position { get; }
        public string? Suggestion { get; }
    }
}
