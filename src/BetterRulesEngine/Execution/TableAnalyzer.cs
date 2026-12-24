using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;

namespace BetterRulesEngine
{
    /// <summary>
    /// Finds rows that overlap or are never reached, and values without a row. For each column it chooses values to stand for
    /// all others (see <see cref="ColumnValues"/>), and lets the compiled cells themselves say which of them they match. What
    /// remains is to combine the columns, for which only the sets of rows that match each value are needed.
    /// <para>
    /// A row with a cell that cannot be analyzed is taken to match nothing or everything, whichever makes a finding harder
    /// to reach, so that all that is reported is certain.
    /// </para>
    /// </summary>
    internal sealed class TableAnalyzer
    {
        private const int MaxFindings = 100; // of a kind
        private const long MaxWork = 50_000_000; // steps of well below a microsecond, for each kind
        private const long MaxCells = 20_000_000; // conditions evaluated for a column

        private readonly RowNode[] _rows;
        private readonly HitPolicy _hitPolicy;
        private readonly AnalyzedColumn[] _columns;
        private readonly List<TableFinding> _findings = new List<TableFinding>();
        private readonly List<TableFinding> _inconclusive = new List<TableFinding>();
        private readonly HashSet<int> _unreachable = new HashSet<int>();

        private TableAnalyzer(RowNode[] rows, HitPolicy hitPolicy, AnalyzedColumn[] columns)
        {
            _rows = rows;
            _hitPolicy = hitPolicy;
            _columns = columns;
        }

        /// <param name="scope">The names the table's cells can see.</param>
        /// <param name="options">The engine's options.</param>
        /// <param name="table">The table.</param>
        /// <param name="rows">Its rows.</param>
        /// <param name="domains">By input column, a cell that matches the values it can have.</param>
        /// <exception cref="ArgumentException">A domain is invalid.</exception>
        public static TableAnalysis Analyze(ExpressionScope scope, RuleEngineOptions options, TableNode table, RowNode[] rows,
            IReadOnlyDictionary<string, string>? domains)
        {
            var byText = new Dictionary<string, string>();
            foreach (var domain in domains ?? new Dictionary<string, string>())
            {
                var text = domain.Key.Trim();
                if (!table.Inputs.Contains(text))
                {
                    throw new ArgumentException($"The decision table has no input `{text}`. Inputs: {string.Join(", ", table.Inputs)}.", nameof(domains));
                }

                byText[text] = domain.Value;
            }

            // An input that is used for two columns has the same value in both, even if it is not written in the same way.
            var columns = table.Inputs.Select((text, index) => (text, index)).GroupBy(c => Identify(c.text), c => c.index).Select(g =>
            {
                var cells = g.Select(i => table.Inputs[i]).Distinct().Where(byText.ContainsKey).Select(t => byText[t]).ToArray();
                return new AnalyzedColumn(scope, options, table.Inputs[g.First()], rows, g.ToArray(), cells);
            }).ToArray();
            var analyzer = new TableAnalyzer(rows, table.HitPolicy, columns);
            return new TableAnalysis(analyzer.Run());

            string Identify(string text)
            {
                try
                {
                    var input = scope.Parse(text, null);
                    return $"{input.Type}: {input}";
                }
                catch (RuleExpressionException)
                {
                    return text;
                }
            }
        }

        private List<TableFinding> Run()
        {
            foreach (var column in _columns)
            {
                if (column.Problem != null) _inconclusive.Add(column.Problem);
            }

            FindUnreachable();
            if (_hitPolicy != HitPolicy.Collect) FindOverlaps();
            FindGaps();
            return _findings.Concat(_inconclusive).ToList();
        }

