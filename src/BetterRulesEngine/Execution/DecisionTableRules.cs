using System;
using System.Collections.Generic;
using System.Text;

namespace BetterRulesEngine
{
    /// <summary>A validated snapshot of a decision table's columns.</summary>
    internal sealed class TableNode
    {
        private readonly Dictionary<string, int>? _outputLookup;

        public TableNode(HitPolicy hitPolicy, string[] inputs, string[] outputs)
        {
            HitPolicy = hitPolicy;
            Inputs = inputs;
            Outputs = outputs;
            if (outputs.Length > 8)
            {
                _outputLookup = new Dictionary<string, int>(outputs.Length, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < outputs.Length; i++) _outputLookup[outputs[i]] = i;
            }
        }

        public HitPolicy HitPolicy { get; }
        public string[] Inputs { get; }
        public string[] Outputs { get; }

        public int FindOutput(string name)
        {
            if (_outputLookup != null) return _outputLookup.TryGetValue(name, out var idx) ? idx : -1;
            var outputs = Outputs;
            for (var i = 0; i < outputs.Length; i++)
            {
                if (ReferenceEquals(outputs[i], name) || string.Equals(outputs[i], name, StringComparison.OrdinalIgnoreCase)) return i;
            }

            return -1;
        }
    }

    /// <summary>The cells a row's rule was made from, to report errors by cell.</summary>
    internal sealed class RowNode
    {
        internal DecisionHit.OutputAccessor? LastOutputAccessor;

        public RowNode(TableNode table, int number, string name, string[] when, string?[] conditions, string[] then)
        {
            Table = table;
            Number = number;
            Name = name;
            When = when;
            Conditions = conditions;
            Then = then;
        }

        public TableNode Table { get; }
        public int Number { get; }
        public string Name { get; }
        public string[] When { get; }

        /// <summary>The condition of each cell, or null if it matches anything.</summary>
        public string?[] Conditions { get; }

        public string[] Then { get; }

        /// <summary>The errors of the cells that do not parse on their own, skipping input columns that are invalid.</summary>
        public List<DecisionCellException> FindCellErrors(ExpressionScope scope, bool outputs, ICollection<int>? invalidInputs)
        {
            var errors = new List<DecisionCellException>();
            var count = outputs ? Then.Length : When.Length;
            for (var i = 0; i < count; i++)
            {
                var text = outputs ? Then[i] : Conditions[i];
                if (text == null || DecisionTableRules.IsEmpty(text) || !outputs && invalidInputs?.Contains(i) == true) continue;
                try
                {
                    scope.Parse(text, outputs ? null : typeof(bool));
                }
                catch (RuleExpressionException ex)
                {
                    var column = outputs ? Table.Outputs[i] : Table.Inputs[i];
                    errors.Add(DecisionTableRules.CellError(Name, Number, column, outputs, outputs ? Then[i] : When[i], ex));
                }
            }

            return errors;
        }

        /// <summary>The cell that fails with <paramref name="error"/> when the cells are evaluated in turn, or null.</summary>
        public DecisionCellException? FindFailedCell(ExpressionScope scope, object?[] frame, bool outputs, Exception error)
        {
            var count = outputs ? Then.Length : When.Length;
            for (var i = 0; i < count; i++)
            {
                var text = outputs ? Then[i] : Conditions[i];
                if (text == null || DecisionTableRules.IsEmpty(text)) continue;
                var run = outputs ? scope.GetLateScope<object?>(text, frame).Trace<object?>(text, frame) : scope.Trace<bool>(text, frame);
                if (run == null) return null;
                if (run.Error == null)
                {
                    if (!outputs && !Equals(run.Value, true)) return null; // the row would have ended here
                    continue;
                }

                if (!run.Repeats(error)) return null;
                return DecisionTableRules.CellFailure(this, i, outputs, error, run.Failure);
            }

            return null;
        }
    }

    /// <summary>Evaluates a row's cells one at a time, to say which of them decide its outcome.</summary>
    internal static class RowExplainer
    {
        public static RowExplanation Unreached(this RowNode row)
        {
            var cells = new CellExplanation[row.When.Length];
            for (var i = 0; i < cells.Length; i++) cells[i] = Cell(row, i, MatchStatus.NotEvaluated);
            return new RowExplanation(row.Name, row.Number, MatchStatus.NotEvaluated, cells);
        }

