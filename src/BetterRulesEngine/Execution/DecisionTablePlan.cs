using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Dynamic.Core;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>Bit manipulation helpers compatible with both netstandard2.0 and netstandard2.1.</summary>
    internal static class BitOps
    {
        private static readonly byte[] DeBruijn64 =
        {
             0,  1,  2, 53,  3,  7, 54, 27,  4, 38, 41,  8, 34, 55, 48, 28,
            62,  5, 39, 46, 44, 42, 22,  9, 24, 35, 59, 56, 49, 18, 29, 11,
            63, 52,  6, 26, 37, 40, 33, 47, 61, 45, 43, 21, 23, 58, 17, 10,
            51, 25, 36, 32, 60, 20, 57, 16, 50, 31, 19, 15, 30, 14, 13, 12,
        };

        /// <summary>Index (0..63) of the lowest set bit of a non-zero <paramref name="value"/>.</summary>
        public static int TrailingZeroCount(ulong value) =>
            DeBruijn64[((value & (0UL - value)) * 0x022FDD63CC95386DUL) >> 58];
    }

    /// <summary>Structured boolean tree of constant comparisons against a single column value.</summary>
    internal abstract class CellExpr
    {
        public sealed class Const : CellExpr
        {
            public static readonly Const True = new Const(true);
            public static readonly Const False = new Const(false);
            public readonly bool Value;
            private Const(bool value) => Value = value;
        }

        public sealed class Compare : CellExpr
        {
            public readonly ExpressionType Op;
            public readonly object? Value;

            public Compare(ExpressionType op, object? value)
            {
                Op = op;
                Value = value;
            }
        }

        public sealed class Not : CellExpr
        {
            public readonly CellExpr Inner;
            public Not(CellExpr inner) => Inner = inner;
        }

        public sealed class And : CellExpr
        {
            public readonly CellExpr Left;
            public readonly CellExpr Right;

            public And(CellExpr left, CellExpr right)
            {
                Left = left;
                Right = right;
            }
        }

        public sealed class Or : CellExpr
        {
            public readonly CellExpr Left;
            public readonly CellExpr Right;

            public Or(CellExpr left, CellExpr right)
            {
                Left = left;
                Right = right;
            }
        }

        public void CollectValues(List<object> target)
        {
            switch (this)
            {
                case Compare cmp:
                    if (cmp.Value != null) target.Add(cmp.Value);
                    break;
                case Not n:
                    n.Inner.CollectValues(target);
                    break;
                case And a:
                    a.Left.CollectValues(target);
                    a.Right.CollectValues(target);
                    break;
                case Or o:
                    o.Left.CollectValues(target);
                    o.Right.CollectValues(target);
                    break;
            }
        }
    }

    /// <summary>Half-open sorted disjoint index range set produced by evaluating a <see cref="CellExpr"/>.</summary>
    internal readonly struct IndexRangeSet
    {
        public readonly List<(int Start, int End)> Ranges;
        public readonly bool MatchesNull;
        public readonly bool MatchesNaN;

        public IndexRangeSet(List<(int Start, int End)> ranges, bool matchesNull, bool matchesNaN)
        {
            Ranges = ranges;
            MatchesNull = matchesNull;
            MatchesNaN = matchesNaN;
        }

        public static IndexRangeSet EvaluateSorted<T>(CellExpr expr, T[] sorted, bool elementaryBuckets) where T : IComparable<T>
        {
            var len = elementaryBuckets ? sorted.Length * 2 + 1 : sorted.Length;
            switch (expr)
            {
                case CellExpr.Const c:
                    return c.Value
                        ? new IndexRangeSet(len > 0 ? new List<(int, int)>(1) { (0, len) } : new List<(int, int)>(0), true, true)
                        : new IndexRangeSet(new List<(int, int)>(0), false, false);
                case CellExpr.Compare cmp:
                    return EvaluateCompare(cmp, sorted, elementaryBuckets, len);
                case CellExpr.Not n:
                    return Complement(EvaluateSorted(n.Inner, sorted, elementaryBuckets), len);
                case CellExpr.And a:
                    return Intersect(EvaluateSorted(a.Left, sorted, elementaryBuckets), EvaluateSorted(a.Right, sorted, elementaryBuckets));
                case CellExpr.Or o:
                    return Union(EvaluateSorted(o.Left, sorted, elementaryBuckets), EvaluateSorted(o.Right, sorted, elementaryBuckets));
                default:
                    throw new InvalidOperationException();
            }
        }

        private static IndexRangeSet EvaluateCompare<T>(CellExpr.Compare cmp, T[] sorted, bool elementaryBuckets, int len) where T : IComparable<T>
        {
            if (cmp.Value == null)
            {
                switch (cmp.Op)
                {
                    case ExpressionType.Equal:
                        return new IndexRangeSet(new List<(int, int)>(0), true, false);
                    case ExpressionType.NotEqual:
                        return new IndexRangeSet(len > 0 ? new List<(int, int)>(1) { (0, len) } : new List<(int, int)>(0), false, true);
                    default:
                        return new IndexRangeSet(new List<(int, int)>(0), false, false);
                }
            }

            var target = (T)cmp.Value;
            var idx = Array.BinarySearch(sorted, target);
            var list = new List<(int, int)>(2);
            if (elementaryBuckets)
            {
                if (idx >= 0)
                {
                    var p = 2 * idx + 1;
                    switch (cmp.Op)
                    {
                        case ExpressionType.Equal:
                            list.Add((p, p + 1));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.NotEqual:
                            if (p > 0) list.Add((0, p));
                            if (p + 1 < len) list.Add((p + 1, len));
                            return new IndexRangeSet(list, true, true);
                        case ExpressionType.LessThan:
                            if (p > 0) list.Add((0, p));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.LessThanOrEqual:
                            list.Add((0, p + 1));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.GreaterThan:
                            if (p + 1 < len) list.Add((p + 1, len));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.GreaterThanOrEqual:
                            list.Add((p, len));
                            return new IndexRangeSet(list, false, false);
                    }
                }
                else
                {
                    var split = 2 * (~idx);
                    switch (cmp.Op)
                    {
                        case ExpressionType.Equal:
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.NotEqual:
                            if (len > 0) list.Add((0, len));
                            return new IndexRangeSet(list, true, true);
                        case ExpressionType.LessThan:
                        case ExpressionType.LessThanOrEqual:
                            if (split > 0) list.Add((0, split));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.GreaterThan:
                        case ExpressionType.GreaterThanOrEqual:
                            if (split < len) list.Add((split, len));
                            return new IndexRangeSet(list, false, false);
                    }
                }
            }
            else
            {
                if (idx >= 0)
                {
                    switch (cmp.Op)
                    {
                        case ExpressionType.Equal:
                            list.Add((idx, idx + 1));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.NotEqual:
                            if (idx > 0) list.Add((0, idx));
                            if (idx + 1 < len) list.Add((idx + 1, len));
                            return new IndexRangeSet(list, true, true);
                        case ExpressionType.LessThan:
                            if (idx > 0) list.Add((0, idx));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.LessThanOrEqual:
                            list.Add((0, idx + 1));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.GreaterThan:
                            if (idx + 1 < len) list.Add((idx + 1, len));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.GreaterThanOrEqual:
                            list.Add((idx, len));
                            return new IndexRangeSet(list, false, false);
                    }
                }
                else
                {
                    var ins = ~idx;
                    switch (cmp.Op)
                    {
                        case ExpressionType.Equal:
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.NotEqual:
                            if (len > 0) list.Add((0, len));
                            return new IndexRangeSet(list, true, true);
                        case ExpressionType.LessThan:
                        case ExpressionType.LessThanOrEqual:
                            if (ins > 0) list.Add((0, ins));
                            return new IndexRangeSet(list, false, false);
                        case ExpressionType.GreaterThan:
                        case ExpressionType.GreaterThanOrEqual:
                            if (ins < len) list.Add((ins, len));
                            return new IndexRangeSet(list, false, false);
                    }
                }
            }

            return new IndexRangeSet(list, false, false);
        }

        public static IndexRangeSet Complement(IndexRangeSet set, int len)
        {
            var result = new List<(int, int)>(set.Ranges.Count + 1);
            var pos = 0;
            for (var i = 0; i < set.Ranges.Count; i++)
            {
                var (start, end) = set.Ranges[i];
                if (start > pos) result.Add((pos, start));
                pos = end;
            }

            if (pos < len) result.Add((pos, len));
            return new IndexRangeSet(result, !set.MatchesNull, !set.MatchesNaN);
        }

        public static IndexRangeSet Intersect(IndexRangeSet a, IndexRangeSet b)
        {
            var result = new List<(int, int)>(Math.Min(a.Ranges.Count, b.Ranges.Count));
            var i = 0;
            var j = 0;
            while (i < a.Ranges.Count && j < b.Ranges.Count)
            {
                var (a0, a1) = a.Ranges[i];
                var (b0, b1) = b.Ranges[j];
                var start = a0 > b0 ? a0 : b0;
                var end = a1 < b1 ? a1 : b1;
                if (start < end) result.Add((start, end));
                if (a1 < b1) i++;
                else j++;
            }

            return new IndexRangeSet(result, a.MatchesNull && b.MatchesNull, a.MatchesNaN && b.MatchesNaN);
        }

        public static IndexRangeSet Union(IndexRangeSet a, IndexRangeSet b)
        {
            var result = new List<(int Start, int End)>(a.Ranges.Count + b.Ranges.Count);
            var i = 0;
            var j = 0;
            while (i < a.Ranges.Count || j < b.Ranges.Count)
            {
                (int Start, int End) next;
                if (j >= b.Ranges.Count || (i < a.Ranges.Count && a.Ranges[i].Start <= b.Ranges[j].Start))
                {
                    next = a.Ranges[i++];
                }
                else
                {
                    next = b.Ranges[j++];
                }

                if (result.Count > 0 && next.Start <= result[result.Count - 1].End)
                {
                    var prev = result[result.Count - 1];
                    if (next.End > prev.End) result[result.Count - 1] = (prev.Start, next.End);
                }
                else
                {
                    result.Add(next);
                }
            }

            return new IndexRangeSet(result, a.MatchesNull || b.MatchesNull, a.MatchesNaN || b.MatchesNaN);
        }
    }

    /// <summary>
    /// Fast, strictly unambiguous literal parser for common decision-table cells (e.g. <c>[0..1)</c>, <c>&gt; 5</c>,
    /// <c>"DE", "FR"</c>, <c>null</c>) and literal outputs, plus AST extraction from parsed <see cref="Expression"/> trees.
    /// Anything complex or ambiguous returns false so callers fall back to full Dynamic LINQ parsing.
    /// </summary>
    internal static class CellLiteralParser
    {
        public static bool TryParseCell(string cell, Type columnType, out CellExpr? expr)
        {
            expr = null;
            if (DecisionTableRules.IsEmpty(cell))
            {
                expr = CellExpr.Const.True;
                return true;
            }

            cell = cell.Trim();
            if (DecisionTableRules.HasStandalonePlaceholder(cell)) return false;

            var underlying = Nullable.GetUnderlyingType(columnType) ?? columnType;
            var isNullable = !columnType.IsValueType || underlying != columnType;

            if (cell.IndexOf(',') < 0)
            {
                return TryParseSingle(cell, underlying, isNullable, out expr);
            }

            var items = DecisionTableRules.Split(cell, ",");
            if (items.Count == 1) return TryParseSingle(items[0], underlying, isNullable, out expr);

            CellExpr? combined = null;
            for (var i = 0; i < items.Count; i++)
            {
                if (DecisionTableRules.IsEmpty(items[i])) return false;
                if (!TryParseSingle(items[i], underlying, isNullable, out var part)) return false;
                combined = combined == null ? part : new CellExpr.Or(combined, part!);
            }

            expr = combined;
            return expr != null;
        }

        private static bool TryParseSingle(string cell, Type underlying, bool isNullable, out CellExpr? expr)
        {
            expr = null;
            if (DecisionTableRules.MatchComparisonPrefix(cell, out var op, out var opLen))
            {
                var rhs = cell.Substring(opLen).Trim();
                var opType = MapOp(op);
                if (underlying == typeof(string) || underlying == typeof(bool))
                {
                    if (opType != ExpressionType.Equal && opType != ExpressionType.NotEqual) return false;
                }

                if (!TryParseLiteral(rhs, underlying, isNullable, out var val)) return false;
                if (val == null && opType != ExpressionType.Equal && opType != ExpressionType.NotEqual) return false;
                expr = new CellExpr.Compare(opType, val);
                return true;
            }

            if (cell.Length >= 4 && (cell[0] == '[' || cell[0] == '(') && (cell[cell.Length - 1] == ']' || cell[cell.Length - 1] == ')'))
            {
                if (underlying == typeof(string) || underlying == typeof(bool)) return false;
                var inner = cell.Substring(1, cell.Length - 2);
                if (inner.IndexOf("..", StringComparison.Ordinal) >= 0)
                {
                    var bounds = DecisionTableRules.Split(inner, "..");
                    if (bounds.Count == 2 && bounds[0].Length > 0 && bounds[1].Length > 0)
                    {
                        if (!TryParseLiteral(bounds[0], underlying, isNullable, out var low) || low == null) return false;
                        if (!TryParseLiteral(bounds[1], underlying, isNullable, out var high) || high == null) return false;
                        var lowOp = cell[0] == '[' ? ExpressionType.GreaterThanOrEqual : ExpressionType.GreaterThan;
                        var highOp = cell[cell.Length - 1] == ']' ? ExpressionType.LessThanOrEqual : ExpressionType.LessThan;
                        expr = new CellExpr.And(new CellExpr.Compare(lowOp, low), new CellExpr.Compare(highOp, high));
                        return true;
                    }
                }
            }

            if (!TryParseLiteral(cell, underlying, isNullable, out var eqVal)) return false;
            expr = new CellExpr.Compare(ExpressionType.Equal, eqVal);
            return true;
        }

        private static ExpressionType MapOp(string op)
        {
            switch (op)
            {
                case ">": return ExpressionType.GreaterThan;
                case ">=": return ExpressionType.GreaterThanOrEqual;
                case "<": return ExpressionType.LessThan;
                case "<=": return ExpressionType.LessThanOrEqual;
                case "!=":
                case "<>": return ExpressionType.NotEqual;
                default: return ExpressionType.Equal;
            }
        }

        /// <summary>Parses an unambiguous standalone output literal without invoking Dynamic LINQ.</summary>
        public static bool TryParseOutputLiteral(string text, out object? value, out Type valueType)
        {
            value = null;
            valueType = typeof(object);
            if (DecisionTableRules.IsEmpty(text)) return true;
            text = text.Trim();
            if (text.Length == 0) return true;
            if (text == "null") return true;
            if (text == "true") { value = true; valueType = typeof(bool); return true; }
            if (text == "false") { value = false; valueType = typeof(bool); return true; }
            if (TryParseSimpleString(text, out var str)) { value = str; valueType = typeof(string); return true; }

            var last = text[text.Length - 1];
            if (last == 'm' || last == 'M')
            {
                var num = text.Substring(0, text.Length - 1);
                if (IsPlainDecimalToken(num) && decimal.TryParse(num, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dec))
                {
                    value = dec;
                    valueType = typeof(decimal);
                    return true;
                }

                return false;
            }

            if (IsPlainIntegerToken(text) && int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i32))
            {
                value = i32;
                valueType = typeof(int);
                return true;
            }

            if (last == 'L' || last == 'l')
            {
                var num = text.Substring(0, text.Length - 1);
                if (IsPlainIntegerToken(num) && long.TryParse(num, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i64))
                {
                    value = i64;
                    valueType = typeof(long);
                    return true;
                }
            }

            return false;
        }

        private static bool TryParseLiteral(string token, Type underlying, bool isNullable, out object? value)
        {
            value = null;
            if (token.Length == 0) return false;
            if (token == "null") return isNullable;

            if (underlying == typeof(bool))
            {
                if (token == "true") { value = true; return true; }
                if (token == "false") { value = false; return true; }
                return false;
            }

            if (underlying == typeof(string))
            {
                if (TryParseSimpleString(token, out var s)) { value = s; return true; }
                return false;
            }

            if (underlying == typeof(decimal))
            {
                var last = token[token.Length - 1];
                if (last == 'm' || last == 'M')
                {
                    var body = token.Substring(0, token.Length - 1);
                    if (IsPlainDecimalToken(body) && decimal.TryParse(body, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d))
                    {
                        value = d;
                        return true;
                    }

                    return false;
                }

                // Plain integers promote cleanly to decimal in C# / Dynamic LINQ (e.g. [0..1), >= 1000).
                if (IsPlainIntegerToken(token) && long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole))
                {
                    value = (decimal)whole;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(int))
            {
                if (IsPlainIntegerToken(token) && int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(long))
            {
                var body = token;
                if (body.Length > 1 && (body[body.Length - 1] == 'L' || body[body.Length - 1] == 'l')) body = body.Substring(0, body.Length - 1);
                if (IsPlainIntegerToken(body) && long.TryParse(body, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(double))
            {
                var body = token;
                if (body.Length > 1 && (body[body.Length - 1] == 'd' || body[body.Length - 1] == 'D')) body = body.Substring(0, body.Length - 1);
                if (IsPlainDecimalToken(body) && double.TryParse(body, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && !double.IsInfinity(v) && !double.IsNaN(v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(float))
            {
                var last = token[token.Length - 1];
                if (last == 'f' || last == 'F')
                {
                    var body = token.Substring(0, token.Length - 1);
                    if (IsPlainDecimalToken(body) && float.TryParse(body, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && !float.IsInfinity(v) && !float.IsNaN(v))
                    {
                        value = v;
                        return true;
                    }

                    return false;
                }

                if (IsPlainIntegerToken(token) && int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i32) && i32 >= -(1 << 24) && i32 <= (1 << 24))
                {
                    value = (float)i32;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(short))
            {
                if (IsPlainIntegerToken(token) && short.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(byte))
            {
                if (IsPlainIntegerToken(token) && byte.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(sbyte))
            {
                if (IsPlainIntegerToken(token) && sbyte.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(ushort))
            {
                if (IsPlainIntegerToken(token) && ushort.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(uint))
            {
                if (IsPlainIntegerToken(token) && uint.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            if (underlying == typeof(ulong))
            {
                if (IsPlainIntegerToken(token) && ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var v))
                {
                    value = v;
                    return true;
                }

                return false;
            }

            return false;
        }

        private static bool TryParseSimpleString(string token, out string value)
        {
            value = "";
            if (token.Length < 2 || token[0] != '"' || token[token.Length - 1] != '"') return false;
            for (var i = 1; i < token.Length - 1; i++)
            {
                var c = token[i];
                if (c == '"' || c == '\\') return false;
            }

            value = token.Substring(1, token.Length - 2);
            return true;
        }

        private static bool IsPlainIntegerToken(string s)
        {
            if (s.Length == 0) return false;
            var i = s[0] == '-' ? 1 : 0;
            if (i >= s.Length) return false;
            for (; i < s.Length; i++)
            {
                if (s[i] < '0' || s[i] > '9') return false;
            }

            return true;
        }

        private static bool IsPlainDecimalToken(string s)
        {
            if (s.Length == 0) return false;
            var i = s[0] == '-' ? 1 : 0;
            if (i >= s.Length) return false;
            var hasDot = false;
            var hasDigit = false;
            for (; i < s.Length; i++)
            {
                var c = s[i];
                if (c >= '0' && c <= '9') hasDigit = true;
                else if (c == '.' && !hasDot) hasDot = true;
                else return false;
            }

            return hasDigit;
        }

        /// <summary>
        /// Extracts a <see cref="CellExpr"/> from an already-parsed <see cref="Expression"/> whose comparisons compare
        /// <paramref name="column"/> directly (without lossy type widening) to constant values of <paramref name="underlying"/>.
        /// </summary>
        public static bool TryExtractFromAst(Expression node, ParameterExpression column, Type underlying, out CellExpr? expr)
        {
            expr = null;
            if (node.Type != typeof(bool)) return false;

            switch (node)
            {
                case ConstantExpression c when c.Value is bool b:
                    expr = b ? CellExpr.Const.True : CellExpr.Const.False;
                    return true;
                case UnaryExpression u when u.NodeType == ExpressionType.Not && u.Operand.Type == typeof(bool):
                    if (!TryExtractFromAst(u.Operand, column, underlying, out var inner)) return false;
                    expr = new CellExpr.Not(inner!);
                    return true;
                case BinaryExpression b when b.NodeType == ExpressionType.AndAlso || b.NodeType == ExpressionType.And:
                    if (b.Left.Type != typeof(bool) || b.Right.Type != typeof(bool)) return false;
                    if (!TryExtractFromAst(b.Left, column, underlying, out var al) || !TryExtractFromAst(b.Right, column, underlying, out var ar)) return false;
                    expr = new CellExpr.And(al!, ar!);
                    return true;
                case BinaryExpression b when b.NodeType == ExpressionType.OrElse || b.NodeType == ExpressionType.Or:
                    if (b.Left.Type != typeof(bool) || b.Right.Type != typeof(bool)) return false;
                    if (!TryExtractFromAst(b.Left, column, underlying, out var ol) || !TryExtractFromAst(b.Right, column, underlying, out var orr)) return false;
                    expr = new CellExpr.Or(ol!, orr!);
                    return true;
                case BinaryExpression b when IsComparison(b.NodeType):
                    if (TryExtractComparison(b.Left, b.Right, b.NodeType, column, underlying, out expr)) return true;
                    if (TryExtractComparison(b.Right, b.Left, Flip(b.NodeType), column, underlying, out expr)) return true;
                    return false;
                default:
                    return false;
            }
        }

        private static bool TryExtractComparison(Expression colSide, Expression constSide, ExpressionType op, ParameterExpression column, Type underlying, out CellExpr? expr)
        {
            expr = null;
            if (!IsDirectColumnOrSafeConvert(colSide, column, underlying)) return false;
            object? value;
            try
            {
                if (!CellReader.TryEvaluateConstant(constSide, out value)) return false;
            }
            catch (Exception)
            {
                return false;
            }
            if (value == null)
            {
                expr = new CellExpr.Compare(op, null);
                return true;
            }

            if (underlying.IsEnum)
            {
                if (value.GetType() == underlying)
                {
                    expr = new CellExpr.Compare(op, value);
                    return true;
                }

                return false;
            }

            if (value.GetType() == underlying)
            {
                if (value is double d && double.IsNaN(d)) return false;
                if (value is float f && float.IsNaN(f)) return false;
                expr = new CellExpr.Compare(op, value);
                return true;
            }

            // Allow lossless conversion of constant to column's underlying type (e.g. int constant compared to decimal/long/double column).
            if (TryConvertConstantExact(value, underlying, out var converted))
            {
                expr = new CellExpr.Compare(op, converted);
                return true;
            }

            return false;
        }

        private static bool IsDirectColumnOrSafeConvert(Expression node, ParameterExpression column, Type underlying)
        {
            while (node is UnaryExpression { NodeType: ExpressionType.Convert } convert)
            {
                var fromNullable = Nullable.GetUnderlyingType(convert.Operand.Type);
                var toNullable = Nullable.GetUnderlyingType(convert.Type);
                // Reject nullable-to-non-nullable unwraps (e.g. int? -> int / int? -> decimal), which throw on null.
                if (fromNullable != null && toNullable == null) return false;
                var from = fromNullable ?? convert.Operand.Type;
                var to = toNullable ?? convert.Type;
                if (from == to)
                {
                    node = convert.Operand;
                    continue;
                }

                // Only allow lossless widening from underlying integer/float types that matches C# comparison order.
                if (from.IsEnum && to == Enum.GetUnderlyingType(from))
                {
                    node = convert.Operand;
                    continue;
                }

                if (from == underlying && ColumnValues.GetRange(from) is { } rFrom)
                {
                    if (to == typeof(decimal)) { node = convert.Operand; continue; }
                    if (ColumnValues.GetRange(to) is { } rTo && rTo.Min <= rFrom.Min && rTo.Max >= rFrom.Max) { node = convert.Operand; continue; }
                    if (to == typeof(double) && rFrom.Max <= 1L << 53) { node = convert.Operand; continue; }
                    if (to == typeof(float) && rFrom.Max <= 1 << 24) { node = convert.Operand; continue; }
                }

                if (from == typeof(float) && to == typeof(double))
                {
                    node = convert.Operand;
                    continue;
                }

                return false;
            }

            return node == column;
        }

        private static bool TryConvertConstantExact(object value, Type target, out object? converted)
        {
            converted = null;
            if (target == typeof(decimal))
            {
                switch (value)
                {
                    case sbyte v: converted = (decimal)v; return true;
                    case byte v: converted = (decimal)v; return true;
                    case short v: converted = (decimal)v; return true;
                    case ushort v: converted = (decimal)v; return true;
                    case int v: converted = (decimal)v; return true;
                    case uint v: converted = (decimal)v; return true;
                    case long v: converted = (decimal)v; return true;
                    case ulong v: converted = (decimal)v; return true;
                    default: return false;
                }
            }

            if (ColumnValues.GetRange(target) is { } range)
            {
                // Only exact integer constants within target's range (never fractional numbers like 1.5 against int).
                decimal d;
                switch (value)
                {
                    case sbyte v: d = v; break;
                    case byte v: d = v; break;
                    case short v: d = v; break;
                    case ushort v: d = v; break;
                    case int v: d = v; break;
                    case uint v: d = v; break;
                    case long v: d = v; break;
                    case ulong v: d = v; break;
                    default: return false;
                }

                if (d < range.Min || d > range.Max) return false;
                switch (Type.GetTypeCode(target))
                {
                    case TypeCode.SByte: converted = (sbyte)d; return true;
                    case TypeCode.Byte: converted = (byte)d; return true;
                    case TypeCode.Int16: converted = (short)d; return true;
                    case TypeCode.UInt16: converted = (ushort)d; return true;
                    case TypeCode.Int32: converted = (int)d; return true;
                    case TypeCode.UInt32: converted = (uint)d; return true;
                    case TypeCode.Int64: converted = (long)d; return true;
                    case TypeCode.UInt64: converted = (ulong)d; return true;
                }
            }

            if (target == typeof(double))
            {
                switch (value)
                {
                    case float v when !float.IsNaN(v): converted = (double)v; return true;
                    case sbyte v: converted = (double)v; return true;
                    case byte v: converted = (double)v; return true;
                    case short v: converted = (double)v; return true;
                    case ushort v: converted = (double)v; return true;
                    case int v: converted = (double)v; return true;
                    case uint v: converted = (double)v; return true;
                    default: return false;
                }
            }

            return false;
        }

        private static bool IsComparison(ExpressionType type) =>
            type == ExpressionType.Equal || type == ExpressionType.NotEqual ||
            type == ExpressionType.LessThan || type == ExpressionType.LessThanOrEqual ||
            type == ExpressionType.GreaterThan || type == ExpressionType.GreaterThanOrEqual;

        private static ExpressionType Flip(ExpressionType op)
        {
            switch (op)
            {
                case ExpressionType.LessThan: return ExpressionType.GreaterThan;
                case ExpressionType.LessThanOrEqual: return ExpressionType.GreaterThanOrEqual;
                case ExpressionType.GreaterThan: return ExpressionType.LessThan;
                case ExpressionType.GreaterThanOrEqual: return ExpressionType.LessThanOrEqual;
                default: return op;
            }
        }
    }

    /// <summary>
    /// Compiled, indexed decision-table execution plan that avoids per-row delegate calls, repeated input reads,
    /// eager <see cref="RuleResult"/> allocations, and <see cref="System.Linq.Dynamic.Core.DynamicClass"/> output projection.
    /// Falls back seamlessly to <see cref="WorkflowPlan.EvaluateTableFallback"/> whenever a compile error or runtime fault is encountered.
    /// </summary>
    internal sealed class DecisionTablePlan
    {
        private readonly TableNode _table;
        private readonly WorkflowPlan _workflowPlan;
        private readonly ExpressionScope _scope;
        private readonly RuleEngineOptions _options;
        private readonly RuleProgram[] _rules;
        private readonly HitPolicy _hitPolicy;
        private readonly int _rowCount;
        private readonly int _wordCount;
        private readonly bool _use64;
        private readonly ulong _allRowsMask64;
        private readonly bool _hasGlobals;
        private readonly IndexedColumn[] _indexedColumns;
        private readonly RowVerifier?[] _verifiers;
        private readonly RowOutput[] _outputs;

        private DecisionTablePlan(
            TableNode table,
            WorkflowPlan workflowPlan,
            ExpressionScope scope,
            RuleEngineOptions options,
            RuleProgram[] rules,
            IndexedColumn[] indexedColumns,
            RowVerifier?[] verifiers,
            RowOutput[] outputs)
        {
            _table = table;
            _workflowPlan = workflowPlan;
            _scope = scope;
            _options = options;
            _rules = rules;
            _hitPolicy = table.HitPolicy;
            _rowCount = rules.Length;
            _wordCount = (_rowCount + 63) / 64;
            _use64 = _rowCount <= 64;
            _allRowsMask64 = _rowCount == 64 ? ulong.MaxValue : (1UL << _rowCount) - 1;
            _hasGlobals = workflowPlan.HasGlobals;
            _indexedColumns = indexedColumns;
            _verifiers = verifiers;
            _outputs = outputs;
        }

        public static DecisionTablePlan? TryCreate(TableNode table, WorkflowPlan workflowPlan, ExpressionScope scope, RuleEngineOptions options)
        {
            var rules = workflowPlan.Rules;
            var rowCount = rules.Length;
            if (rowCount == 0 || options.Observers.Length > 0 || scope.HasUntypedSlots) return null;

            for (var r = 0; r < rowCount; r++)
            {
                var node = rules[r].Node;
                if (node.Row == null || node.Problems != null || node.Operator != RuleOperator.None ||
                    node.LocalParams.Length > 0 || node.Rule.Guard != null || node.Rule.Message != null)
                {
                    return null;
                }
            }

            var isDynamicLinq = ReferenceEquals(scope.Language, DynamicLinqLanguage.Instance);
            var colCount = table.Inputs.Length;
            var colExprs = new Expression?[colCount];
            var colPure = new bool[colCount];
            for (var c = 0; c < colCount; c++)
            {
                try
                {
                    var expr = scope.Parse(table.Inputs[c], null);
                    if (!IsProvablyNonMutating(expr)) return null;
                    colExprs[c] = expr;
                    colPure[c] = IsPureColumnExpression(expr);
                }
                catch (RuleExpressionException)
                {
                    colExprs[c] = null;
                    colPure[c] = false;
                }
            }

            // Per-row metadata: for each cell, either Wildcard, Indexed (CellExpr), Complex (delegate), or CompileFault.
            var cellPreds = new CellExpr?[colCount][];
            var rowHasCompileFault = new bool[rowCount];
            var firstComplexCol = new int[rowCount];
            for (var r = 0; r < rowCount; r++) firstComplexCol[r] = -1;

            var rowVerifierCells = new List<(int TableCol, Func<object?[], bool> Cell)>?[rowCount];
            var compiledCellCache = new Dictionary<(int Col, string Cond), Func<object?[], bool>?>();
            var parsedLiteralCache = new Dictionary<(int Col, string Cell), CellExpr?>();

            for (var c = 0; c < colCount; c++)
            {
                var expr = colExprs[c];
                var canIndex = expr != null && colPure[c] && IsIndexableType(expr.Type);
                if (canIndex) cellPreds[c] = new CellExpr?[rowCount];
                var colType = expr?.Type;

                for (var r = 0; r < rowCount; r++)
                {
                    if (rowHasCompileFault[r]) continue;
                    var row = rules[r].Node.Row!;
                    var condText = row.Conditions[c];
                    if (condText == null)
                    {
                        if (canIndex && firstComplexCol[r] < 0) cellPreds[c]![r] = CellExpr.Const.True;
                        continue;
                    }

                    if (colExprs[c] == null)
                    {
                        // Invalid input column expression -> row is a compile fault barrier.
                        rowHasCompileFault[r] = true;
                        continue;
                    }

                    // Only index column c for row r if no earlier column on row r had a complex (potentially throwing) cell.
                    // Otherwise this cell must run in exact column order inside rowVerifierCells[r].
                    var cellText = row.When[c];
                    if (canIndex && firstComplexCol[r] < 0 && isDynamicLinq)
                    {
                        var litKey = (c, cellText);
                        if (!parsedLiteralCache.TryGetValue(litKey, out var litPred))
                        {
                            litPred = CellLiteralParser.TryParseCell(cellText, colType!, out var parsed) ? parsed : null;
                            parsedLiteralCache[litKey] = litPred;
                        }

                        if (litPred != null)
                        {
                            cellPreds[c]![r] = litPred;
                            continue;
                        }
                    }

                    // Complex or non-literal cell: parse/compile once per distinct (col, conditionText).
                    var condKey = (c, condText);
                    if (!compiledCellCache.TryGetValue(condKey, out var compiled))
                    {
                        try
                        {
                            var parsedCond = scope.Parse(condText, typeof(bool));
                            if (!IsProvablyNonMutating(parsedCond)) return null;
                            compiled = scope.Conditions.Get(scope, condText);
                        }
                        catch (RuleExpressionException)
                        {
                            compiled = null;
                        }

                        compiledCellCache[condKey] = compiled;
                    }

                    if (compiled == null)
                    {
                        rowHasCompileFault[r] = true;
                        continue;
                    }

                    // Non-indexed cell: record earliest complex column for fault-barrier preservation.
                    if (firstComplexCol[r] < 0) firstComplexCol[r] = c;
                    (rowVerifierCells[r] ??= new List<(int, Func<object?[], bool>)>()).Add((c, compiled));
                }
            }

            // Build column indexes for columns that can actually filter rows.
            var indexedColumns = new List<IndexedColumn>(colCount);
            for (var c = 0; c < colCount; c++)
            {
                var preds = cellPreds[c];
                if (preds == null) continue;

                // Determine which rows are "alwaysCandidate" in column c:
                // - Any row with a compile fault in ANY column (must never be skipped before being reached).
                // - Any row whose first complex cell is at or before column c (complex cell may throw before col c runs).
                var alwaysCount = 0;
                var nonTrivialIndexed = false;
                var always = new bool[rowCount];
                ulong wildcardMask64 = 0;
                var nonWildcardWords = rowCount > 64 ? new ulong[(rowCount + 63) / 64] : null;
                for (var r = 0; r < rowCount; r++)
                {
                    if (rules[r].Node.Row!.Conditions[c] == null)
                    {
                        if (rowCount <= 64) wildcardMask64 |= 1UL << r;
                    }
                    else if (nonWildcardWords != null)
                    {
                        nonWildcardWords[r >> 6] |= 1UL << (r & 63);
                    }

                    if (rowHasCompileFault[r] || (firstComplexCol[r] >= 0 && firstComplexCol[r] <= c))
                    {
                        always[r] = true;
                        alwaysCount++;
                    }
                    else if (preds[r] != null && !ReferenceEquals(preds[r], CellExpr.Const.True))
                    {
                        nonTrivialIndexed = true;
                    }
                }

                // Skip indexing a column that cannot filter out any row.
                if (!nonTrivialIndexed || alwaysCount == rowCount) continue;

                var index = BuildColumnIndex(colExprs[c]!, scope, options, preds, always, rowCount, c, wildcardMask64);
                if (index != null)
                {
                    index.NonWildcardWords = nonWildcardWords;
                    indexedColumns.Add(index);
                }
                else
                {
                    // Could not build index -> ensure non-wildcard cells of this column are verified per row.
                    for (var r = 0; r < rowCount; r++)
                    {
                        if (rowHasCompileFault[r]) continue;
                        var condText = rules[r].Node.Row!.Conditions[c];
                        if (condText == null) continue;
                        if (firstComplexCol[r] < 0 || c < firstComplexCol[r]) firstComplexCol[r] = c;
                        if (!compiledCellCache.TryGetValue((c, condText), out var compiled))
                        {
                            try { compiled = scope.Conditions.Get(scope, condText); }
                            catch (RuleExpressionException) { compiled = null; }
                            compiledCellCache[(c, condText)] = compiled;
                        }

                        if (compiled == null) rowHasCompileFault[r] = true;
                        else (rowVerifierCells[r] ??= new List<(int, Func<object?[], bool>)>()).Add((c, compiled));
                    }
                }
            }

            // Build per-row verifiers.
            var verifiers = new RowVerifier?[rowCount];
            for (var r = 0; r < rowCount; r++)
            {
                if (rowHasCompileFault[r])
                {
                    // Collect/Unique evaluate all rows; bail out upfront so compile faults run sequentially with no partial hits.
                    if (table.HitPolicy != HitPolicy.First) return null;
                    verifiers[r] = RowVerifier.CompileFault;
                }
                else if (rowVerifierCells[r] is { Count: > 0 } list)
                {
                    verifiers[r] = new RowVerifier(list.ToArray());
                }
            }

            // Build per-row direct object?[] outputs (precomputing constant rows = 0 B/hit).
            var outputs = BuildOutputs(table, rules, scope, options, isDynamicLinq);
            if (outputs == null) return null;

            return new DecisionTablePlan(table, workflowPlan, scope, options, rules, indexedColumns.ToArray(), verifiers, outputs);
        }

        public DecisionResult Evaluate(object?[] frame, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_hasGlobals)
            {
                var globalsError = _workflowPlan.RunGlobals(frame);
                if (globalsError != null)
                {
                    return _workflowPlan.EvaluateTableFallback(frame, cancellationToken, true, globalsError);
                }
            }

            return _use64
                ? Evaluate64(frame, cancellationToken)
                : EvaluateWide(frame, cancellationToken);
        }

        private DecisionResult Evaluate64(object?[] frame, CancellationToken cancellationToken)
        {
            var mask = _allRowsMask64;
            var cols = _indexedColumns;
            for (var c = 0; c < cols.Length; c++)
            {
                // Skip evaluating column c if every surviving candidate row has a wildcard on column c.
                if ((mask & ~cols[c].WildcardMask64) == 0) continue;
                if (!cols[c].TryMatch64(frame, out var colMask, out var colErr))
                {
                    return HandleColumnFault64(frame, c, colErr!, mask, cancellationToken);
                }

                mask &= colMask;
                if (mask == 0)
                {
                    return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
                }
            }

            if (_hitPolicy == HitPolicy.First)
            {
                var checkCancel = cancellationToken.CanBeCanceled;
                while (mask != 0)
                {
                    if (checkCancel) cancellationToken.ThrowIfCancellationRequested();
                    var r = BitOps.TrailingZeroCount(mask);
                    mask &= mask - 1;
                    var verifier = _verifiers[r];
                    if (verifier != null)
                    {
                        if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                        {
                            return HandleFirstFault(r, frame, false, condErr, cancellationToken);
                        }

                        if (!passed) continue;
                    }

                    if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
                    {
                        return HandleFirstFault(r, frame, true, outErr, cancellationToken);
                    }

                    return new DecisionResult(_workflowPlan, frame, r + 1,
                        new[] { new DecisionHit(_rules[r], frame, outValues, _outputs[r].Shape, r + 1, _table) });
                }

                return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            }

            // Collect / Unique
            DecisionHit? firstHit = null;
            List<DecisionHit>? multiHits = null;
            List<RuleError>? errors = null;
            var checkCancelAll = cancellationToken.CanBeCanceled;
            while (mask != 0)
            {
                if (checkCancelAll) cancellationToken.ThrowIfCancellationRequested();
                var r = BitOps.TrailingZeroCount(mask);
                mask &= mask - 1;
                var verifier = _verifiers[r];
                if (verifier != null)
                {
                    if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                    {
                        var err = condErr == null
                            ? CompileFallbackError(r, frame, false, cancellationToken)
                            : BuildRowError(r, frame, false, condErr);
                        (errors ??= new List<RuleError>()).Add(err);
                        continue;
                    }

                    if (!passed) continue;
                }

                if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
                {
                    var err = outErr == null
                        ? CompileFallbackError(r, frame, true, cancellationToken)
                        : BuildRowError(r, frame, true, outErr);
                    (errors ??= new List<RuleError>()).Add(err);
                    continue;
                }

                var hit = new DecisionHit(_rules[r], frame, outValues, _outputs[r].Shape, r + 1, _table);
                if (firstHit == null) firstHit = hit;
                else
                {
                    if (multiHits == null) multiHits = new List<DecisionHit>(4) { firstHit };
                    multiHits.Add(hit);
                }
            }

            if (errors != null) ThrowAggregate(errors);
            if (firstHit == null) return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            if (multiHits == null) return new DecisionResult(_workflowPlan, frame, _rowCount, new[] { firstHit });
            var hits = multiHits.ToArray();
            if (_hitPolicy == HitPolicy.Unique) throw new DecisionConflictException(_workflowPlan.WorkflowName, hits);
            return new DecisionResult(_workflowPlan, frame, _rowCount, hits);
        }

        private DecisionResult EvaluateWide(object?[] frame, CancellationToken cancellationToken)
        {
            var cols = _indexedColumns;
            if (cols.Length == 0)
            {
                return EvaluateAllWide(frame, cancellationToken);
            }

            // Fast lookup on column 0: handles Empty and SingleRow buckets in O(1) without touching other words.
            if (!cols[0].TryLookupWide(frame, out var b0, out var b0Err))
            {
                return HandleColumnFaultWide(frame, 0, b0Err!, null, 0, -1, cancellationToken);
            }

            if (b0.SingleRow == BucketRef.Empty)
            {
                return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            }

            if (b0.SingleRow >= 0)
            {
                return EvaluateSingleCandidateRow(b0.SingleRow, 1, frame, cancellationToken);
            }

            var buckets = new BucketRef[cols.Length];
            buckets[0] = b0;
            var bucketCount = 1;
            for (var c = 1; c < cols.Length; c++)
            {
                // Skip evaluating column c if every surviving candidate row has a wildcard on column c.
                var nonWild = cols[c].NonWildcardWords;
                if (nonWild != null)
                {
                    var needsCol = false;
                    for (var w = 0; w < _wordCount; w++)
                    {
                        var word = buckets[0].GetWord(w) & nonWild[w];
                        for (var p = 1; p < bucketCount && word != 0; p++) word &= buckets[p].GetWord(w);
                        if (word != 0) { needsCol = true; break; }
                    }

                    if (!needsCol) continue;
                }

                if (!cols[c].TryLookupWide(frame, out var bc, out var bcErr))
                {
                    return HandleColumnFaultWide(frame, c, bcErr!, buckets, bucketCount, -1, cancellationToken);
                }

                if (bc.SingleRow == BucketRef.Empty)
                {
                    return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
                }

                if (bc.SingleRow >= 0)
                {
                    var r = bc.SingleRow;
                    for (var prev = 0; prev < bucketCount; prev++)
                    {
                        if (!buckets[prev].Contains(r))
                        {
                            return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
                        }
                    }

                    return EvaluateSingleCandidateRow(r, c + 1, frame, cancellationToken);
                }

                buckets[bucketCount++] = bc;
            }

            // Intersect bucket words on the fly in registers (zero heap allocation for candidate bitset).
            var checkCancel = cancellationToken.CanBeCanceled;
            if (_hitPolicy == HitPolicy.First)
            {
                for (var w = 0; w < _wordCount; w++)
                {
                    var word = buckets[0].GetWord(w);
                    for (var c = 1; c < bucketCount && word != 0; c++)
                    {
                        word &= buckets[c].GetWord(w);
                    }

                    while (word != 0)
                    {
                        if (checkCancel) cancellationToken.ThrowIfCancellationRequested();
                        var r = (w << 6) + BitOps.TrailingZeroCount(word);
                        word &= word - 1;
                        var verifier = _verifiers[r];
                        if (verifier != null)
                        {
                            if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                            {
                                return HandleFirstFault(r, frame, false, condErr, cancellationToken);
                            }

                            if (!passed) continue;
                        }

                        if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
                        {
                            return HandleFirstFault(r, frame, true, outErr, cancellationToken);
                        }

                        return new DecisionResult(_workflowPlan, frame, r + 1,
                            new[] { new DecisionHit(_rules[r], frame, outValues, _outputs[r].Shape, r + 1, _table) });
                    }
                }

                return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            }

            DecisionHit? firstHit = null;
            List<DecisionHit>? multiHits = null;
            List<RuleError>? errors = null;
            for (var w = 0; w < _wordCount; w++)
            {
                var word = buckets[0].GetWord(w);
                for (var c = 1; c < bucketCount && word != 0; c++)
                {
                    word &= buckets[c].GetWord(w);
                }

                while (word != 0)
                {
                    if (checkCancel) cancellationToken.ThrowIfCancellationRequested();
                    var r = (w << 6) + BitOps.TrailingZeroCount(word);
                    word &= word - 1;
                    var verifier = _verifiers[r];
                    if (verifier != null)
                    {
                        if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                        {
                            var err = condErr == null
                                ? CompileFallbackError(r, frame, false, cancellationToken)
                                : BuildRowError(r, frame, false, condErr);
                            (errors ??= new List<RuleError>()).Add(err);
                            continue;
                        }

                        if (!passed) continue;
                    }

                    if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
                    {
                        var err = outErr == null
                            ? CompileFallbackError(r, frame, true, cancellationToken)
                            : BuildRowError(r, frame, true, outErr);
                        (errors ??= new List<RuleError>()).Add(err);
                        continue;
                    }

                    var hit = new DecisionHit(_rules[r], frame, outValues, _outputs[r].Shape, r + 1, _table);
                    if (firstHit == null) firstHit = hit;
                    else
                    {
                        if (multiHits == null) multiHits = new List<DecisionHit>(4) { firstHit };
                        multiHits.Add(hit);
                    }
                }
            }

            if (errors != null) ThrowAggregate(errors);
            if (firstHit == null) return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            if (multiHits == null) return new DecisionResult(_workflowPlan, frame, _rowCount, new[] { firstHit });
            var hits = multiHits.ToArray();
            if (_hitPolicy == HitPolicy.Unique) throw new DecisionConflictException(_workflowPlan.WorkflowName, hits);
            return new DecisionResult(_workflowPlan, frame, _rowCount, hits);
        }

        private DecisionResult EvaluateSingleCandidateRow(int r, int startCol, object?[] frame, CancellationToken cancellationToken)
        {
            var verifier = _verifiers[r];
            if (ReferenceEquals(verifier, RowVerifier.CompileFault))
            {
                return HandleFirstFault(r, frame, false, null, cancellationToken);
            }

            var verifierFirstCol = verifier?.FirstTableCol ?? int.MaxValue;
            var cols = _indexedColumns;
            var conditions = _rules[r].Node.Row!.Conditions;
            for (var c = startCol; c < cols.Length; c++)
            {
                var tableCol = cols[c].TableColumnIndex;
                if (tableCol >= verifierFirstCol) break;
                if (conditions[tableCol] == null) continue;
                if (!cols[c].TryTestRow(frame, r, out var matched, out var colErr))
                {
                    return HandleColumnFaultWide(frame, c, colErr!, null, 0, r, cancellationToken);
                }

                if (!matched)
                {
                    return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
                }
            }

            if (verifier != null)
            {
                if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                {
                    return HandleFirstFault(r, frame, false, condErr, cancellationToken);
                }

                if (!passed)
                {
                    return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
                }
            }

            if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
            {
                return HandleFirstFault(r, frame, true, outErr, cancellationToken);
            }

            var evalCount = _hitPolicy == HitPolicy.First ? r + 1 : _rowCount;
            return new DecisionResult(_workflowPlan, frame, evalCount,
                new[] { new DecisionHit(_rules[r], frame, outValues, _outputs[r].Shape, r + 1, _table) });
        }

        private DecisionResult EvaluateAllWide(object?[] frame, CancellationToken cancellationToken)
        {
            var checkCancel = cancellationToken.CanBeCanceled;
            if (_hitPolicy == HitPolicy.First)
            {
                for (var r = 0; r < _rowCount; r++)
                {
                    if (checkCancel) cancellationToken.ThrowIfCancellationRequested();
                    var verifier = _verifiers[r];
                    if (verifier != null)
                    {
                        if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                        {
                            return HandleFirstFault(r, frame, false, condErr, cancellationToken);
                        }

                        if (!passed) continue;
                    }

                    if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
                    {
                        return HandleFirstFault(r, frame, true, outErr, cancellationToken);
                    }

                    return new DecisionResult(_workflowPlan, frame, r + 1,
                        new[] { new DecisionHit(_rules[r], frame, outValues, _outputs[r].Shape, r + 1, _table) });
                }

                return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            }

            DecisionHit? firstHit = null;
            List<DecisionHit>? multiHits = null;
            List<RuleError>? errors = null;
            for (var r = 0; r < _rowCount; r++)
            {
                if (checkCancel) cancellationToken.ThrowIfCancellationRequested();
                var verifier = _verifiers[r];
                if (verifier != null)
                {
                    if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                    {
                        var err = condErr == null
                            ? CompileFallbackError(r, frame, false, cancellationToken)
                            : BuildRowError(r, frame, false, condErr);
                        (errors ??= new List<RuleError>()).Add(err);
                        continue;
                    }

                    if (!passed) continue;
                }

                if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
                {
                    var err = outErr == null
                        ? CompileFallbackError(r, frame, true, cancellationToken)
                        : BuildRowError(r, frame, true, outErr);
                    (errors ??= new List<RuleError>()).Add(err);
                    continue;
                }

                var hit = new DecisionHit(_rules[r], frame, outValues, _outputs[r].Shape, r + 1, _table);
                if (firstHit == null) firstHit = hit;
                else
                {
                    if (multiHits == null) multiHits = new List<DecisionHit>(4) { firstHit };
                    multiHits.Add(hit);
                }
            }

            if (errors != null) ThrowAggregate(errors);
            if (firstHit == null) return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            if (multiHits == null) return new DecisionResult(_workflowPlan, frame, _rowCount, new[] { firstHit });
            var hits = multiHits.ToArray();
            if (_hitPolicy == HitPolicy.Unique) throw new DecisionConflictException(_workflowPlan.WorkflowName, hits);
            return new DecisionResult(_workflowPlan, frame, _rowCount, hits);
        }

        private struct LaterColState
        {
            public bool Evaluated;
            public ulong Mask64;
            public BucketRef Bucket;
            public Exception? Error;
            public bool TraceComputed;
            public TraceRun? Trace;
        }

        private DecisionResult HandleColumnFault64(object?[] frame, int failedIndexedCol, Exception colEx, ulong candidateMask, CancellationToken cancellationToken)
        {
            if (colEx is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                ExceptionDispatchInfo.Capture(colEx).Throw();
            }

            var failedTableCol = _indexedColumns[failedIndexedCol].TableColumnIndex;
            var failedTraceComputed = false;
            TraceRun? failedTrace = null;
            LaterColState[]? laterCache = null;
            DecisionHit? firstHit = null;
            List<DecisionHit>? multiHits = null;
            List<RuleError>? errors = null;
            var mask = candidateMask;
            while (mask != 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var r = BitOps.TrailingZeroCount(mask);
                mask &= mask - 1;
                if (ProcessRowOnColumnFault(r, frame, failedIndexedCol, failedTableCol, colEx, cancellationToken,
                        ref failedTraceComputed, ref failedTrace, ref laterCache,
                        ref firstHit, ref multiHits, ref errors, out var earlyResult))
                {
                    return earlyResult!;
                }
            }

            return FinishColumnFault(frame, firstHit, multiHits, errors);
        }

        private DecisionResult HandleColumnFaultWide(object?[] frame, int failedIndexedCol, Exception colEx,
            BucketRef[]? prevBuckets, int prevBucketCount, int singleRow, CancellationToken cancellationToken)
        {
            if (colEx is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                ExceptionDispatchInfo.Capture(colEx).Throw();
            }

            var failedTableCol = _indexedColumns[failedIndexedCol].TableColumnIndex;
            var failedTraceComputed = false;
            TraceRun? failedTrace = null;
            LaterColState[]? laterCache = null;
            DecisionHit? firstHit = null;
            List<DecisionHit>? multiHits = null;
            List<RuleError>? errors = null;

            if (singleRow >= 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ProcessRowOnColumnFault(singleRow, frame, failedIndexedCol, failedTableCol, colEx, cancellationToken,
                        ref failedTraceComputed, ref failedTrace, ref laterCache,
                        ref firstHit, ref multiHits, ref errors, out var earlyResult))
                {
                    return earlyResult!;
                }

                return FinishColumnFault(frame, firstHit, multiHits, errors);
            }

            if (prevBuckets == null || prevBucketCount == 0)
            {
                for (var r = 0; r < _rowCount; r++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (ProcessRowOnColumnFault(r, frame, failedIndexedCol, failedTableCol, colEx, cancellationToken,
                            ref failedTraceComputed, ref failedTrace, ref laterCache,
                            ref firstHit, ref multiHits, ref errors, out var earlyResult))
                    {
                        return earlyResult!;
                    }
                }
            }
            else
            {
                for (var w = 0; w < _wordCount; w++)
                {
                    var word = prevBuckets[0].GetWord(w);
                    for (var c = 1; c < prevBucketCount && word != 0; c++)
                    {
                        word &= prevBuckets[c].GetWord(w);
                    }

                    while (word != 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var r = (w << 6) + BitOps.TrailingZeroCount(word);
                        word &= word - 1;
                        if (ProcessRowOnColumnFault(r, frame, failedIndexedCol, failedTableCol, colEx, cancellationToken,
                                ref failedTraceComputed, ref failedTrace, ref laterCache,
                                ref firstHit, ref multiHits, ref errors, out var earlyResult))
                        {
                            return earlyResult!;
                        }
                    }
                }
            }

            return FinishColumnFault(frame, firstHit, multiHits, errors);
        }

        private bool ProcessRowOnColumnFault(int r, object?[] frame, int failedIndexedCol, int failedTableCol, Exception colEx,
            CancellationToken cancellationToken, ref bool failedTraceComputed, ref TraceRun? failedTrace, ref LaterColState[]? laterCache,
            ref DecisionHit? firstHit, ref List<DecisionHit>? multiHits, ref List<RuleError>? errors, out DecisionResult? earlyResult)
        {
            earlyResult = null;
            var program = _rules[r];
            var row = program.Node.Row!;
            var verifier = _verifiers[r];

            // Compile-faulted row faults regardless of column runtime exceptions.
            if (ReferenceEquals(verifier, RowVerifier.CompileFault))
            {
                return RecordFaultError(CompileFallbackError(r, frame, false, cancellationToken), ref errors);
            }

            if (verifier != null && failedTableCol >= verifier.FirstTableCol)
            {
                // Indexed columns strictly before verifier.FirstTableCol already matched row r; never re-read them.
                if (!verifier.TryEvaluateBefore(frame, failedTableCol, out var passedBefore, out var earlierErr))
                {
                    if (earlierErr is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    {
                        ExceptionDispatchInfo.Capture(earlierErr).Throw();
                    }

                    return RecordFaultError(BuildRowError(r, frame, false, earlierErr!), ref errors);
                }

                if (!passedBefore) return false;

                if (row.Conditions[failedTableCol] != null)
                {
                    return RecordFaultError(BuildColumnFaultError(r, failedTableCol, frame, colEx, ref failedTraceComputed, ref failedTrace), ref errors);
                }

                // Wildcard on failedTableCol: evaluate only verifier cells strictly after failedTableCol
                // (all non-empty cells >= verifier.FirstTableCol are in verifier in ascending TableCol order).
                if (!verifier.TryEvaluateAfter(frame, failedTableCol, out var passedAfter, out var afterErr))
                {
                    if (afterErr is OperationCanceledException && cancellationToken.IsCancellationRequested)
                    {
                        ExceptionDispatchInfo.Capture(afterErr).Throw();
                    }

                    return RecordFaultError(BuildRowError(r, frame, false, afterErr!), ref errors);
                }

                if (!passedAfter) return false;
            }
            else
            {
                // All indexed columns strictly before failedIndexedCol already matched row r; never re-read them.
                if (row.Conditions[failedTableCol] != null)
                {
                    return RecordFaultError(BuildColumnFaultError(r, failedTableCol, frame, colEx, ref failedTraceComputed, ref failedTrace), ref errors);
                }

                // Wildcard on failedTableCol: check only later indexed columns (< verifierFirstCol) via cache,
                // then verifier (if any), then outputs directly.
                var verifierFirstCol = verifier?.FirstTableCol ?? int.MaxValue;
                var cols = _indexedColumns;
                for (var j = failedIndexedCol + 1; j < cols.Length; j++)
                {
                    var laterTableCol = cols[j].TableColumnIndex;
                    if (laterTableCol >= verifierFirstCol) break;
                    if (row.Conditions[laterTableCol] == null) continue;
                    if (!TryTestLaterIndexedColumn(j, failedIndexedCol, r, frame, cancellationToken, ref laterCache, out var matched, out var laterErr))
                    {
                        ref var laterState = ref laterCache![j - failedIndexedCol - 1];
                        return RecordFaultError(
                            BuildColumnFaultError(r, laterTableCol, frame, laterErr!, ref laterState.TraceComputed, ref laterState.Trace),
                            ref errors);
                    }

                    if (!matched) return false;
                }

                if (verifier != null)
                {
                    if (!verifier.TryEvaluate(frame, out var passed, out var condErr))
                    {
                        if (condErr is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        {
                            ExceptionDispatchInfo.Capture(condErr).Throw();
                        }

                        return RecordFaultError(BuildRowError(r, frame, false, condErr!), ref errors);
                    }

                    if (!passed) return false;
                }
            }

            if (!_outputs[r].TryEvaluate(frame, out var outValues, out var outErr))
            {
                if (outErr is OperationCanceledException && cancellationToken.IsCancellationRequested)
                {
                    ExceptionDispatchInfo.Capture(outErr).Throw();
                }

                var err = outErr == null
                    ? CompileFallbackError(r, frame, true, cancellationToken)
                    : BuildRowError(r, frame, true, outErr);
                return RecordFaultError(err, ref errors);
            }

            var hit = new DecisionHit(program, frame, outValues, _outputs[r].Shape, r + 1, _table);
            if (_hitPolicy == HitPolicy.First)
            {
                earlyResult = new DecisionResult(_workflowPlan, frame, r + 1, new[] { hit });
                return true;
            }

            if (firstHit == null) firstHit = hit;
            else
            {
                if (multiHits == null) multiHits = new List<DecisionHit>(4) { firstHit };
                multiHits.Add(hit);
            }

            return false;
        }

        private bool TryTestLaterIndexedColumn(
            int indexedCol,
            int failedIndexedCol,
            int row,
            object?[] frame,
            CancellationToken cancellationToken,
            ref LaterColState[]? laterCache,
            out bool matched,
            out Exception? error)
        {
            var offset = indexedCol - failedIndexedCol - 1;
            if (laterCache == null)
            {
                laterCache = new LaterColState[_indexedColumns.Length - failedIndexedCol - 1];
            }

            ref var state = ref laterCache[offset];
            if (!state.Evaluated)
            {
                state.Evaluated = true;
                var col = _indexedColumns[indexedCol];
                if (_use64)
                {
                    if (!col.TryMatch64(frame, out state.Mask64, out state.Error))
                    {
                        if (state.Error is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        {
                            ExceptionDispatchInfo.Capture(state.Error).Throw();
                        }
                    }
                }
                else
                {
                    if (!col.TryLookupWide(frame, out state.Bucket, out state.Error))
                    {
                        if (state.Error is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        {
                            ExceptionDispatchInfo.Capture(state.Error).Throw();
                        }
                    }
                }
            }

            if (state.Error != null)
            {
                matched = false;
                error = state.Error;
                return false;
            }

            matched = _use64
                ? ((state.Mask64 >> row) & 1UL) != 0
                : state.Bucket.Contains(row);
            error = null;
            return true;
        }

        private bool RecordFaultError(RuleError err, ref List<RuleError>? errors)
        {
            if (_hitPolicy == HitPolicy.First)
            {
                throw new AggregateException($"Workflow `{_workflowPlan.WorkflowName}`: {err}", new[] { err.Exception });
            }

            (errors ??= new List<RuleError>()).Add(err);
            return false;
        }

        private DecisionResult FinishColumnFault(object?[] frame, DecisionHit? firstHit, List<DecisionHit>? multiHits, List<RuleError>? errors)
        {
            if (errors != null) ThrowAggregate(errors);
            if (firstHit == null) return new DecisionResult(_workflowPlan, frame, _rowCount, Array.Empty<DecisionHit>());
            if (multiHits == null) return new DecisionResult(_workflowPlan, frame, _rowCount, new[] { firstHit });
            var hits = multiHits.ToArray();
            if (_hitPolicy == HitPolicy.Unique) throw new DecisionConflictException(_workflowPlan.WorkflowName, hits);
            return new DecisionResult(_workflowPlan, frame, _rowCount, hits);
        }

        private RuleError BuildColumnFaultError(int r, int tableCol, object?[] frame, Exception colEx, ref bool traceComputed, ref TraceRun? cachedTrace)
        {
            var program = _rules[r];
            var row = program.Node.Row!;
            var rule = program.Node.Rule;
            RuleException condError;
            if (_options.ExplainErrors && !(colEx is RuleExpressionException) && TracedExpression.IsWorthRepeating(colEx))
            {
                if (!traceComputed)
                {
                    traceComputed = true;
                    cachedTrace = _scope.Trace<object?>(_table.Inputs[tableCol], frame);
                }

                condError = cachedTrace != null && cachedTrace.Repeats(colEx)
                    ? (RuleException)DecisionTableRules.CellFailure(row, tableCol, false, colEx, cachedTrace.Failure)
                    : new ErrorCause(colEx, rule.Expression, null).ToException($"Error while executing rule : {rule.RuleName}", rule.RuleName);
            }
            else
            {
                condError = new ErrorCause(colEx, rule.Expression, null).ToException($"Error while executing rule : {rule.RuleName}", rule.RuleName);
            }

            if (_options.ThrowOnError) throw condError;
            var faulted = new RuleResult(program, RuleStatus.Faulted, frame, condError, null);
            return new RuleError(faulted, condError, false);
        }

        private DecisionResult HandleFirstFault(int r, object?[] frame, bool isOutput, Exception? runtimeError, CancellationToken cancellationToken)
        {
            var err = runtimeError == null
                ? CompileFallbackError(r, frame, isOutput, cancellationToken)
                : BuildRowError(r, frame, isOutput, runtimeError);
            throw new AggregateException($"Workflow `{_workflowPlan.WorkflowName}`: {err}", new[] { err.Exception });
        }

        private RuleError BuildRowError(int r, object?[] frame, bool isOutput, Exception runtimeError)
        {
            var program = _rules[r];
            var row = program.Node.Row!;
            var rule = program.Node.Rule;
            if (isOutput)
            {
                var cause = ErrorCause.Of(runtimeError);
                var outputError = FindFailedCell(row, frame, true, cause.Error) ??
                    cause.ToException($"Error in the message or output of rule `{rule.RuleName}`", rule.RuleName);
                var passed = new RuleResult(program, RuleStatus.Passed, frame, null, null) { OutputException = outputError };
                return new RuleError(passed, outputError, true);
            }

            var condError = FindFailedCell(row, frame, false, runtimeError) ??
                new ErrorCause(runtimeError, rule.Expression, null)
                    .ToException($"Error while executing rule : {rule.RuleName}", rule.RuleName);
            if (_options.ThrowOnError) throw condError;
            var faulted = new RuleResult(program, RuleStatus.Faulted, frame, condError, null);
            return new RuleError(faulted, condError, false);
        }

        private RuleError CompileFallbackError(int r, object?[] frame, bool isOutput, CancellationToken cancellationToken)
        {
            if (isOutput)
            {
                var passed = new RuleResult(_rules[r], RuleStatus.Passed, frame, null, null);
                _rules[r].PopulateOutput(passed);
                return new RuleError(passed, passed.OutputException!, true);
            }

            var res = _rules[r].Evaluate(frame, cancellationToken);
            var ex = res.Exception ?? res.OutputException!;
            return new RuleError(res, ex, res.Exception == null && res.OutputException != null);
        }

        private DecisionCellException? FindFailedCell(RowNode row, object?[] frame, bool outputs, Exception error) =>
            !_options.ExplainErrors || error is RuleExpressionException || !TracedExpression.IsWorthRepeating(error)
                ? null
                : row.FindFailedCell(_scope, frame, outputs, error);

        private void ThrowAggregate(List<RuleError> errors)
        {
            var exceptions = new Exception[errors.Count];
            for (var i = 0; i < errors.Count; i++) exceptions[i] = errors[i].Exception;
            throw new AggregateException($"Workflow `{_workflowPlan.WorkflowName}`: {string.Join("; ", errors)}", exceptions);
        }

        private static bool IsPureColumnExpression(Expression node)
        {
            switch (node)
            {
                case ParameterExpression _:
                case ConstantExpression _:
                    return true;
                case MemberExpression m:
                    if (m.Expression == null)
                    {
                        // Only constant/readonly static fields (never DateTime.Now, etc.).
                        return m.Member is FieldInfo f && (f.IsLiteral || f.IsInitOnly);
                    }

                    if (FrameLambda.IsMutableValueType(m.Expression.Type)) return false;
                    if (m.Member is PropertyInfo pi && !IsPureInstanceProperty(pi, m.Expression.Type)) return false;
                    return IsPureColumnExpression(m.Expression);
                case UnaryExpression u:
                    return u.Method == null && IsPureColumnExpression(u.Operand);
                case BinaryExpression b:
                    return b.Method == null && IsPureColumnExpression(b.Left) && IsPureColumnExpression(b.Right);
                case ConditionalExpression c:
                    return IsPureColumnExpression(c.Test) && IsPureColumnExpression(c.IfTrue) && IsPureColumnExpression(c.IfFalse);
                default:
                    return false;
            }
        }

        private static bool IsIndexableType(Type type)
        {
            var u = Nullable.GetUnderlyingType(type) ?? type;
            return u == typeof(decimal) || u == typeof(int) || u == typeof(long) || u == typeof(double) ||
                   u == typeof(float) || u == typeof(short) || u == typeof(ushort) || u == typeof(byte) ||
                   u == typeof(sbyte) || u == typeof(uint) || u == typeof(ulong) || u == typeof(string) ||
                   u == typeof(bool) || u == typeof(DateTime) || u == typeof(DateTimeOffset) || u == typeof(TimeSpan);
        }

        private static IndexedColumn? BuildColumnIndex(Expression colExpr, ExpressionScope scope, RuleEngineOptions options,
            CellExpr?[] preds, bool[] always, int rowCount, int tableCol, ulong wildcardMask64)
        {
            var type = colExpr.Type;
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            var isNullable = underlying != type;

            if (underlying == typeof(string))
            {
                var getter = CompileTyped<string?>(colExpr, scope, options);
                return new StringEqualityIndex(getter, preds, always, rowCount, tableCol, wildcardMask64);
            }

            if (underlying == typeof(bool))
            {
                if (isNullable)
                {
                    var getter = CompileTyped<bool?>(colExpr, scope, options);
                    return new NullableBoolIndex(getter, preds, always, rowCount, tableCol, wildcardMask64);
                }
                else
                {
                    var getter = CompileTyped<bool>(colExpr, scope, options);
                    return new BoolIndex(getter, preds, always, rowCount, tableCol, wildcardMask64);
                }
            }

            if (underlying == typeof(decimal)) return CreateRangeIndex<decimal>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(int)) return CreateRangeIndex<int>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(long)) return CreateRangeIndex<long>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(double)) return CreateRangeIndex<double>(colExpr, isNullable, scope, options, preds, always, rowCount, true, tableCol, wildcardMask64);
            if (underlying == typeof(float)) return CreateRangeIndex<float>(colExpr, isNullable, scope, options, preds, always, rowCount, true, tableCol, wildcardMask64);
            if (underlying == typeof(short)) return CreateRangeIndex<short>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(ushort)) return CreateRangeIndex<ushort>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(byte)) return CreateRangeIndex<byte>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(sbyte)) return CreateRangeIndex<sbyte>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(uint)) return CreateRangeIndex<uint>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(ulong)) return CreateRangeIndex<ulong>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(DateTime)) return CreateRangeIndex<DateTime>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(DateTimeOffset)) return CreateRangeIndex<DateTimeOffset>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            if (underlying == typeof(TimeSpan)) return CreateRangeIndex<TimeSpan>(colExpr, isNullable, scope, options, preds, always, rowCount, false, tableCol, wildcardMask64);
            return null;
        }

        private static IndexedColumn CreateRangeIndex<T>(Expression colExpr, bool isNullable, ExpressionScope scope, RuleEngineOptions options,
            CellExpr?[] preds, bool[] always, int rowCount, bool checkNaN, int tableCol, ulong wildcardMask64) where T : struct, IComparable<T>
        {
            if (isNullable)
            {
                var getter = CompileTyped<T?>(colExpr, scope, options);
                return new NullableRangeIndex<T>(getter, preds, always, rowCount, checkNaN, tableCol, wildcardMask64);
            }
            else
            {
                var getter = CompileTyped<T>(colExpr, scope, options);
                return new RangeIndex<T>(getter, preds, always, rowCount, checkNaN, tableCol, wildcardMask64);
            }
        }

        private static Func<object?[], T> CompileTyped<T>(Expression body, ExpressionScope scope, RuleEngineOptions options)
        {
#if !NETSTANDARD2_0
            return FrameLambda.Compile<T>(body, scope.Slots, options.ExpressionCompiler, scope.Conditions.Shapes);
#else
            return FrameLambda.Compile<T>(body, scope.Slots, options.ExpressionCompiler);
#endif
        }

        private static bool IsPureConstantOutput(Expression node)
        {
            switch (node)
            {
                case ConstantExpression _:
                    return true;
                case UnaryExpression u:
                    return (u.NodeType == ExpressionType.Convert || u.NodeType == ExpressionType.ConvertChecked ||
                            u.NodeType == ExpressionType.Negate || u.NodeType == ExpressionType.NegateChecked ||
                            u.NodeType == ExpressionType.UnaryPlus || u.NodeType == ExpressionType.Not ||
                            u.NodeType == ExpressionType.OnesComplement) &&
                        (u.Method == null || IsPureOperatorOwner(u.Method.DeclaringType)) &&
                        IsPureConstantOutput(u.Operand);
                case BinaryExpression b:
                    return !FrameLambda.FreeVariables.IsAssignment(b.NodeType) &&
                        (b.Method == null || IsPureOperatorOwner(b.Method.DeclaringType)) &&
                        IsPureConstantOutput(b.Left) && IsPureConstantOutput(b.Right);
                case ConditionalExpression c:
                    return IsPureConstantOutput(c.Test) && IsPureConstantOutput(c.IfTrue) && IsPureConstantOutput(c.IfFalse);
                case MemberExpression { Expression: null, Member: FieldInfo field }:
                    return field.IsLiteral || field.IsInitOnly;
                case NewExpression creation:
                    if (!(creation.Type == typeof(decimal) || creation.Type == typeof(DateTime) ||
                          creation.Type == typeof(DateTimeOffset) || creation.Type == typeof(TimeSpan) ||
                          creation.Type == typeof(Guid)))
                    {
                        return false;
                    }

                    for (var i = 0; i < creation.Arguments.Count; i++)
                    {
                        if (!IsPureConstantOutput(creation.Arguments[i])) return false;
                    }

                    return true;
                default:
                    return false;
            }
        }

        private static bool IsProvablyNonMutating(Expression? node)
        {
            if (node == null) return true;
            switch (node)
            {
                case ConstantExpression _:
                case ParameterExpression _:
                case DefaultExpression _:
                    return true;
                case UnaryExpression u:
                    return (u.Method == null || IsPureOperatorOwner(u.Method.DeclaringType)) &&
                        IsProvablyNonMutating(u.Operand);
                case BinaryExpression b:
                    return !FrameLambda.FreeVariables.IsAssignment(b.NodeType) &&
                        (b.Method == null || IsPureOperatorOwner(b.Method.DeclaringType)) &&
                        IsProvablyNonMutating(b.Left) && IsProvablyNonMutating(b.Right) &&
                        IsProvablyNonMutating(b.Conversion);
                case ConditionalExpression c:
                    return IsProvablyNonMutating(c.Test) && IsProvablyNonMutating(c.IfTrue) && IsProvablyNonMutating(c.IfFalse);
                case TypeBinaryExpression tb:
                    return IsProvablyNonMutating(tb.Expression);
                case MemberExpression m:
                    if (m.Expression == null)
                    {
                        return m.Member is FieldInfo f && (f.IsLiteral || f.IsInitOnly);
                    }

                    if (FrameLambda.IsMutableValueType(m.Expression.Type)) return false;
                    if (m.Member is PropertyInfo pi && !IsPureInstanceProperty(pi, m.Expression.Type)) return false;
                    return IsProvablyNonMutating(m.Expression);
                case IndexExpression idx:
                    if (idx.Object == null || !IsPureIndexerOwner(idx.Object.Type) || !IsProvablyNonMutating(idx.Object)) return false;
                    for (var i = 0; i < idx.Arguments.Count; i++)
                    {
                        if (!IsProvablyNonMutating(idx.Arguments[i])) return false;
                    }

                    return true;
                case NewExpression creation:
                    if (!IsPureBclType(creation.Type)) return false;
                    for (var i = 0; i < creation.Arguments.Count; i++)
                    {
                        if (!IsProvablyNonMutating(creation.Arguments[i])) return false;
                    }

                    return true;
                case NewArrayExpression arr:
                    for (var i = 0; i < arr.Expressions.Count; i++)
                    {
                        if (!IsProvablyNonMutating(arr.Expressions[i])) return false;
                    }

                    return true;
                case LambdaExpression lam:
                    return IsProvablyNonMutating(lam.Body);
                case MethodCallExpression call:
                    if (!IsPureMethodCall(call)) return false;
                    if (!IsProvablyNonMutating(call.Object)) return false;
                    for (var i = 0; i < call.Arguments.Count; i++)
                    {
                        if (!IsProvablyNonMutating(call.Arguments[i])) return false;
                    }

                    return true;
                default:
                    return false;
            }
        }

        private static bool IsPureInstanceProperty(PropertyInfo prop, Type receiverType)
        {
            var getMethod = prop.GetMethod;
            if (getMethod == null) return false;

            // Auto-properties, records, and anonymous types have [CompilerGenerated] getters (no user code).
            // Guard against virtual overrides on non-sealed receivers.
            if (getMethod.IsDefined(typeof(CompilerGeneratedAttribute), false))
            {
                return !getMethod.IsVirtual || getMethod.IsFinal || receiverType.IsSealed;
            }

            var decl = prop.DeclaringType;
            if (decl == null) return false;

            // DynamicClass types generated by ExpandoAdapter / RowSchema expose pure backing-field getters.
            if (typeof(DynamicClass).IsAssignableFrom(decl)) return true;

            if (decl == typeof(string)) return prop.Name == nameof(string.Length);
            if (decl == typeof(Array)) return prop.Name == nameof(Array.Length) || prop.Name == nameof(Array.LongLength);
            if (decl == typeof(DateTime) || decl == typeof(DateTimeOffset) || decl == typeof(TimeSpan) || decl == typeof(Guid))
            {
                return true;
            }

            if (decl.IsGenericType)
            {
                var def = decl.GetGenericTypeDefinition();
                if (def == typeof(Nullable<>)) return prop.Name == "HasValue" || prop.Name == "Value";
                if (def == typeof(KeyValuePair<,>)) return prop.Name == "Key" || prop.Name == "Value";
                if (decl.Namespace == "System" && decl.Name.StartsWith("Tuple`", StringComparison.Ordinal)) return true;
                if (prop.Name == "Count" && IsPureCountCollection(def)) return true;
            }

            return false;
        }

        private static bool IsPureCountCollection(Type genericDef) =>
            genericDef == typeof(List<>) ||
            genericDef == typeof(HashSet<>) ||
            genericDef == typeof(Dictionary<,>) ||
            genericDef == typeof(Queue<>) ||
            genericDef == typeof(Stack<>) ||
            genericDef == typeof(LinkedList<>) ||
            genericDef == typeof(SortedSet<>) ||
            genericDef == typeof(SortedDictionary<,>) ||
            genericDef == typeof(SortedList<,>);

        private static bool IsPureIndexerOwner(Type type)
        {
            if (type.IsArray || type == typeof(string)) return true;
            return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>);
        }

        private static bool IsPureEqualityKeyType(Type type)
        {
            var u = Nullable.GetUnderlyingType(type) ?? type;
            return u.IsPrimitive || u.IsEnum || u == typeof(string) || u == typeof(decimal) ||
                   u == typeof(DateTime) || u == typeof(DateTimeOffset) || u == typeof(TimeSpan) || u == typeof(Guid);
        }

        private static bool IsPureOperatorOwner(Type? type) =>
            type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset) ||
            type == typeof(TimeSpan) || type == typeof(string) || type == typeof(Guid);

        private static bool IsPureBclType(Type? type) =>
            type == typeof(decimal) || type == typeof(DateTime) || type == typeof(DateTimeOffset) ||
            type == typeof(TimeSpan) || type == typeof(Guid) || type == typeof(string) ||
            type == typeof(Math) || type == typeof(Convert) || type == typeof(char) ||
            type == typeof(bool) || type == typeof(int) || type == typeof(long) ||
            type == typeof(double) || type == typeof(float);

        private static bool IsPureMethodCall(MethodCallExpression call)
        {
            var method = call.Method;
            var decl = method.DeclaringType;
            if (decl == null) return false;
            if (decl == typeof(Math) || decl == typeof(ExpressionUtils)) return true;

            if (decl == typeof(string))
            {
                return method.Name == nameof(string.Equals) || method.Name == nameof(string.StartsWith) ||
                       method.Name == nameof(string.EndsWith) || method.Name == nameof(string.Contains) ||
                       method.Name == nameof(string.IndexOf) || method.Name == nameof(string.LastIndexOf) ||
                       method.Name == nameof(string.ToLower) || method.Name == nameof(string.ToLowerInvariant) ||
                       method.Name == nameof(string.ToUpper) || method.Name == nameof(string.ToUpperInvariant) ||
                       method.Name == nameof(string.Trim) || method.Name == nameof(string.TrimStart) ||
                       method.Name == nameof(string.TrimEnd) || method.Name == nameof(string.Substring) ||
                       method.Name == nameof(string.IsNullOrEmpty) || method.Name == nameof(string.IsNullOrWhiteSpace) ||
                       method.Name == nameof(string.Compare) || method.Name == nameof(string.CompareOrdinal) ||
                       method.Name == nameof(string.Replace);
            }

            if (IsPureBclType(decl))
            {
                if (decl == typeof(Guid) && method.Name == nameof(Guid.NewGuid)) return false;
                if (decl == typeof(Convert))
                {
                    var parms = method.GetParameters();
                    for (var i = 0; i < parms.Length; i++)
                    {
                        if (!IsPureEqualityKeyType(parms[i].ParameterType)) return false;
                    }
                }

                return true;
            }

            if (decl == typeof(System.Linq.Enumerable))
            {
                var name = method.Name;
                if (name == nameof(System.Linq.Enumerable.Range) ||
                    name == nameof(System.Linq.Enumerable.Repeat) ||
                    name == nameof(System.Linq.Enumerable.Empty))
                {
                    return true;
                }

                // Only allow pure Enumerable operations over provably pure sealed sequences (never arbitrary IEnumerable<T> or unsealed List<T>).
                if (call.Arguments.Count == 0 || !IsProvablyPureSequence(call.Arguments[0])) return false;

                if (name == nameof(System.Linq.Enumerable.Contains))
                {
                    return call.Arguments.Count == 2 && IsPureEqualityKeyType(call.Arguments[1].Type);
                }

                if (name == nameof(System.Linq.Enumerable.Distinct))
                {
                    return call.Arguments.Count == 1 && call.Type.IsGenericType && IsPureEqualityKeyType(call.Type.GetGenericArguments()[0]);
                }

                if (name == nameof(System.Linq.Enumerable.Min) || name == nameof(System.Linq.Enumerable.Max))
                {
                    return IsPureEqualityKeyType(call.Type);
                }

                return name == nameof(System.Linq.Enumerable.Sum) ||
                       name == nameof(System.Linq.Enumerable.Count) ||
                       name == nameof(System.Linq.Enumerable.LongCount) ||
                       name == nameof(System.Linq.Enumerable.Any) ||
                       name == nameof(System.Linq.Enumerable.All) ||
                       name == nameof(System.Linq.Enumerable.Average) ||
                       name == nameof(System.Linq.Enumerable.First) ||
                       name == nameof(System.Linq.Enumerable.FirstOrDefault) ||
                       name == nameof(System.Linq.Enumerable.Last) ||
                       name == nameof(System.Linq.Enumerable.LastOrDefault) ||
                       name == nameof(System.Linq.Enumerable.Single) ||
                       name == nameof(System.Linq.Enumerable.SingleOrDefault) ||
                       name == nameof(System.Linq.Enumerable.ElementAt) ||
                       name == nameof(System.Linq.Enumerable.ElementAtOrDefault) ||
                       name == nameof(System.Linq.Enumerable.Where) ||
                       name == nameof(System.Linq.Enumerable.Select) ||
                       name == nameof(System.Linq.Enumerable.Take) ||
                       name == nameof(System.Linq.Enumerable.Skip) ||
                       name == nameof(System.Linq.Enumerable.TakeWhile) ||
                       name == nameof(System.Linq.Enumerable.SkipWhile) ||
                       name == nameof(System.Linq.Enumerable.OfType) ||
                       name == nameof(System.Linq.Enumerable.Cast) ||
                       name == nameof(System.Linq.Enumerable.Reverse);
            }

            if (decl.IsGenericType && decl.GetGenericTypeDefinition() == typeof(List<>))
            {
                return method.Name == "get_Item" ||
                    (method.Name == "Contains" && IsPureEqualityKeyType(decl.GetGenericArguments()[0]));
            }

            return false;
        }

        private static bool IsProvablyPureSequence(Expression expr)
        {
            if (expr.Type.IsArray || expr.Type == typeof(string)) return true;
            if (expr is MethodCallExpression mc && mc.Method.DeclaringType == typeof(System.Linq.Enumerable))
            {
                return IsPureMethodCall(mc);
            }

            return false;
        }

        private static RowOutput[]? BuildOutputs(TableNode table, RuleProgram[] rules, ExpressionScope scope, RuleEngineOptions options, bool isDynamicLinq)
        {
            var outputCount = table.Outputs.Length;
            var rowCount = rules.Length;
            var result = new RowOutput[rowCount];
            if (outputCount == 0)
            {
                for (var r = 0; r < rowCount; r++) result[r] = RowOutput.Empty;
                return result;
            }

            // For Collect/Unique, EvaluateFrame executes row 1's output before row 2's condition;
            // bail out of indexed evaluation if any output expression can mutate inputs.
            var requireNonMutatingOutputs = table.HitPolicy != HitPolicy.First;
            var dynamicGetterCache = new Dictionary<string, (Func<object?[], object?>? Getter, Type ValueType)>();
            var constantCache = new Dictionary<string, (bool IsConst, object? Value, Type ValueType)>();
            var shapes = new Dictionary<OutputShapeKey, DecisionOutputShape>();

            for (var r = 0; r < rowCount; r++)
            {
                var then = rules[r].Node.Row!.Then;
                var nonEmptyCount = 0;
                for (var o = 0; o < outputCount; o++)
                {
                    if (!DecisionTableRules.IsEmpty(then[o])) nonEmptyCount++;
                }

                if (nonEmptyCount == 0)
                {
                    result[r] = RowOutput.Empty;
                    continue;
                }

                var template = new object?[outputCount];
                var activeIndices = new int[nonEmptyCount];
                var activeTypes = new Type[nonEmptyCount];
                var activePos = 0;
                List<(int Index, Func<object?[], object?> Getter)>? dynamicSlots = null;
                var compileFault = false;

                for (var o = 0; o < outputCount; o++)
                {
                    var text = then[o];
                    if (DecisionTableRules.IsEmpty(text))
                    {
                        template[o] = null;
                        continue;
                    }

                    activeIndices[activePos] = o;

                    if (isDynamicLinq && CellLiteralParser.TryParseOutputLiteral(text, out var litVal, out var litType))
                    {
                        template[o] = litVal;
                        activeTypes[activePos++] = litType;
                        continue;
                    }

                    if (constantCache.TryGetValue(text, out var cachedConst) && cachedConst.IsConst)
                    {
                        template[o] = cachedConst.Value;
                        activeTypes[activePos++] = cachedConst.ValueType;
                        continue;
                    }

                    if (dynamicGetterCache.TryGetValue(text, out var cachedGetter))
                    {
                        if (cachedGetter.Getter == null) { compileFault = true; break; }
                        activeTypes[activePos++] = cachedGetter.ValueType;
                        (dynamicSlots ??= new List<(int, Func<object?[], object?>)>()).Add((o, cachedGetter.Getter));
                        continue;
                    }

                    try
                    {
                        var expr = scope.Parse(text, null);
                        if (requireNonMutatingOutputs && !IsProvablyNonMutating(expr)) return null;
                        var exprType = expr.Type == typeof(void) ? typeof(object) : expr.Type;
                        if (IsPureConstantOutput(expr))
                        {
                            try
                            {
                                if (CellReader.TryEvaluateConstant(expr, out var folded))
                                {
                                    constantCache[text] = (true, folded, exprType);
                                    template[o] = folded;
                                    activeTypes[activePos++] = exprType;
                                    continue;
                                }
                            }
                            catch (Exception)
                            {
                                // Defer runtime evaluation errors (e.g. 1 / 0) until this row is actually matched.
                            }
                        }

                        constantCache[text] = (false, null, exprType);
                        var compiled = CompileTyped<object?>(expr, scope, options);
                        dynamicGetterCache[text] = (compiled, exprType);
                        activeTypes[activePos++] = exprType;
                        (dynamicSlots ??= new List<(int, Func<object?[], object?>)>()).Add((o, compiled));
                    }
                    catch (RuleExpressionException)
                    {
                        if (requireNonMutatingOutputs) return null;
                        dynamicGetterCache[text] = (null, typeof(object));
                        compileFault = true;
                        break;
                    }
                }

                if (compileFault)
                {
                    if (requireNonMutatingOutputs) return null;
                    result[r] = RowOutput.CompileFault;
                }
                else
                {
                    var shapeKey = new OutputShapeKey(activeIndices, activeTypes);
                    if (!shapes.TryGetValue(shapeKey, out var shape))
                    {
                        var names = new string[activeIndices.Length];
                        for (var i = 0; i < activeIndices.Length; i++) names[i] = table.Outputs[activeIndices[i]];
                        shape = new DecisionOutputShape(names, activeIndices, activeTypes);
                        shapes[shapeKey] = shape;
                    }

                    result[r] = new RowOutput(template, dynamicSlots?.ToArray(), shape);
                }
            }

            return result;
        }

        private sealed class OutputShapeKey : IEquatable<OutputShapeKey>
        {
            private readonly int[] _indices;
            private readonly Type[] _types;
            private readonly int _hash;

            public OutputShapeKey(int[] indices, Type[] types)
            {
                _indices = indices;
                _types = types;
                unchecked
                {
                    var h = 17;
                    for (var i = 0; i < indices.Length; i++) h = h * 31 + indices[i];
                    for (var i = 0; i < types.Length; i++) h = h * 31 + types[i].GetHashCode();
                    _hash = h;
                }
            }

            public bool Equals(OutputShapeKey? other)
            {
                if (other == null || _hash != other._hash || _indices.Length != other._indices.Length) return false;
                for (var i = 0; i < _indices.Length; i++)
                {
                    if (_indices[i] != other._indices[i] || _types[i] != other._types[i]) return false;
                }

                return true;
            }

            public override bool Equals(object? obj) => Equals(obj as OutputShapeKey);
            public override int GetHashCode() => _hash;
        }

        internal readonly struct BucketRef
        {
            public const int Empty = -2;
            public const int Multiple = -1;

            public readonly ulong[]? Words;
            public readonly int Offset;
            public readonly int SingleRow;

            public BucketRef(ulong[]? words, int offset, int singleRow)
            {
                Words = words;
                Offset = offset;
                SingleRow = singleRow;
            }

            public ulong GetWord(int w) => Words![Offset + w];

            public bool Contains(int row) =>
                SingleRow >= 0
                    ? SingleRow == row
                    : SingleRow == Multiple && ((Words![Offset + (row >> 6)] >> (row & 63)) & 1UL) != 0;
        }

        private sealed class RowVerifier
        {
            public static readonly RowVerifier CompileFault = new RowVerifier(null);
            private readonly (int TableCol, Func<object?[], bool> Cell)[]? _cells;

            public RowVerifier((int TableCol, Func<object?[], bool> Cell)[]? cells) => _cells = cells;

            public int FirstTableCol => _cells != null && _cells.Length > 0 ? _cells[0].TableCol : int.MaxValue;

            public bool TryEvaluate(object?[] frame, out bool passed, out Exception? error)
            {
                error = null;
                if (_cells == null)
                {
                    passed = false;
                    return false;
                }

                try
                {
                    var cells = _cells;
                    for (var i = 0; i < cells.Length; i++)
                    {
                        if (!cells[i].Cell(frame))
                        {
                            passed = false;
                            return true;
                        }
                    }

                    passed = true;
                    return true;
                }
                catch (Exception ex)
                {
                    passed = false;
                    error = ex;
                    return false;
                }
            }

            public bool TryEvaluateBefore(object?[] frame, int stopBeforeTableCol, out bool passed, out Exception? error)
            {
                error = null;
                if (_cells == null)
                {
                    passed = false;
                    return false;
                }

                try
                {
                    var cells = _cells;
                    for (var i = 0; i < cells.Length && cells[i].TableCol < stopBeforeTableCol; i++)
                    {
                        if (!cells[i].Cell(frame))
                        {
                            passed = false;
                            return true;
                        }
                    }

                    passed = true;
                    return true;
                }
                catch (Exception ex)
                {
                    passed = false;
                    error = ex;
                    return false;
                }
            }

            public bool TryEvaluateAfter(object?[] frame, int afterTableCol, out bool passed, out Exception? error)
            {
                error = null;
                if (_cells == null)
                {
                    passed = false;
                    return false;
                }

                try
                {
                    var cells = _cells;
                    for (var i = 0; i < cells.Length; i++)
                    {
                        if (cells[i].TableCol <= afterTableCol) continue;
                        if (!cells[i].Cell(frame))
                        {
                            passed = false;
                            return true;
                        }
                    }

                    passed = true;
                    return true;
                }
                catch (Exception ex)
                {
                    passed = false;
                    error = ex;
                    return false;
                }
            }
        }

        private sealed class RowOutput
        {
            public static readonly RowOutput Empty = new RowOutput(null, null, null, false);
            public static readonly RowOutput CompileFault = new RowOutput(null, null, null, true);

            private readonly object?[]? _template;
            private readonly (int Index, Func<object?[], object?> Getter)[]? _dynamic;
            private readonly bool _isCompileFault;

            public RowOutput(object?[]? template, (int Index, Func<object?[], object?> Getter)[]? dynamic, DecisionOutputShape? shape, bool isCompileFault = false)
            {
                _template = template;
                _dynamic = dynamic;
                Shape = shape;
                _isCompileFault = isCompileFault;
            }

            public DecisionOutputShape? Shape { get; }

            public bool TryEvaluate(object?[] frame, out object?[]? values, out Exception? error)
            {
                error = null;
                if (_isCompileFault)
                {
                    values = null;
                    return false;
                }

                if (_dynamic == null)
                {
                    values = _template;
                    return true;
                }

                try
                {
                    var copy = (object?[])_template!.Clone();
                    var dyn = _dynamic;
                    for (var i = 0; i < dyn.Length; i++)
                    {
                        copy[dyn[i].Index] = dyn[i].Getter(frame);
                    }

                    values = copy;
                    return true;
                }
                catch (Exception ex)
                {
                    values = null;
                    error = ex;
                    return false;
                }
            }
        }

        private abstract class IndexedColumn
        {
            protected IndexedColumn(int tableColumnIndex, ulong wildcardMask64)
            {
                TableColumnIndex = tableColumnIndex;
                WildcardMask64 = wildcardMask64;
            }

            public int TableColumnIndex { get; }
            public ulong WildcardMask64 { get; }
            public ulong[]? NonWildcardWords { get; set; }

            public abstract bool TryMatch64(object?[] frame, out ulong mask, out Exception? error);
            public abstract bool TryLookupWide(object?[] frame, out BucketRef bucket, out Exception? error);
            public abstract bool TryTestRow(object?[] frame, int row, out bool matched, out Exception? error);

            protected static int ClassifySingleRow(ulong[] words, int offset, int wordCount)
            {
                var found = BucketRef.Empty;
                for (var w = 0; w < wordCount; w++)
                {
                    var bits = words[offset + w];
                    if (bits == 0) continue;
                    if (found != BucketRef.Empty || (bits & (bits - 1)) != 0) return BucketRef.Multiple;
                    found = (w << 6) + BitOps.TrailingZeroCount(bits);
                }

                return found;
            }
        }

        private abstract class RangeIndexBase<T> : IndexedColumn where T : struct, IComparable<T>
        {
            private readonly T[] _boundaries;
            private readonly ulong[]? _masks64;
            private readonly ulong _nullMask64;
            private readonly ulong _nanMask64;
            private readonly ulong[]? _wideWords;
            private readonly int[]? _wideSingleRow;
            private readonly BucketRef _nullBucket;
            private readonly BucketRef _nanBucket;
            private readonly int _wordCount;
            private readonly bool _checkNaN;

            protected RangeIndexBase(CellExpr?[] preds, bool[] always, int rowCount, bool checkNaN, int tableCol, ulong wildcardMask64)
                : base(tableCol, wildcardMask64)
            {
                _checkNaN = checkNaN;
                _wordCount = (rowCount + 63) / 64;
                var use64 = rowCount <= 64;

                // Collect unique sorted boundaries.
                var raw = new List<object>();
                for (var r = 0; r < rowCount; r++)
                {
                    if (!always[r] && preds[r] != null) preds[r]!.CollectValues(raw);
                }

                var vals = new List<T>(raw.Count);
                for (var i = 0; i < raw.Count; i++) vals.Add((T)raw[i]);
                vals.Sort();
                var unique = 0;
                for (var i = 0; i < vals.Count; i++)
                {
                    if (unique == 0 || vals[i].CompareTo(vals[unique - 1]) != 0) vals[unique++] = vals[i];
                }

                _boundaries = new T[unique];
                for (var i = 0; i < unique; i++) _boundaries[i] = vals[i];

                var bucketCount = unique * 2 + 1;
                var enter = new List<int>?[bucketCount];
                var leave = new List<int>?[bucketCount + 1];

                if (use64)
                {
                    ulong nullMask = 0;
                    ulong nanMask = 0;
                    for (var r = 0; r < rowCount; r++)
                    {
                        var bit = 1UL << r;
                        if (always[r] || preds[r] == null || ReferenceEquals(preds[r], CellExpr.Const.True))
                        {
                            (enter[0] ??= new List<int>()).Add(r);
                            nullMask |= bit;
                            nanMask |= bit;
                            continue;
                        }

                        var rs = IndexRangeSet.EvaluateSorted(preds[r]!, _boundaries, true);
                        for (var k = 0; k < rs.Ranges.Count; k++)
                        {
                            var (start, end) = rs.Ranges[k];
                            (enter[start] ??= new List<int>()).Add(r);
                            if (end < bucketCount) (leave[end] ??= new List<int>()).Add(r);
                        }

                        if (rs.MatchesNull) nullMask |= bit;
                        if (rs.MatchesNaN) nanMask |= bit;
                    }

                    var masks64 = new ulong[bucketCount];
                    ulong active = 0;
                    for (var b = 0; b < bucketCount; b++)
                    {
                        if (enter[b] is { } en)
                        {
                            for (var i = 0; i < en.Count; i++) active |= 1UL << en[i];
                        }

                        if (leave[b] is { } lv)
                        {
                            for (var i = 0; i < lv.Count; i++) active &= ~(1UL << lv[i]);
                        }

                        masks64[b] = active;
                    }

                    _masks64 = masks64;
                    _nullMask64 = nullMask;
                    _nanMask64 = nanMask;
                }
                else
                {
                    var wc = _wordCount;
                    var nullWords = new ulong[wc];
                    var nanWords = new ulong[wc];

                    for (var r = 0; r < rowCount; r++)
                    {
                        var wIdx = r >> 6;
                        var bit = 1UL << (r & 63);
                        if (always[r] || preds[r] == null || ReferenceEquals(preds[r], CellExpr.Const.True))
                        {
                            (enter[0] ??= new List<int>()).Add(r);
                            nullWords[wIdx] |= bit;
                            nanWords[wIdx] |= bit;
                            continue;
                        }

                        var rs = IndexRangeSet.EvaluateSorted(preds[r]!, _boundaries, true);
                        for (var k = 0; k < rs.Ranges.Count; k++)
                        {
                            var (start, end) = rs.Ranges[k];
                            (enter[start] ??= new List<int>()).Add(r);
                            if (end < bucketCount) (leave[end] ??= new List<int>()).Add(r);
                        }

                        if (rs.MatchesNull) nullWords[wIdx] |= bit;
                        if (rs.MatchesNaN) nanWords[wIdx] |= bit;
                    }

                    var wideWords = new ulong[bucketCount * wc];
                    var singleRows = new int[bucketCount];
                    var active = new ulong[wc];
                    for (var b = 0; b < bucketCount; b++)
                    {
                        if (enter[b] is { } en)
                        {
                            for (var i = 0; i < en.Count; i++)
                            {
                                var r = en[i];
                                active[r >> 6] |= 1UL << (r & 63);
                            }
                        }

                        if (leave[b] is { } lv)
                        {
                            for (var i = 0; i < lv.Count; i++)
                            {
                                var r = lv[i];
                                active[r >> 6] &= ~(1UL << (r & 63));
                            }
                        }

                        var offset = b * wc;
                        Array.Copy(active, 0, wideWords, offset, wc);
                        singleRows[b] = ClassifySingleRow(wideWords, offset, wc);
                    }

                    _wideWords = wideWords;
                    _wideSingleRow = singleRows;
                    _nullBucket = new BucketRef(nullWords, 0, ClassifySingleRow(nullWords, 0, wc));
                    _nanBucket = new BucketRef(nanWords, 0, ClassifySingleRow(nanWords, 0, wc));
                }
            }

            protected ulong MatchValue64(T val)
            {
                if (_checkNaN && IsNaN(val)) return _nanMask64;
                var idx = Array.BinarySearch(_boundaries, val);
                var bucket = idx >= 0 ? (idx << 1) + 1 : (~idx) << 1;
                return _masks64![bucket];
            }

            protected ulong NullMask64 => _nullMask64;

            protected BucketRef LookupValueWide(T val)
            {
                if (_checkNaN && IsNaN(val)) return _nanBucket;
                var idx = Array.BinarySearch(_boundaries, val);
                var bucket = idx >= 0 ? (idx << 1) + 1 : (~idx) << 1;
                return new BucketRef(_wideWords, bucket * _wordCount, _wideSingleRow![bucket]);
            }

            protected BucketRef NullBucket => _nullBucket;

            protected bool TestValueRow(T val, int row)
            {
                if (_checkNaN && IsNaN(val)) return _nanBucket.Contains(row);
                var idx = Array.BinarySearch(_boundaries, val);
                var bucket = idx >= 0 ? (idx << 1) + 1 : (~idx) << 1;
                var sr = _wideSingleRow![bucket];
                if (sr >= 0) return sr == row;
                if (sr == BucketRef.Empty) return false;
                return ((_wideWords![bucket * _wordCount + (row >> 6)] >> (row & 63)) & 1UL) != 0;
            }

            private static bool IsNaN(T val)
            {
                if (typeof(T) == typeof(double)) return double.IsNaN((double)(object)val);
                if (typeof(T) == typeof(float)) return float.IsNaN((float)(object)val);
                return false;
            }
        }

        private sealed class RangeIndex<T> : RangeIndexBase<T> where T : struct, IComparable<T>
        {
            private readonly Func<object?[], T> _getter;

            public RangeIndex(Func<object?[], T> getter, CellExpr?[] preds, bool[] always, int rowCount, bool checkNaN, int tableCol, ulong wildcardMask64)
                : base(preds, always, rowCount, checkNaN, tableCol, wildcardMask64) => _getter = getter;

            public override bool TryMatch64(object?[] frame, out ulong mask, out Exception? error)
            {
                try { mask = MatchValue64(_getter(frame)); error = null; return true; }
                catch (Exception ex) { mask = 0; error = ex; return false; }
            }

            public override bool TryLookupWide(object?[] frame, out BucketRef bucket, out Exception? error)
            {
                try { bucket = LookupValueWide(_getter(frame)); error = null; return true; }
                catch (Exception ex) { bucket = default; error = ex; return false; }
            }

            public override bool TryTestRow(object?[] frame, int row, out bool matched, out Exception? error)
            {
                try { matched = TestValueRow(_getter(frame), row); error = null; return true; }
                catch (Exception ex) { matched = false; error = ex; return false; }
            }
        }

        private sealed class NullableRangeIndex<T> : RangeIndexBase<T> where T : struct, IComparable<T>
        {
            private readonly Func<object?[], T?> _getter;

            public NullableRangeIndex(Func<object?[], T?> getter, CellExpr?[] preds, bool[] always, int rowCount, bool checkNaN, int tableCol, ulong wildcardMask64)
                : base(preds, always, rowCount, checkNaN, tableCol, wildcardMask64) => _getter = getter;

            public override bool TryMatch64(object?[] frame, out ulong mask, out Exception? error)
            {
                try
                {
                    var v = _getter(frame);
                    mask = v.HasValue ? MatchValue64(v.Value) : NullMask64;
                    error = null;
                    return true;
                }
                catch (Exception ex) { mask = 0; error = ex; return false; }
            }

            public override bool TryLookupWide(object?[] frame, out BucketRef bucket, out Exception? error)
            {
                try
                {
                    var v = _getter(frame);
                    bucket = v.HasValue ? LookupValueWide(v.Value) : NullBucket;
                    error = null;
                    return true;
                }
                catch (Exception ex) { bucket = default; error = ex; return false; }
            }

            public override bool TryTestRow(object?[] frame, int row, out bool matched, out Exception? error)
            {
                try
                {
                    var v = _getter(frame);
                    matched = v.HasValue ? TestValueRow(v.Value, row) : NullBucket.Contains(row);
                    error = null;
                    return true;
                }
                catch (Exception ex) { matched = false; error = ex; return false; }
            }
        }

        private sealed class StringEqualityIndex : IndexedColumn
        {
            private readonly Func<object?[], string?> _getter;
            private readonly Dictionary<string, ulong>? _map64;
            private readonly ulong _otherMask64;
            private readonly ulong _nullMask64;
            private readonly Dictionary<string, BucketRef>? _mapWide;
            private readonly BucketRef _otherBucket;
            private readonly BucketRef _nullBucket;

            public StringEqualityIndex(Func<object?[], string?> getter, CellExpr?[] preds, bool[] always, int rowCount, int tableCol, ulong wildcardMask64)
                : base(tableCol, wildcardMask64)
            {
                _getter = getter;
                var keys = new List<string>();
                var keySet = new HashSet<string>(StringComparer.Ordinal);
                var raw = new List<object>();
                for (var r = 0; r < rowCount; r++)
                {
                    if (always[r] || preds[r] == null) continue;
                    raw.Clear();
                    preds[r]!.CollectValues(raw);
                    for (var i = 0; i < raw.Count; i++)
                    {
                        if (raw[i] is string s && keySet.Add(s)) keys.Add(s);
                    }
                }

                var use64 = rowCount <= 64;
                if (use64)
                {
                    var map = new Dictionary<string, ulong>(keys.Count, StringComparer.Ordinal);
                    for (var k = 0; k < keys.Count; k++) map[keys[k]] = 0;
                    ulong otherMask = 0;
                    ulong nullMask = 0;

                    for (var r = 0; r < rowCount; r++)
                    {
                        var bit = 1UL << r;
                        if (always[r] || preds[r] == null || ReferenceEquals(preds[r], CellExpr.Const.True))
                        {
                            for (var k = 0; k < keys.Count; k++) map[keys[k]] |= bit;
                            otherMask |= bit;
                            nullMask |= bit;
                            continue;
                        }

                        var p = preds[r]!;
                        for (var k = 0; k < keys.Count; k++)
                        {
                            if (EvalString(p, keys[k])) map[keys[k]] |= bit;
                        }

                        if (EvalStringOther(p)) otherMask |= bit;
                        if (EvalString(p, null)) nullMask |= bit;
                    }

                    _map64 = map;
                    _otherMask64 = otherMask;
                    _nullMask64 = nullMask;
                }
                else
                {
                    var wc = (rowCount + 63) / 64;
                    var perKey = new ulong[keys.Count][];
                    for (var k = 0; k < keys.Count; k++) perKey[k] = new ulong[wc];
                    var otherWords = new ulong[wc];
                    var nullWords = new ulong[wc];

                    for (var r = 0; r < rowCount; r++)
                    {
                        var wIdx = r >> 6;
                        var bit = 1UL << (r & 63);
                        if (always[r] || preds[r] == null || ReferenceEquals(preds[r], CellExpr.Const.True))
                        {
                            for (var k = 0; k < keys.Count; k++) perKey[k][wIdx] |= bit;
                            otherWords[wIdx] |= bit;
                            nullWords[wIdx] |= bit;
                            continue;
                        }

                        var p = preds[r]!;
                        for (var k = 0; k < keys.Count; k++)
                        {
                            if (EvalString(p, keys[k])) perKey[k][wIdx] |= bit;
                        }

                        if (EvalStringOther(p)) otherWords[wIdx] |= bit;
                        if (EvalString(p, null)) nullWords[wIdx] |= bit;
                    }

                    var map = new Dictionary<string, BucketRef>(keys.Count, StringComparer.Ordinal);
                    for (var k = 0; k < keys.Count; k++)
                    {
                        map[keys[k]] = new BucketRef(perKey[k], 0, ClassifySingleRow(perKey[k], 0, wc));
                    }

                    _mapWide = map;
                    _otherBucket = new BucketRef(otherWords, 0, ClassifySingleRow(otherWords, 0, wc));
                    _nullBucket = new BucketRef(nullWords, 0, ClassifySingleRow(nullWords, 0, wc));
                }
            }

            private static bool EvalString(CellExpr expr, string? val)
            {
                switch (expr)
                {
                    case CellExpr.Const c: return c.Value;
                    case CellExpr.Compare cmp:
                        var eq = string.Equals(val, cmp.Value as string, StringComparison.Ordinal);
                        return cmp.Op == ExpressionType.Equal ? eq : !eq;
                    case CellExpr.Not n: return !EvalString(n.Inner, val);
                    case CellExpr.And a: return EvalString(a.Left, val) && EvalString(a.Right, val);
                    case CellExpr.Or o: return EvalString(o.Left, val) || EvalString(o.Right, val);
                    default: return false;
                }
            }

            private static bool EvalStringOther(CellExpr expr)
            {
                // Evaluates against a non-null string guaranteed not equal to any mentioned constant.
                switch (expr)
                {
                    case CellExpr.Const c: return c.Value;
                    case CellExpr.Compare cmp:
                        return cmp.Op != ExpressionType.Equal;
                    case CellExpr.Not n: return !EvalStringOther(n.Inner);
                    case CellExpr.And a: return EvalStringOther(a.Left) && EvalStringOther(a.Right);
                    case CellExpr.Or o: return EvalStringOther(o.Left) || EvalStringOther(o.Right);
                    default: return false;
                }
            }

            public override bool TryMatch64(object?[] frame, out ulong mask, out Exception? error)
            {
                try
                {
                    var s = _getter(frame);
                    if (s == null) mask = _nullMask64;
                    else if (!_map64!.TryGetValue(s, out mask)) mask = _otherMask64;
                    error = null;
                    return true;
                }
                catch (Exception ex) { mask = 0; error = ex; return false; }
            }

            public override bool TryLookupWide(object?[] frame, out BucketRef bucket, out Exception? error)
            {
                try
                {
                    var s = _getter(frame);
                    if (s == null) bucket = _nullBucket;
                    else if (!_mapWide!.TryGetValue(s, out bucket)) bucket = _otherBucket;
                    error = null;
                    return true;
                }
                catch (Exception ex) { bucket = default; error = ex; return false; }
            }

            public override bool TryTestRow(object?[] frame, int row, out bool matched, out Exception? error)
            {
                if (!TryLookupWide(frame, out var bucket, out error)) { matched = false; return false; }
                matched = bucket.Contains(row);
                return true;
            }
        }

        private abstract class BoolIndexBase : IndexedColumn
        {
            protected readonly ulong TrueMask64;
            protected readonly ulong FalseMask64;
            protected readonly ulong NullMask64;
            protected readonly BucketRef TrueBucket;
            protected readonly BucketRef FalseBucket;
            protected readonly BucketRef NullBucket;

            protected BoolIndexBase(CellExpr?[] preds, bool[] always, int rowCount, int tableCol, ulong wildcardMask64)
                : base(tableCol, wildcardMask64)
            {
                if (rowCount <= 64)
                {
                    ulong t = 0, f = 0, n = 0;
                    for (var r = 0; r < rowCount; r++)
                    {
                        var bit = 1UL << r;
                        if (always[r] || preds[r] == null || ReferenceEquals(preds[r], CellExpr.Const.True))
                        {
                            t |= bit; f |= bit; n |= bit;
                            continue;
                        }

                        var p = preds[r]!;
                        if (EvalBool(p, true)) t |= bit;
                        if (EvalBool(p, false)) f |= bit;
                        if (EvalBool(p, null)) n |= bit;
                    }

                    TrueMask64 = t;
                    FalseMask64 = f;
                    NullMask64 = n;
                }
                else
                {
                    var wc = (rowCount + 63) / 64;
                    var tw = new ulong[wc];
                    var fw = new ulong[wc];
                    var nw = new ulong[wc];
                    for (var r = 0; r < rowCount; r++)
                    {
                        var wIdx = r >> 6;
                        var bit = 1UL << (r & 63);
                        if (always[r] || preds[r] == null || ReferenceEquals(preds[r], CellExpr.Const.True))
                        {
                            tw[wIdx] |= bit; fw[wIdx] |= bit; nw[wIdx] |= bit;
                            continue;
                        }

                        var p = preds[r]!;
                        if (EvalBool(p, true)) tw[wIdx] |= bit;
                        if (EvalBool(p, false)) fw[wIdx] |= bit;
                        if (EvalBool(p, null)) nw[wIdx] |= bit;
                    }

                    TrueBucket = new BucketRef(tw, 0, ClassifySingleRow(tw, 0, wc));
                    FalseBucket = new BucketRef(fw, 0, ClassifySingleRow(fw, 0, wc));
                    NullBucket = new BucketRef(nw, 0, ClassifySingleRow(nw, 0, wc));
                }
            }

            private static bool EvalBool(CellExpr expr, bool? val)
            {
                switch (expr)
                {
                    case CellExpr.Const c: return c.Value;
                    case CellExpr.Compare cmp:
                        var eq = Equals(val, cmp.Value);
                        return cmp.Op == ExpressionType.Equal ? eq : !eq;
                    case CellExpr.Not n: return !EvalBool(n.Inner, val);
                    case CellExpr.And a: return EvalBool(a.Left, val) && EvalBool(a.Right, val);
                    case CellExpr.Or o: return EvalBool(o.Left, val) || EvalBool(o.Right, val);
                    default: return false;
                }
            }
        }

        private sealed class BoolIndex : BoolIndexBase
        {
            private readonly Func<object?[], bool> _getter;

            public BoolIndex(Func<object?[], bool> getter, CellExpr?[] preds, bool[] always, int rowCount, int tableCol, ulong wildcardMask64)
                : base(preds, always, rowCount, tableCol, wildcardMask64) => _getter = getter;

            public override bool TryMatch64(object?[] frame, out ulong mask, out Exception? error)
            {
                try { mask = _getter(frame) ? TrueMask64 : FalseMask64; error = null; return true; }
                catch (Exception ex) { mask = 0; error = ex; return false; }
            }

            public override bool TryLookupWide(object?[] frame, out BucketRef bucket, out Exception? error)
            {
                try { bucket = _getter(frame) ? TrueBucket : FalseBucket; error = null; return true; }
                catch (Exception ex) { bucket = default; error = ex; return false; }
            }

            public override bool TryTestRow(object?[] frame, int row, out bool matched, out Exception? error)
            {
                try { matched = (_getter(frame) ? TrueBucket : FalseBucket).Contains(row); error = null; return true; }
                catch (Exception ex) { matched = false; error = ex; return false; }
            }
        }

        private sealed class NullableBoolIndex : BoolIndexBase
        {
            private readonly Func<object?[], bool?> _getter;

            public NullableBoolIndex(Func<object?[], bool?> getter, CellExpr?[] preds, bool[] always, int rowCount, int tableCol, ulong wildcardMask64)
                : base(preds, always, rowCount, tableCol, wildcardMask64) => _getter = getter;

            public override bool TryMatch64(object?[] frame, out ulong mask, out Exception? error)
            {
                try
                {
                    var v = _getter(frame);
                    mask = v.HasValue ? (v.Value ? TrueMask64 : FalseMask64) : NullMask64;
                    error = null;
                    return true;
                }
                catch (Exception ex) { mask = 0; error = ex; return false; }
            }

            public override bool TryLookupWide(object?[] frame, out BucketRef bucket, out Exception? error)
            {
                try
                {
                    var v = _getter(frame);
                    bucket = v.HasValue ? (v.Value ? TrueBucket : FalseBucket) : NullBucket;
                    error = null;
                    return true;
                }
                catch (Exception ex) { bucket = default; error = ex; return false; }
            }

            public override bool TryTestRow(object?[] frame, int row, out bool matched, out Exception? error)
            {
                try
                {
                    var v = _getter(frame);
                    matched = (v.HasValue ? (v.Value ? TrueBucket : FalseBucket) : NullBucket).Contains(row);
                    error = null;
                    return true;
                }
                catch (Exception ex) { matched = false; error = ex; return false; }
            }
        }
    }

    /// <summary>
    /// Lazily constructs a Dynamic LINQ output object directly from already-evaluated <c>object?[]</c> output values
    /// when <see cref="DecisionHit.Result"/> is accessed, avoiding re-evaluating output expressions.
    /// </summary>
    internal sealed class DecisionOutputShape
    {
        private readonly string[] _names;
        private readonly int[] _indices;
        private readonly Type[] _types;
        private Func<object?[], object>? _factory;

        public DecisionOutputShape(string[] names, int[] indices, Type[] types)
        {
            _names = names;
            _indices = indices;
            _types = types;
        }

        public object Create(object?[] outputValues)
        {
            var factory = Volatile.Read(ref _factory) ?? BuildFactory();
            return factory(outputValues);
        }

        private Func<object?[], object> BuildFactory()
        {
            var props = new DynamicProperty[_names.Length];
            for (var i = 0; i < _names.Length; i++)
            {
                props[i] = new DynamicProperty(_names[i], _types[i]);
            }

            var dynType = DynamicClassFactory.CreateType(props);
            var valuesParam = Expression.Parameter(typeof(object[]), "values");
            var bindings = new MemberBinding[_names.Length];
            for (var i = 0; i < _names.Length; i++)
            {
                var prop = dynType.GetProperty(_names[i])!;
                var elem = Expression.ArrayIndex(valuesParam, Expression.Constant(_indices[i]));
                bindings[i] = Expression.Bind(prop, Expression.Convert(elem, _types[i]));
            }

            var body = Expression.Convert(Expression.MemberInit(Expression.New(dynType), bindings), typeof(object));
            var created = Expression.Lambda<Func<object?[], object>>(body, valuesParam).Compile();
            return Interlocked.CompareExchange(ref _factory, created, null) ?? created;
        }
    }
}