        private void FindUnreachable()
        {
            var work = MaxWork;
            var count = 0;
            var above = new RowSet(_rows.Length);
            for (var r = 0; r < _rows.Length; r++)
            {
                if (count == MaxFindings)
                {
                    AddIncomplete(false, "rows that are never reached");
                    return;
                }

                // The values the row can match.
                var region = _columns.Select(c => c.GetValues(r, c.Upper)).ToArray();
                string? reason = null;
                if (region.Any(v => v.Length == 0))
                {
                    reason = "never matches, as its conditions contradict each other or do not allow any value the input can have";
                }
                else if (_hitPolicy == HitPolicy.First)
                {
                    var search = new Search(_columns, _rows.Length, c => c.Lower, region, work);
                    var isCovered = search.IsCovered(above, _ => false);
                    work = search.Work;
                    if (work < 0)
                    {
                        AddIncomplete(true, "rows that are never reached");
                        return;
                    }

                    if (isCovered)
                    {
                        var first = search.FindCovering(above);
                        reason = first < 0
                            ? "is never reached, as the rows above it already match everything it does"
                            : $"is never reached, as {Label(first)} already matches everything it does";
                    }

                    above.Add(r);
                }

                if (reason == null) continue;
                count++;
                _unreachable.Add(r);
                _findings.Add(new TableFinding(TableFindingKind.Unreachable, $"{Label(r)} {reason}.", new[] { _rows[r].Number }));
            }
        }

        private void FindOverlaps()
        {
            var work = MaxWork;
            var count = 0;
            var above = new RowSet(_rows.Length);
            for (var r = 0; r < _rows.Length; r++)
            {
                var both = above.Clone();
                above.Add(r);
                if (_unreachable.Contains(r)) continue;
                foreach (var column in _columns)
                {
                    var any = new RowSet(_rows.Length);
                    foreach (var value in column.GetValues(r, column.Lower)) any.UnionWith(column.Lower[value]);
                    both.IntersectWith(any);
                    work -= (long)column.Count * both.Size;
                }

                if (work < 0)
                {
                    AddIncomplete(true, "overlaps");
                    return;
                }

                if (both.IsEmpty) continue;
                foreach (var other in both.GetRows())
                {
                    if (count == MaxFindings)
                    {
                        AddIncomplete(false, "overlaps");
                        return;
                    }

                    if (_unreachable.Contains(other)) continue;
                    work -= _columns.Sum(c => c.Count);
                    if (_hitPolicy == HitPolicy.First && _columns.All(c => c.IsWithin(other, r))) continue;
                    count++;
                    var example = new Example();
                    foreach (var column in _columns)
                    {
                        var values = column.GetValues(r, column.Lower).Where(v => column.Lower[v].Contains(other)).ToList();
                        if (values.Count < column.Count) example.Add(column, values[0]);
                    }

                    _findings.Add(new TableFinding(TableFindingKind.Overlap, $"{Label(other)} and {Label(r)} both match {example}.",
                        new[] { _rows[other].Number, _rows[r].Number }, null, example.Values));
                }
            }
        }

        private void FindGaps()
        {
            var gaps = new List<int[]>();
            var isCut = false;
            var all = RowSet.Full(_rows.Length);
            var possible = all.Clone(); // the rows that match some value of every column
            foreach (var column in _columns)
            {
                var any = new RowSet(_rows.Length);
                foreach (var value in column.Expected) any.UnionWith(column.Upper[value]);
                possible.IntersectWith(any);
            }

            var search = new Search(_columns, _rows.Length, c => c.Upper, _columns.Select(c => c.Expected).ToArray(), MaxWork);
            search.IsCovered(all, path =>
            {
                var gap = Widen(path, possible);
                if (gaps.Any(g => Contains(g, gap))) return true;
                if (gaps.Count == MaxFindings)
                {
                    isCut = true;
                    return false;
                }

                gaps.Add(gap);
                var example = new Example();
                for (var c = 0; c < gap.Length; c++)
                {
                    if (gap[c] >= 0) example.Add(_columns[c], gap[c]);
                }

                _findings.Add(new TableFinding(TableFindingKind.Gap, $"No row matches {example}.", null, null, example.Values));
                return true;
            });
            if (isCut || search.Work < 0) AddIncomplete(search.Work < 0, "gaps");
        }