        public static RowExplanation Explain(this RowNode row, ExpressionScope scope, object?[] frame)
        {
            var count = row.When.Length;
            var cells = new CellExplanation?[count];
            var conditions = row.Conditions;
            var status = MatchStatus.Matched;
            var explainErrors = scope.ExplainErrors;
            var usesDefaultCompiler = scope.UsesDefaultCompiler;
            var pureMask = 0UL;
            bool[]? pureFlags = count > 64 ? new bool[count] : null;

            // A row is compiled as a whole, so an invalid cell counts even if one before it does not match.
            for (var i = 0; i < count; i++)
            {
                var condition = conditions[i];
                if (condition == null) continue;
                RuleExpressionException? error;
                var isPure = false;
                if (usesDefaultCompiler)
                {
                    error = scope.CheckCondition(condition, out isPure);
                }
                else
                {
                    error = scope.Check<bool>(condition);
                }

                if (error != null)
                {
                    cells[i] = Cell(row, i, MatchStatus.Faulted, DecisionTableRules.CellError(row.Name, row.Number, row.Table.Inputs[i], false, row.When[i], error));
                    status = MatchStatus.Faulted;
                }
                else if (isPure)
                {
                    if (pureFlags != null) pureFlags[i] = true;
                    else pureMask |= 1UL << i;
                }
            }

            for (var i = 0; i < count; i++)
            {
                if (cells[i] != null) continue;
                if (status != MatchStatus.Matched)
                {
                    cells[i] = Cell(row, i, MatchStatus.NotEvaluated);
                    continue;
                }

                var isPure = pureFlags != null ? pureFlags[i] : ((pureMask >> i) & 1UL) != 0;
                cells[i] = Evaluate(row, i, scope, frame, explainErrors, isPure);
                status = cells[i]!.Status;
            }

            return new RowExplanation(row.Name, row.Number, status, cells!);
        }

        private static CellExplanation Evaluate(RowNode row, int index, ExpressionScope scope, object?[] frame, bool explainErrors, bool isPure)
        {
            var condition = row.Conditions[index];
            if (condition == null) return Cell(row, index, MatchStatus.Matched);

            // Fast path: run the compiled condition delegate directly (avoids TracedExpression compilation on success).
            // For impure expressions with ExplainErrors=true (e.g. side-effecting calls.Fail()), trace directly on the
            // single run so a failing cell still executes once and is explained.
            if (!explainErrors || isPure)
            {
                try
                {
                    var compiled = scope.Conditions.Get(scope, condition);
                    return Cell(row, index, compiled(frame) ? MatchStatus.Matched : MatchStatus.NotMatched);
                }
                catch (RuleExpressionException ex)
                {
                    return Cell(row, index, MatchStatus.Faulted,
                        DecisionTableRules.CellError(row.Name, row.Number, row.Table.Inputs[index], false, row.When[index], ex));
                }
                catch (Exception ex)
                {
                    ExpressionFailure? failure = null;
                    if (explainErrors && TracedExpression.IsWorthRepeating(ex))
                    {
                        var traced = scope.Trace<bool>(condition, frame);
                        if (traced != null && traced.Repeats(ex)) failure = traced.Failure;
                    }

                    return Cell(row, index, MatchStatus.Faulted, DecisionTableRules.CellFailure(row, index, false, ex, failure));
                }
            }

            TraceRun run;
            try
            {
                run = scope.Trace<bool>(condition, frame) ?? RunUntraced();
            }
            catch (RuleExpressionException ex)
            {
                return Cell(row, index, MatchStatus.Faulted,
                    DecisionTableRules.CellError(row.Name, row.Number, row.Table.Inputs[index], false, row.When[index], ex));
            }

            if (run.Error == null) return Cell(row, index, Equals(run.Value, true) ? MatchStatus.Matched : MatchStatus.NotMatched);
            return run.Error is RuleExpressionException compileEx
                ? Cell(row, index, MatchStatus.Faulted,
                    DecisionTableRules.CellError(row.Name, row.Number, row.Table.Inputs[index], false, row.When[index], compileEx))
                : Cell(row, index, MatchStatus.Faulted, DecisionTableRules.CellFailure(row, index, false, run.Error, run.Failure));

            TraceRun RunUntraced()
            {
                try
                {
                    var compiled = scope.Conditions.Get(scope, condition);
                    return new TraceRun(compiled(frame), null, null);
                }
                catch (Exception ex)
                {
                    return new TraceRun(null, ex, null);
                }
            }
        }

        private static CellExplanation Cell(RowNode row, int index, MatchStatus status, DecisionCellException? error = null) =>
            new CellExplanation(row.Table.Inputs[index], row.When[index], status, error);
    }

