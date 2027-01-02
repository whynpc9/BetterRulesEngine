using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;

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

        private static readonly MethodInfo FormatStructMethod = GetHelper(nameof(FormatStruct));
        private static readonly MethodInfo FormatStructNoFormatMethod = GetHelper(nameof(FormatStructNoFormat));
        private static readonly MethodInfo FormatNullableMethod = GetHelper(nameof(FormatNullable));
        private static readonly MethodInfo FormatNullableNoFormatMethod = GetHelper(nameof(FormatNullableNoFormat));
        private static readonly MethodInfo FormatObjectMethod = GetHelper(nameof(FormatObject));
        private static readonly MethodInfo FormatObjectNoFormatMethod = GetHelper(nameof(FormatObjectNoFormat));

        // Each part is either literal text or an expression.
        private readonly Part[] _parts;

        private Template(string text, Part[] parts)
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
            switch (parts.Length)
            {
                case 0:
                    return "";
                case 1:
                    return parts[0].Expression == null
                        ? parts[0].Literal!
                        : parts[0].EvaluateString(scope, frame);
                case 2:
                    return string.Concat(
                        parts[0].EvaluateString(scope, frame),
                        parts[1].EvaluateString(scope, frame));
                case 3:
                    return string.Concat(
                        parts[0].EvaluateString(scope, frame),
                        parts[1].EvaluateString(scope, frame),
                        parts[2].EvaluateString(scope, frame));
                case 4:
                    return string.Concat(
                        parts[0].EvaluateString(scope, frame),
                        parts[1].EvaluateString(scope, frame),
                        parts[2].EvaluateString(scope, frame),
                        parts[3].EvaluateString(scope, frame));
                default:
                    var values = new string[parts.Length];
                    for (var i = 0; i < parts.Length; i++) values[i] = parts[i].EvaluateString(scope, frame);
                    return string.Concat(values);
            }
        }

        public static Template Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new Template(text, Array.Empty<Part>());
            var parts = new List<Part>();

            var literalStart = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '{') continue;
                var end = FindEnd(text, i, out var colon);
                if (end <= i + 1) continue; // unclosed or empty: plain text

                if (i > literalStart) parts.Add(new Part(text.Substring(literalStart, i - literalStart), null, null, null));
                var expression = text.Substring(i + 1, (colon < 0 ? end : colon) - i - 1);
                var format = colon < 0 ? "" : text.Substring(colon + 1, end - colon - 1);
                var hasFormat = !string.IsNullOrWhiteSpace(format);
                var isComposite = hasFormat && (format.IndexOf('{') >= 0 || format.IndexOf('}') >= 0);
                parts.Add(new Part(
                    null,
                    new LateExpression(expression),
                    hasFormat && !isComposite ? format : null,
                    isComposite ? "{0:" + format + "}" : null));
                literalStart = end + 1;
                i = end;
            }

            if (literalStart < text.Length) parts.Add(new Part(text.Substring(literalStart), null, null, null));
            return new Template(text, parts.ToArray());
        }

        private static MethodInfo GetHelper(string name) =>
            typeof(Template).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

        private static string FormatStruct<T>(T value, string format) where T : struct, IFormattable
        {
            try
            {
                return value.ToString(format, CultureInfo.CurrentCulture) ?? "";
            }
            catch (FormatException ex)
            {
                throw new TemplateFormatException(ex);
            }
        }

        private static string FormatStructNoFormat<T>(T value) where T : struct =>
            value.ToString() ?? "";

        private static string FormatNullable<T>(T? value, string format) where T : struct, IFormattable
        {
            if (!value.HasValue) return "";
            try
            {
                return value.GetValueOrDefault().ToString(format, CultureInfo.CurrentCulture) ?? "";
            }
            catch (FormatException ex)
            {
                throw new TemplateFormatException(ex);
            }
        }

        private static string FormatNullableNoFormat<T>(T? value) where T : struct =>
            value.HasValue ? value.GetValueOrDefault().ToString() ?? "" : "";

        private static string FormatObject(object? value, string format)
        {
            if (value == null) return "";
            if (!(value is IFormattable formattable)) return value.ToString() ?? "";
            try
            {
                return formattable.ToString(format, CultureInfo.CurrentCulture) ?? "";
            }
            catch (FormatException ex)
            {
                throw new TemplateFormatException(ex);
            }
        }

        private static string FormatObjectNoFormat(object? value) =>
            value?.ToString() ?? "";

        private sealed class TemplateFormatException : Exception
        {
            public TemplateFormatException(FormatException inner) : base(null, inner) { }
        }

        private static string FormatSingleValue(object? value, string? rawFormat, string? compositeFormat)
        {
            if (compositeFormat != null) return string.Format(CultureInfo.CurrentCulture, compositeFormat, value);
            if (value == null) return "";
            if (rawFormat != null && value is IFormattable formattable) return formattable.ToString(rawFormat, CultureInfo.CurrentCulture) ?? "";
            return value.ToString() ?? "";
        }

        private static Expression BuildFormatExpression(Expression body, string? rawFormat)
        {
            var type = body.Type;
            if (type == typeof(string)) return Expression.Coalesce(body, Expression.Constant(""));

            if (rawFormat != null)
            {
                if (Nullable.GetUnderlyingType(type) is { } underlying)
                {
                    return typeof(IFormattable).IsAssignableFrom(underlying)
                        ? Expression.Call(FormatNullableMethod.MakeGenericMethod(underlying), body, Expression.Constant(rawFormat))
                        : Expression.Call(FormatNullableNoFormatMethod.MakeGenericMethod(underlying), body);
                }

                if (type.IsValueType)
                {
                    return typeof(IFormattable).IsAssignableFrom(type)
                        ? Expression.Call(FormatStructMethod.MakeGenericMethod(type), body, Expression.Constant(rawFormat))
                        : Expression.Call(FormatStructNoFormatMethod.MakeGenericMethod(type), body);
                }

                return Expression.Call(FormatObjectMethod, Expression.Convert(body, typeof(object)), Expression.Constant(rawFormat));
            }

            if (Nullable.GetUnderlyingType(type) is { } nullableUnderlying)
            {
                return Expression.Call(FormatNullableNoFormatMethod.MakeGenericMethod(nullableUnderlying), body);
            }

            if (type.IsValueType)
            {
                return Expression.Call(FormatStructNoFormatMethod.MakeGenericMethod(type), body);
            }

            return Expression.Call(FormatObjectNoFormatMethod, Expression.Convert(body, typeof(object)));
        }

        private sealed class CompiledPart
        {
            public CompiledPart(ExpressionScope scope, Func<object?[], string> formatter)
            {
                Scope = scope;
                Formatter = formatter;
            }

            public ExpressionScope Scope { get; }
            public Func<object?[], string> Formatter { get; }
        }

        private sealed class Part
        {
            private volatile CompiledPart? _compiled;
            private volatile bool _compileFailed;

            public Part(string? literal, LateExpression? expression, string? rawFormat, string? compositeFormat)
            {
                Literal = literal;
                Expression = expression;
                RawFormat = rawFormat;
                CompositeFormat = compositeFormat;
            }

            public string? Literal { get; }
            public LateExpression? Expression { get; }
            public string? RawFormat { get; }
            public string? CompositeFormat { get; }

            public string EvaluateString(ExpressionScope scope, object?[] frame)
            {
                if (Expression == null) return Literal!;

                if (CompositeFormat == null && !scope.HasUntypedSlots && scope.UsesDefaultCompiler && !_compileFailed)
                {
                    var cached = _compiled;
                    var formatter = cached != null && ReferenceEquals(cached.Scope, scope)
                        ? cached.Formatter
                        : CompileForScope(scope);
                    if (formatter != null)
                    {
                        try
                        {
                            return formatter(frame);
                        }
                        catch (TemplateFormatException ex)
                        {
                            ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
                            throw;
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            throw RuleException.ForExpression(Expression.Text, ex, scope.ExplainLate<object?>(Expression.Text, frame, ex));
                        }
                    }
                }

                return FormatSingleValue(Expression.Evaluate(scope, frame), RawFormat, CompositeFormat);
            }

            private Func<object?[], string>? CompileForScope(ExpressionScope scope)
            {
                try
                {
                    var body = scope.Parse(Expression!.Text, null);
                    if (body.Type == typeof(void))
                    {
                        _compileFailed = true;
                        return null;
                    }

                    var formatted = BuildFormatExpression(body, RawFormat);
                    var formatter = scope.CompileExpression<string>(formatted);
                    _compiled = new CompiledPart(scope, formatter);
                    return formatter;
                }
                catch (RuleExpressionException)
                {
                    _compileFailed = true;
                    return null;
                }
            }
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