        /// <summary>
        /// Leaves out the columns that do not matter for a gap, or else one in a single column would be found again for each
        /// row that the others tell apart.
        /// </summary>
        private int[] Widen(int[] gap, RowSet possible)
        {
            gap = (int[])gap.Clone();
            for (var c = gap.Length - 1; c >= 0; c--)
            {
                var value = gap[c];
                if (value < 0) continue;
                gap[c] = -1;
                var rows = possible.Clone();
                for (var i = 0; i < gap.Length; i++)
                {
                    if (gap[i] >= 0) rows.IntersectWith(_columns[i].Upper[gap[i]]);
                }

                if (!rows.IsEmpty) gap[c] = value;
            }

            return gap;
        }

        private static bool Contains(int[] outer, int[] inner)
        {
            for (var c = 0; c < outer.Length; c++)
            {
                if (outer[c] >= 0 && outer[c] != inner[c]) return false;
            }

            return true;
        }

        private void AddIncomplete(bool isTooLarge, string what) => _inconclusive.Add(new TableFinding(TableFindingKind.Inconclusive, isTooLarge
            ? $"The table is too large to look for all {what}."
            : $"Only the first {MaxFindings} {what} are listed."));

        private string Label(int row) => DecisionTableRules.Label(_rows[row].Name, _rows[row].Number);

        /// <summary>Values for some of the columns, and how to say them.</summary>
        private sealed class Example
        {
            private readonly List<string> _parts = new List<string>();

            public Dictionary<string, object?> Values { get; } = new Dictionary<string, object?>();

            public void Add(AnalyzedColumn column, int value)
            {
                Values[column.Text] = column.Values[value];
                _parts.Add($"`{column.Text}` is {Print(column.Values[value])}");
            }

            public override string ToString() => _parts.Count == 0 ? "whatever the inputs are" : "when " + string.Join(" and ", _parts);

            private static string Print(object? value)
            {
                switch (value)
                {
                    case null: return "null";
                    case string text: return $"\"{text}\"";
                    case bool flag: return flag ? "true" : "false";
                    case DateTime time: return time.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
                    case DateTimeOffset time: return time.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz", CultureInfo.InvariantCulture);
                    default: return Convert.ToString(value, CultureInfo.InvariantCulture)!;
                }
            }
        }

        /// <summary>One input expression, the values that stand for all it can have, and which rows match each.</summary>
        private sealed class AnalyzedColumn
        {
            private const string Name = "column_"; // stands for the column's value in its cells

            private readonly Dictionary<string, Func<object?[], bool>?> _conditions = new Dictionary<string, Func<object?[], bool>?>();

            public AnalyzedColumn(ExpressionScope scope, RuleEngineOptions options, string text, RowNode[] rows, int[] indexes, string[] domains)
            {
                domains = domains.Where(d => !DecisionTableRules.IsEmpty(d)).ToArray();
                Text = text;
                Values = new object?[] { null };
                string? problem;
                try
                {
                    problem = Prepare(scope.Parse(text, null), scope, options, rows, indexes, domains);
                }
                catch (RuleExpressionException ex)
                {
                    problem = ex.Message;
                }

                if (problem != null && domains.Length > 0) throw new ArgumentException($"The domain of `{text}` cannot be used: {problem}", nameof(domains));
                var unknown = Match(rows, indexes, problem != null, out var cell);

                // One value is enough of those that the same rows match.
                var kept = Enumerable.Range(0, Count).GroupBy(v => (Lower[v], Upper[v])).Select(g => g.First()).ToArray();
                Values = kept.Select(v => Values[v]).ToArray();
                Lower = kept.Select(v => Lower[v]).ToArray();
                Upper = kept.Select(v => Upper[v]).ToArray();
                Expected = Enumerable.Range(0, Count).Where(v => !ColumnValues.IsUnnamed(Values[v])).ToArray();
                if (unknown.Count == 0) return;
                var which = unknown.Count == 1 ? "it" : $"rows {string.Join(", ", unknown.Take(10).Select(r => rows[r].Number))}{(unknown.Count > 10 ? ", ..." : "")}";
                Problem = new TableFinding(TableFindingKind.Inconclusive, problem == null
                    ? $"Input `{text}`: cell `{cell}` of {DecisionTableRules.Label(rows[unknown[0]].Name, rows[unknown[0]].Number)} is not a valid comparison with fixed values, so not everything about {which} can be found."
                    : $"Input `{text}` cannot be analyzed: {problem}", unknown.Select(r => rows[r].Number).ToArray(), text);
            }