    /// <summary>Turns the rows of a decision table into rules.</summary>
    internal static class DecisionTableRules
    {
        public static bool IsEmpty(string? cell)
        {
            if (cell == null) return true;
            var start = 0;
            var end = cell.Length - 1;
            while (start <= end && char.IsWhiteSpace(cell[start])) start++;
            if (start > end) return true;
            while (end > start && char.IsWhiteSpace(cell[end])) end--;
            return start == end && cell[start] == '-';
        }

        /// <summary>The rules for the rows, adding any structural problem to <paramref name="errors"/>.</summary>
        public static (TableNode Table, List<Rule> Rules, List<RowNode> Rows) Create(DecisionTable table, List<string> errors)
        {
            var rawInputs = table.Inputs;
            var inputs = rawInputs == null || rawInputs.Count == 0 ? Array.Empty<string>() : new string[rawInputs.Count];
            for (var i = 0; i < inputs.Length; i++) inputs[i] = rawInputs![i]?.Trim() ?? "";

            var rawOutputs = table.Outputs;
            var outputs = rawOutputs == null || rawOutputs.Count == 0 ? Array.Empty<string>() : new string[rawOutputs.Count];
            for (var i = 0; i < outputs.Length; i++) outputs[i] = rawOutputs![i]?.Trim() ?? "";

            var node = new TableNode(table.HitPolicy, inputs, outputs);
            if (table.HitPolicy != HitPolicy.First && table.HitPolicy != HitPolicy.Collect && table.HitPolicy != HitPolicy.Unique)
            {
                errors.Add($"HitPolicy `{table.HitPolicy}` is not supported; use First, Collect or Unique.");
            }

            for (var i = 0; i < inputs.Length; i++)
            {
                if (inputs[i].Length == 0) errors.Add($"Input {i + 1} of the decision table is empty.");
            }

            for (var i = 0; i < outputs.Length; i++)
            {
                if (!IsValidIdentifier(outputs[i]))
                {
                    errors.Add($"Output `{outputs[i]}` of the decision table is not a valid name; use letters, digits and _.");
                }
            }

            if (outputs.Length > 1)
            {
                var firstSeen = new Dictionary<string, string>(outputs.Length, StringComparer.OrdinalIgnoreCase);
                HashSet<string>? reported = null;
                for (var i = 0; i < outputs.Length; i++)
                {
                    var o = outputs[i];
                    if (firstSeen.TryGetValue(o, out var first))
                    {
                        reported ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (reported.Add(first)) errors.Add($"Output `{first}` of the decision table is used more than once.");
                    }
                    else
                    {
                        firstSeen[o] = o;
                    }
                }
            }

            var rows = table.Rows;
            if (rows == null || rows.Count == 0) errors.Add("The decision table has no rows.");
            var rowCount = rows?.Count ?? 0;
            var rules = new List<Rule>(rowCount);
            var rowNodes = new List<RowNode>(rowCount);
            var sb = new StringBuilder();
            for (var r = 0; r < rowCount; r++)
            {
                var row = rows![r];
                var number = r + 1;
                if (row == null)
                {
                    errors.Add($"Row {number} of the decision table is null.");
                    continue;
                }

                var isDefaultName = string.IsNullOrWhiteSpace(row.Name);
                var name = isDefaultName ? $"Row {number}" : row.Name!;
                var rawWhen = row.When;
                var when = rawWhen == null || rawWhen.Count == 0 ? Array.Empty<string>() : new string[rawWhen.Count];
                for (var i = 0; i < when.Length; i++) when[i] = rawWhen![i] ?? "";

                var rawThen = row.Then;
                var then = rawThen == null || rawThen.Count == 0 ? Array.Empty<string>() : new string[rawThen.Count];
                for (var i = 0; i < then.Length; i++) then[i] = rawThen![i] ?? "";

                string? label = null;
                if (when.Length != inputs.Length)
                {
                    label ??= isDefaultName ? name : Label(name, number);
                    errors.Add($"{label} has {when.Length} conditions (When) for {inputs.Length} inputs.");
                }

                if (then.Length != outputs.Length)
                {
                    label ??= isDefaultName ? name : Label(name, number);
                    errors.Add($"{label} has {then.Length} values (Then) for {outputs.Length} outputs.");
                }

                if (when.Length != inputs.Length || then.Length != outputs.Length) continue;

                var conditions = new string?[when.Length];
                sb.Clear();
                for (var c = 0; c < when.Length; c++)
                {
                    var cond = ToCondition(inputs[c], when[c], out var problem);
                    conditions[c] = cond;
                    if (problem != null)
                    {
                        label ??= isDefaultName ? name : Label(name, number);
                        errors.Add($"{label}, input `{inputs[c]}`, cell `{when[c]}`: {problem}");
                    }

                    if (cond != null)
                    {
                        if (sb.Length > 0) sb.Append(" && ");
                        sb.Append('(').Append(cond).Append(')');
                    }
                }

                var condition = sb.Length == 0 ? "true" : sb.ToString();

                string? outputExpr = null;
                sb.Clear();
                for (var i = 0; i < outputs.Length; i++)
                {
                    if (IsEmpty(then[i])) continue;
                    if (sb.Length == 0) sb.Append("new(");
                    else sb.Append(", ");
                    sb.Append('(').Append(then[i].Trim()).Append(") as ").Append(outputs[i]);
                }

                if (sb.Length > 0)
                {
                    sb.Append(')');
                    outputExpr = sb.ToString();
                }

                rules.Add(new Rule(name, condition) { Output = outputExpr });
                rowNodes.Add(new RowNode(node, number, name, when, conditions, then));
            }

            return (node, rules, rowNodes);
        }

