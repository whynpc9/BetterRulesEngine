using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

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
        public static RowExplanation Unreached(this RowNode row) =>
            new RowExplanation(row.Name, row.Number, MatchStatus.NotEvaluated, row.When.Select((_, i) => Cell(row, i, MatchStatus.NotEvaluated)).ToArray());

        public static RowExplanation Explain(this RowNode row, ExpressionScope scope, object?[] frame)
        {
            var cells = new CellExplanation?[row.When.Length];
            var status = MatchStatus.Matched;

            // A row is compiled as a whole, so an invalid cell counts even if one before it does not match.
            for (var i = 0; i < cells.Length; i++)
            {
                if (row.Conditions[i] == null || !(scope.Check<bool>(row.Conditions[i]!) is { } error)) continue;
                cells[i] = Cell(row, i, MatchStatus.Faulted, DecisionTableRules.CellError(row.Name, row.Number, row.Table.Inputs[i], false, row.When[i], error));
                status = MatchStatus.Faulted;
            }

            for (var i = 0; i < cells.Length; i++)
            {
                if (cells[i] != null) continue;
                if (status != MatchStatus.Matched)
                {
                    cells[i] = Cell(row, i, MatchStatus.NotEvaluated);
                    continue;
                }

                cells[i] = Evaluate(row, i, scope, frame);
                status = cells[i]!.Status;
            }

            return new RowExplanation(row.Name, row.Number, status, cells!);
        }

        private static CellExplanation Evaluate(RowNode row, int index, ExpressionScope scope, object?[] frame)
        {
            var condition = row.Conditions[index];
            if (condition == null) return Cell(row, index, MatchStatus.Matched);
            var run = scope.Trace<bool>(condition, frame) ?? RunUntraced();
            if (run.Error == null) return Cell(row, index, Equals(run.Value, true) ? MatchStatus.Matched : MatchStatus.NotMatched);
            return Cell(row, index, MatchStatus.Faulted, DecisionTableRules.CellFailure(row, index, false, run.Error, run.Failure));

            TraceRun RunUntraced()
            {
                var compiled = scope.Conditions.Get(scope, condition);
                try
                {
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
        private static readonly Regex Comparison = new Regex(@"^(>=|<=|==|!=|<>|=|>|<)", RegexOptions.CultureInvariant);
        private static readonly Regex Identifier = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant);

        public static bool IsEmpty(string? cell) => string.IsNullOrWhiteSpace(cell) || cell!.Trim() == "-";

        /// <summary>The rules for the rows, adding any structural problem to <paramref name="errors"/>.</summary>
        public static (TableNode Table, List<Rule> Rules, List<RowNode> Rows) Create(DecisionTable table, List<string> errors)
        {
            var inputs = (table.Inputs ?? new List<string>()).Select(i => i?.Trim() ?? "").ToArray();
            var outputs = (table.Outputs ?? new List<string>()).Select(o => o?.Trim() ?? "").ToArray();
            var node = new TableNode(table.HitPolicy, inputs, outputs);
            if (table.HitPolicy != HitPolicy.First && table.HitPolicy != HitPolicy.Collect && table.HitPolicy != HitPolicy.Unique)
            {
                errors.Add($"HitPolicy `{table.HitPolicy}` is not supported; use First, Collect or Unique.");
            }


            for (var i = 0; i < inputs.Length; i++)
            {
                if (inputs[i].Length == 0) errors.Add($"Input {i + 1} of the decision table is empty.");
            }

            foreach (var output in outputs.Where(o => !Identifier.IsMatch(o)))
            {
                errors.Add($"Output `{output}` of the decision table is not a valid name; use letters, digits and _.");
            }

            foreach (var name in outputs.GroupBy(o => o, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key))
            {
                errors.Add($"Output `{name}` of the decision table is used more than once.");
            }

            var rows = table.Rows ?? new List<DecisionRow>();
            if (rows.Count == 0) errors.Add("The decision table has no rows.");
            var rules = new List<Rule>();
            var rowNodes = new List<RowNode>();
            for (var r = 0; r < rows.Count; r++)
            {
                var row = rows[r];
                var number = r + 1;
                if (row == null)
                {
                    errors.Add($"Row {number} of the decision table is null.");
                    continue;
                }

                var name = string.IsNullOrWhiteSpace(row.Name) ? $"Row {number}" : row.Name!;
                var when = (row.When ?? new List<string>()).Select(c => c ?? "").ToArray();
                var then = (row.Then ?? new List<string>()).Select(c => c ?? "").ToArray();
                var label = Label(name, number);
                if (when.Length != inputs.Length) errors.Add($"{label} has {when.Length} conditions (When) for {inputs.Length} inputs.");
                if (then.Length != outputs.Length) errors.Add($"{label} has {then.Length} values (Then) for {outputs.Length} outputs.");
                if (when.Length != inputs.Length || then.Length != outputs.Length) continue;

                var conditions = new string?[when.Length];
                for (var c = 0; c < when.Length; c++)
                {
                    conditions[c] = ToCondition(inputs[c], when[c], out var problem);
                    if (problem != null) errors.Add($"{label}, input `{inputs[c]}`, cell `{when[c]}`: {problem}");
                }

                var condition = string.Join(" && ", conditions.Where(c => c != null).Select(c => $"({c})"));
                var values = outputs.Select((o, i) => (Name: o, Value: then[i])).Where(v => !IsEmpty(v.Value)).ToList();
                rules.Add(new Rule(name, condition.Length == 0 ? "true" : condition)
                {
                    Output = values.Count == 0 ? null : $"new({string.Join(", ", values.Select(v => $"({v.Value.Trim()}) as {v.Name}"))})",
                });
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

            var items = Split(cell, ",");
            if (items.Count == 1) return Single(subject, cell);
            if (items.Any(IsEmpty))
            {
                problem = "An item of the list is empty.";
                return "false";
            }

            return string.Join(" || ", items.Select(i => $"({Single(subject, i)})"));
        }

        private static string Single(string subject, string cell)
        {
            var comparison = Comparison.Match(cell);
            if (comparison.Success) return $"{subject} {comparison.Value} ({cell.Substring(comparison.Length).Trim()})";
            if ((cell[0] == '[' || cell[0] == '(') && (cell[cell.Length - 1] == ']' || cell[cell.Length - 1] == ')'))
            {
                var bounds = Split(cell.Substring(1, cell.Length - 2), "..");
                if (bounds.Count == 2 && bounds.All(b => b.Length > 0))
                {
                    return $"{subject} {(cell[0] == '[' ? ">=" : ">")} ({bounds[0]}) && " +
                           $"{subject} {(cell[cell.Length - 1] == ']' ? "<=" : "<")} ({bounds[1]})";
                }
            }

            return $"{subject} == ({cell})";
        }

        /// <summary>
        /// Replaces each <c>_</c> that stands alone outside of text with the column. Returns null if there is none.
        /// </summary>
        private static string? ReplacePlaceholder(string cell, string subject)
        {
            StringBuilder? result = null;
            var last = 0;
            Scan(cell, (i, depth) =>
            {
                if (cell[i] != '_' || i > 0 && (IsWordChar(cell[i - 1]) || cell[i - 1] == '.') || i + 1 < cell.Length && IsWordChar(cell[i + 1])) return;
                result ??= new StringBuilder();
                result.Append(cell, last, i - last).Append(subject);
                last = i + 1;
            });
            return result?.Append(cell, last, cell.Length - last).ToString();
        }

        /// <summary>Splits outside of text and brackets. A range such as [1..10) counts as balanced.</summary>
        private static List<string> Split(string text, string separator)
        {
            var parts = new List<string>();
            var start = 0;
            var skipTo = 0;
            Scan(text, (i, depth) =>
            {
                if (i < skipTo || depth != 0 || string.CompareOrdinal(text, i, separator, 0, separator.Length) != 0) return;
                parts.Add(text.Substring(start, i - start).Trim());
                start = skipTo = i + separator.Length;
            });
            parts.Add(text.Substring(start).Trim());
            return parts;
        }

        /// <summary>Calls <paramref name="visit"/> for each character outside of text and char literals, with the bracket depth.</summary>
        private static void Scan(string text, Action<int, int> visit)
        {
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

                if (c == '"' || c == '\'')
                {
                    quote = c;
                    continue;
                }

                if (c == ')' || c == ']' || c == '}') depth--;
                visit(i, depth);
                if (c == '(' || c == '[' || c == '{') depth++;
            }
        }

        private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '@';
    }
}