            public string Text { get; }
            public object?[] Values { get; private set; }
            public int Count => Values.Length;

            /// <summary>The values that a row is expected for. Others are possible, so a row for them is not a mistake either.</summary>
            public int[] Expected { get; }

            /// <summary>By value, the rows that match it for certain.</summary>
            public RowSet[] Lower { get; private set; } = null!;

            /// <summary>By value, the rows that may match it.</summary>
            public RowSet[] Upper { get; private set; } = null!;

            public TableFinding? Problem { get; }

            public int[] GetValues(int row, RowSet[] matches) => Enumerable.Range(0, Count).Where(v => matches[v].Contains(row)).ToArray();

            /// <summary>Whether <paramref name="outer"/> matches every value that <paramref name="inner"/> does.</summary>
            public bool IsWithin(int inner, int outer) => Array.TrueForAll(Lower, m => !m.Contains(inner) || m.Contains(outer));

            /// <summary>Reads the cells and chooses the values. Returns why that is not possible, or null.</summary>
            private string? Prepare(Expression input, ExpressionScope scope, RuleEngineOptions options, RowNode[] rows, int[] indexes, string[] domains)
            {
                var type = input.Type;
                var underlying = Nullable.GetUnderlyingType(type) ?? type;
                if (ColumnValues.Around(underlying, Array.Empty<object>()) == null)
                {
                    return $"values of type {ExpressionPrinter.TypeName(underlying)} are not supported.";
                }

                var slot = new Slot(Name, type, 0);
                var cellScope = new ExpressionScope(options, scope.Language, scope.Types, scope.Slots.Append(slot).ToList());
                var reader = new CellReader(slot.Parameter);
                var filters = new List<Func<object?[], bool>>();
                foreach (var domain in domains)
                {
                    DecisionTableRules.ToCondition(Name, domain, out var problem);
                    if (problem != null) return problem;
                    if (!(Compile(domain) is { } filter)) return $"`{domain}` is not a valid comparison with fixed values.";
                    filters.Add(filter);
                }

                foreach (var cell in rows.SelectMany(r => indexes.Select(i => r.When[i])))
                {
                    if (DecisionTableRules.IsEmpty(cell) || _conditions.ContainsKey(cell)) continue;
                    _conditions[cell] = Compile(cell);
                }

                var values = ((IEnumerable<object?>?)ColumnValues.Around(underlying, reader.Values))?.ToList();
                if (values == null) return "it is compared with a number that is not finite.";
                if (!type.IsValueType || type != underlying) values.Add(null);
                if (input is ConstantExpression constant) values = new List<object?> { constant.Value }; // such as true, for free conditions
                // The first of those that the same rows match is kept, which must be one that a row is expected for if there is any.
                values = values.Where(v => filters.All(f => f(new[] { v }))).OrderBy(ColumnValues.IsUnnamed).ToList();
                if (values.Count == 0) return "it allows no value.";
                if ((long)values.Count * rows.Length > MaxCells) return "it has too many different cells.";
                Values = values.ToArray();
                return null;

                Func<object?[], bool>? Compile(string cell)
                {
                    try
                    {
                        // One more name can change what others mean, so make sure that this is what the engine evaluates.
                        var body = cellScope.Parse(DecisionTableRules.ToCondition(Name, cell, out _), typeof(bool));
                        var original = scope.Parse(DecisionTableRules.ToCondition(Text, cell, out _), typeof(bool));
                        if (new Replacer(slot.Parameter, input).Visit(body)!.ToString() != original.ToString()) return null;
                        return reader.TryRead(body) ? FrameLambda.Compile<bool>(body, new[] { slot }, options.ExpressionCompiler) : null;
                    }
                    catch (RuleExpressionException)
                    {
                        return null; // Validate says why
                    }
                }
            }

