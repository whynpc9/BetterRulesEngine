using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace BetterRulesEngine
{
    /// <summary>
    /// Text with <c>{expression}</c> or <c>{expression:format}</c> placeholders. Colons and braces inside string
    /// literals, calls and conditional expressions belong to the expression, not to the format.
    /// </summary>
    internal sealed class Template
    {
        private static readonly HashSet<string> NullableTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "bool", "boolean", "byte", "sbyte", "char", "short", "ushort", "int", "uint", "long", "ulong", "float",
            "double", "decimal", "single", "int16", "int32", "int64", "uint16", "uint32", "uint64",
            "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan", "Guid",
        };

        // Each part is either literal text or an expression.
        private readonly (string? Literal, LateExpression? Expression, string? Format)[] _parts;

        private Template(string text, (string?, LateExpression?, string?)[] parts)
        {
            Text = text;
            _parts = parts;
        }

        public string Text { get; }

        public IEnumerable<string> Expressions => _parts.Where(p => p.Expression != null).Select(p => p.Expression!.Text);

        /// <param name="scope">The scope the template was obtained from.</param>
        /// <param name="frame">The current values.</param>
        public string Format(ExpressionScope scope, object?[] frame)
        {
            var parts = _parts;
            if (parts.Length == 0) return "";
            if (parts.Length == 1 && parts[0].Literal != null) return parts[0].Literal!;

            var result = new StringBuilder(Text.Length + 16);
            for (var i = 0; i < parts.Length; i++)
            {
                var (literal, expression, format) = parts[i];
                if (expression == null) result.Append(literal);
                else if (format == null) result.Append(expression.Evaluate(scope, frame));
                else result.AppendFormat(format, expression.Evaluate(scope, frame));
            }

            return result.ToString();
        }

        public static Template Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new Template(text, Array.Empty<(string?, LateExpression?, string?)>());
            var parts = new List<(string?, LateExpression?, string?)>();

            var literalStart = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '{') continue;
                var end = FindEnd(text, i, out var colon);
                if (end <= i + 1) continue; // unclosed or empty: plain text

                if (i > literalStart) parts.Add((text.Substring(literalStart, i - literalStart), null, null));
                var expression = text.Substring(i + 1, (colon < 0 ? end : colon) - i - 1);
                var format = colon < 0 ? "" : text.Substring(colon + 1, end - colon - 1);
                parts.Add((null, new LateExpression(expression), string.IsNullOrWhiteSpace(format) ? null : "{0:" + format + "}"));
                literalStart = end + 1;
                i = end;
            }

            if (literalStart < text.Length) parts.Add((text.Substring(literalStart), null, null));
            return new Template(text, parts.ToArray());
        }

        /// <summary>Finds the closing brace on the same line, and the colon that starts the format, if any.</summary>
        private static int FindEnd(string text, int start, out int colon)
        {
            colon = -1;
            int depth = 0, conditionals = 0;
            for (var i = start + 1; i < text.Length; i++)
            {
                var c = text[i];
                if (c == '\n') return -1;
                if (colon >= 0)
                {
                    if (c == '}') return i;
                    continue;
                }

                switch (c)
                {
                    case '"':
                    case '\'':
                        i = SkipString(text, i);
                        if (i < 0) return -1;
                        break;
                    case '(':
                    case '[':
                    case '{':
                        depth++;
                        break;
                    case ')':
                    case ']':
                        depth--;
                        break;
                    case '}':
                        if (depth <= 0) return i;
                        depth--;
                        break;
                    case '?' when depth == 0:
                        var next = i + 1 < text.Length ? text[i + 1] : '\0';
                        if (next == '?') i++;
                        else if (next != '.' && !(next == '(' && IsNullableCast(text, start, i))) conditionals++;
                        break;
                    case ':' when depth == 0:
                        if (conditionals > 0) conditionals--;
                        else colon = i;
                        break;
                }
            }

            return -1;
        }

        private static int SkipString(string text, int start)
        {
            for (var i = start + 1; i < text.Length; i++)
            {
                if (text[i] == '\\') i++;
                else if (text[i] == text[start]) return i;
            }

            return -1;
        }

        /// <summary>Distinguishes <c>int?(x)</c> from <c>flag ?(a) : b</c>.</summary>
        private static bool IsNullableCast(string text, int start, int question)
        {
            var wordStart = question;
            while (wordStart > start + 1 && char.IsLetterOrDigit(text[wordStart - 1])) wordStart--;
            return NullableTypes.Contains(text.Substring(wordStart, question - wordStart));
        }
    }
}