        public static string Label(string name, int number) => name == $"Row {number}" ? name : $"Row {number} `{name}`";

        public static string CellLabel(string rowName, int rowNumber, string column, bool isOutput, string? cell) =>
            $"{Label(rowName, rowNumber)}, {(isOutput ? "output" : "input")} `{column}`, cell `{cell}`";

        public static DecisionCellException CellError(string? rowName, int? rowNumber, string column, bool isOutput, string? cell,
            RuleExpressionException error)
        {
            var where = rowNumber == null
                ? $"Input `{column}`"
                : CellLabel(rowName!, rowNumber.Value, column, isOutput, cell);
            var cause = (error.InnerException?.Message ?? error.Message).TrimEnd();
            if (!cause.EndsWith(".", StringComparison.Ordinal)) cause += ".";
            var suggestion = error.Suggestion == null ? "" : $" Did you mean `{error.Suggestion}`?";
            if (error.Hint != null) suggestion += " " + error.Hint;
            return new DecisionCellException($"{where}: {cause}{suggestion}", rowName, rowNumber, column, isOutput, cell, error);
        }

        public static DecisionCellException CellFailure(RowNode row, int index, bool isOutput, Exception error, ExpressionFailure? failure)
        {
            var column = isOutput ? row.Table.Outputs[index] : row.Table.Inputs[index];
            var cell = isOutput ? row.Then[index] : row.When[index];
            return new DecisionCellException($"{CellLabel(row.Name, row.Number, column, isOutput, cell)}: {failure?.Message ?? error.Message}",
                row.Name, row.Number, column, isOutput, cell, error) { Failure = failure };
        }

        /// <summary>The condition a cell stands for, or null if it matches anything.</summary>
        public static string? ToCondition(string column, string cell, out string? problem)
        {
            problem = null;
            if (IsEmpty(cell)) return null;
            cell = cell.Trim();
            var subject = $"({column})";
            var replaced = ReplacePlaceholder(cell, subject);
            if (replaced != null) return replaced;

            if (cell.IndexOf(',') < 0) return Single(subject, cell);
            var items = Split(cell, ",");
            if (items.Count == 1) return Single(subject, cell);
            for (var i = 0; i < items.Count; i++)
            {
                if (IsEmpty(items[i]))
                {
                    problem = "An item of the list is empty.";
                    return "false";
                }
            }

            var sb = new StringBuilder();
            for (var i = 0; i < items.Count; i++)
            {
                if (i > 0) sb.Append(" || ");
                sb.Append('(').Append(Single(subject, items[i])).Append(')');
            }

            return sb.ToString();
        }

        internal static bool MatchComparisonPrefix(string cell, out string op, out int length)
        {
            if (cell.Length > 0)
            {
                switch (cell[0])
                {
                    case '>':
                        if (cell.Length > 1 && cell[1] == '=') { op = ">="; length = 2; return true; }
                        op = ">"; length = 1; return true;
                    case '<':
                        if (cell.Length > 1 && cell[1] == '=') { op = "<="; length = 2; return true; }
                        if (cell.Length > 1 && cell[1] == '>') { op = "<>"; length = 2; return true; }
                        op = "<"; length = 1; return true;
                    case '=':
                        if (cell.Length > 1 && cell[1] == '=') { op = "=="; length = 2; return true; }
                        op = "="; length = 1; return true;
                    case '!':
                        if (cell.Length > 1 && cell[1] == '=') { op = "!="; length = 2; return true; }
                        break;
                }
            }

            op = "";
            length = 0;
            return false;
        }