            /// <summary>Evaluates the cells. Returns the rows for which that is not possible, and the first such cell.</summary>
            private List<int> Match(RowNode[] rows, int[] indexes, bool isUnknown, out string? unknownCell)
            {
                unknownCell = null;
                Lower = Values.Select(_ => new RowSet(rows.Length)).ToArray();
                Upper = Values.Select(_ => new RowSet(rows.Length)).ToArray();
                var frames = Values.Select(v => new[] { v }).ToArray();
                var results = new Dictionary<string, bool[]?>();
                var unknown = new List<int>();
                for (var r = 0; r < rows.Length; r++)
                {
                    var matches = Enumerable.Repeat(true, Count).ToArray();
                    var isKnown = true;
                    foreach (var cell in indexes.Select(i => rows[r].When[i]))
                    {
                        if (DecisionTableRules.IsEmpty(cell)) continue;
                        if (!results.TryGetValue(cell, out var result)) results[cell] = result = isUnknown ? null : Evaluate(cell);
                        if (result == null)
                        {
                            isKnown = false;
                            unknownCell ??= cell;
                            continue;
                        }

                        for (var v = 0; v < matches.Length; v++) matches[v] &= result[v];
                    }

                    if (!isKnown) unknown.Add(r);
                    for (var v = 0; v < matches.Length; v++)
                    {
                        if (!matches[v]) continue;
                        Upper[v].Add(r);
                        if (isKnown) Lower[v].Add(r);
                    }
                }

                return unknown;

                bool[]? Evaluate(string cell)
                {
                    if (!(_conditions[cell] is { } condition)) return null;
                    try
                    {
                        return frames.Select(condition).ToArray();
                    }
                    catch (Exception)
                    {
                        return null; // it fails for some values, and a row that fails neither matches nor lets others match
                    }
                }
            }
        }

        private sealed class Replacer : ExpressionVisitor
        {
            private readonly ParameterExpression _parameter;
            private readonly Expression _value;

            public Replacer(ParameterExpression parameter, Expression value)
            {
                _parameter = parameter;
                _value = value;
            }

            protected override Expression VisitParameter(ParameterExpression node) => node == _parameter ? _value : node;
        }

        /// <summary>Checks whether some rows together match every combination of values, one column after the other.</summary>
        private sealed class Search
        {
            private readonly RowSet[][] _matches;
            private readonly int[][] _region;
            private readonly RowSet[] _full; // by column, the rows that match whatever the values of it and those after it are
            private readonly int[] _path;
            private readonly HashSet<(int, RowSet)> _covered = new HashSet<(int, RowSet)>();
            private Func<int[], bool> _onGap = null!;
            private bool _isStopped;

            /// <param name="columns">The columns.</param>
            /// <param name="rowCount">The number of rows of the table.</param>
            /// <param name="matches">Which rows of a column to use for each value.</param>
            /// <param name="region">By column, the values that matter.</param>
            /// <param name="work">How much to do before giving up.</param>
            public Search(AnalyzedColumn[] columns, int rowCount, Func<AnalyzedColumn, RowSet[]> matches, int[][] region, long work)
            {
                _matches = columns.Select(matches).ToArray();
                _region = region;
                _path = new int[columns.Length];
                _full = new RowSet[columns.Length + 1];
                Work = work;
                _full[columns.Length] = RowSet.Full(rowCount);
                for (var c = columns.Length - 1; c >= 0; c--)
                {
                    _full[c] = _full[c + 1].Clone();
                    foreach (var value in region[c]) _full[c].IntersectWith(_matches[c][value]);
                    Work -= (long)region[c].Length * _full[c].Size;
                }
            }

            /// <summary>What is left. Negative if it gave up.</summary>
            public long Work { get; private set; }