        private static bool IsValidIdentifier(string s)
        {
            if (s.Length == 0) return false;
            var c0 = s[0];
            if (!((c0 >= 'A' && c0 <= 'Z') || (c0 >= 'a' && c0 <= 'z') || c0 == '_')) return false;
            for (var i = 1; i < s.Length; i++)
            {
                var c = s[i];
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')) return false;
            }

            return true;
        }

        private static string Single(string subject, string cell)
        {
            if (MatchComparisonPrefix(cell, out var op, out var opLen))
            {
                return $"{subject} {op} ({cell.Substring(opLen).Trim()})";
            }

            if (cell.Length >= 4 && (cell[0] == '[' || cell[0] == '(') && (cell[cell.Length - 1] == ']' || cell[cell.Length - 1] == ')'))
            {
                var inner = cell.Substring(1, cell.Length - 2);
                if (inner.IndexOf("..", StringComparison.Ordinal) >= 0)
                {
                    var bounds = Split(inner, "..");
                    if (bounds.Count == 2 && bounds[0].Length > 0 && bounds[1].Length > 0)
                    {
                        return $"{subject} {(cell[0] == '[' ? ">=" : ">")} ({bounds[0]}) && " +
                               $"{subject} {(cell[cell.Length - 1] == ']' ? "<=" : "<")} ({bounds[1]})";
                    }
                }
            }

            return $"{subject} == ({cell})";
        }

        /// <summary>
        /// Replaces each <c>_</c> that stands alone outside of text with the column. Returns null if there is none.
        /// </summary>
        internal static bool HasStandalonePlaceholder(string cell)
        {
            if (cell.IndexOf('_') < 0) return false;
            char? quote = null;
            for (var i = 0; i < cell.Length; i++)
            {
                var c = cell[i];
                if (quote != null)
                {
                    if (c == '\\') i++;
                    else if (c == quote) quote = null;
                    continue;
                }

                if (c == '"' || c == '\'') { quote = c; continue; }
                if (c == '_' && (i == 0 || (!IsWordChar(cell[i - 1]) && cell[i - 1] != '.')) && (i + 1 >= cell.Length || !IsWordChar(cell[i + 1])))
                {
                    return true;
                }
            }

            return false;
        }

        private static string? ReplacePlaceholder(string cell, string subject)
        {
            if (cell.IndexOf('_') < 0) return null;
            StringBuilder? result = null;
            var last = 0;
            char? quote = null;
            for (var i = 0; i < cell.Length; i++)
            {
                var c = cell[i];
                if (quote != null)
                {
                    if (c == '\\') i++;
                    else if (c == quote) quote = null;
                    continue;
                }

                if (c == '"' || c == '\'') { quote = c; continue; }
                if (c != '_' || (i > 0 && (IsWordChar(cell[i - 1]) || cell[i - 1] == '.')) || (i + 1 < cell.Length && IsWordChar(cell[i + 1]))) continue;
                result ??= new StringBuilder(cell.Length + subject.Length);
                result.Append(cell, last, i - last).Append(subject);
                last = i + 1;
            }

            return result?.Append(cell, last, cell.Length - last).ToString();
        }

        /// <summary>Splits outside of text and brackets. A range such as [1..10) counts as balanced.</summary>
        internal static List<string> Split(string text, string separator)
        {
            var parts = new List<string>();
            if (text.IndexOf(separator, StringComparison.Ordinal) < 0)
            {
                parts.Add(text.Trim());
                return parts;
            }

            var start = 0;
            var skipTo = 0;
            var depth = 0;
            char? quote = null;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (quote != null)
                {
                    if (c == '\\') i++;
                    else if (c == quote) quote = null;
                    continue;
                }

                if (c == '"' || c == '\'') { quote = c; continue; }
                if (c == ')' || c == ']' || c == '}') depth--;
                if (i >= skipTo && depth == 0 && string.CompareOrdinal(text, i, separator, 0, separator.Length) == 0)
                {
                    parts.Add(text.Substring(start, i - start).Trim());
                    start = skipTo = i + separator.Length;
                }

                if (c == '(' || c == '[' || c == '{') depth++;
            }

            parts.Add(text.Substring(start).Trim());
            return parts;
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@';
    }
}