            /// <summary>Returns false if there is a gap, or if it gave up.</summary>
            /// <param name="rows">The rows to use.</param>
            /// <param name="onGap">
            /// Called with a value by column, or -1 for a column that does not matter. Returns whether to go on.
            /// </param>
            public bool IsCovered(RowSet rows, Func<int[], bool> onGap)
            {
                _onGap = onGap;
                return Visit(0, rows);
            }

            /// <summary>The first of the rows that matches everything alone, or -1.</summary>
            public int FindCovering(RowSet rows)
            {
                var alone = rows.Clone();
                alone.IntersectWith(_full[0]);
                return alone.GetRows().DefaultIfEmpty(-1).First();
            }

            private bool Visit(int column, RowSet rows)
            {
                if (rows.Overlaps(_full[column])) return true;
                if (rows.IsEmpty)
                {
                    for (var c = column; c < _path.Length; c++) _path[c] = -1;
                    if (!_onGap(_path)) _isStopped = true;
                    return false;
                }

                if (_covered.Contains((column, rows))) return true;
                var region = _region[column];
                Work -= (long)region.Length * rows.Size;
                if (Work < 0)
                {
                    _isStopped = true;
                    return false;
                }

                // Values that the same rows match need to be looked at only once.
                var groups = new List<(RowSet Rows, int Value)>();
                var known = new HashSet<RowSet>();
                foreach (var value in region)
                {
                    var matching = rows.Clone();
                    matching.IntersectWith(_matches[column][value]);
                    if (known.Add(matching)) groups.Add((matching, value));
                }

                var isCovered = true;
                foreach (var (matching, value) in groups)
                {
                    _path[column] = groups.Count == 1 ? -1 : value;
                    isCovered &= Visit(column + 1, matching);
                    if (_isStopped) return false;
                }

                if (isCovered) _covered.Add((column, rows));
                return isCovered;
            }
        }

        /// <summary>A set of row indexes. Must not change once it is in a hash set.</summary>
        private sealed class RowSet : IEquatable<RowSet>
        {
            private readonly ulong[] _bits;

            public RowSet(int capacity) : this(new ulong[(capacity + 63) / 64], capacity) { }

            private RowSet(ulong[] bits, int capacity)
            {
                _bits = bits;
                Capacity = capacity;
            }

            public int Capacity { get; }

            /// <summary>What an operation on the set costs.</summary>
            public int Size => _bits.Length;

            public bool IsEmpty => Array.TrueForAll(_bits, b => b == 0);

            public static RowSet Full(int capacity)
            {
                var set = new RowSet(capacity);
                for (var r = 0; r < capacity; r++) set.Add(r);
                return set;
            }

            public RowSet Clone() => new RowSet((ulong[])_bits.Clone(), Capacity);
            public void Add(int row) => _bits[row / 64] |= 1UL << (row % 64);
            public bool Contains(int row) => (_bits[row / 64] >> (row % 64) & 1) != 0;

            public void IntersectWith(RowSet other)
            {
                for (var i = 0; i < _bits.Length; i++) _bits[i] &= other._bits[i];
            }

            public void UnionWith(RowSet other)
            {
                for (var i = 0; i < _bits.Length; i++) _bits[i] |= other._bits[i];
            }

            public bool Overlaps(RowSet other)
            {
                for (var i = 0; i < _bits.Length; i++)
                {
                    if ((_bits[i] & other._bits[i]) != 0) return true;
                }

                return false;
            }

            public IEnumerable<int> GetRows() => Enumerable.Range(0, Capacity).Where(Contains);

            public bool Equals(RowSet? other) => other != null && _bits.AsSpan().SequenceEqual(other._bits);
            public override bool Equals(object? obj) => Equals(obj as RowSet);

            public override int GetHashCode()
            {
                var hash = 17UL;
                foreach (var bits in _bits) hash = unchecked((hash ^ bits) * 1099511628211UL);
                return unchecked((int)(hash ^ hash >> 32));
            }
        }
    }
}
