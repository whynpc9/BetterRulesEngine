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
            Dictionary<string, string>? byText = null;
            if (domains != null && domains.Count > 0)
            {
                byText = new Dictionary<string, string>(domains.Count);
                foreach (var domain in domains)
                {
                    var text = domain.Key.Trim();
                    if (Array.IndexOf(table.Inputs, text) < 0)
                    {
                        throw new ArgumentException($"The decision table has no input `{text}`. Inputs: {string.Join(", ", table.Inputs)}.", nameof(domains));
                    }

                    byText[text] = domain.Value;
                }
            }

            // Parse each input column once and group equivalent expressions together.
            var groups = new List<(string Key, Expression? Parsed, RuleExpressionException? ParseError, List<int> Indexes)>(table.Inputs.Length);
            var groupIndex = new Dictionary<string, int>(table.Inputs.Length);
            for (var i = 0; i < table.Inputs.Length; i++)
            {
                var text = table.Inputs[i];
                Expression? parsed = null;
                RuleExpressionException? parseError = null;
                string key;
                try
                {
                    parsed = scope.Parse(text, null);
                    key = $"{parsed.Type}: {parsed}";
                }
                catch (RuleExpressionException ex)
                {
                    parseError = ex;
                    key = text;
                }

                if (groupIndex.TryGetValue(key, out var gIdx))
                {
                    groups[gIdx].Indexes.Add(i);
                }
                else
                {
                    groupIndex[key] = groups.Count;
                    groups.Add((key, parsed, parseError, new List<int> { i }));
                }
            }

            var columns = new AnalyzedColumn[groups.Count];
            for (var g = 0; g < groups.Count; g++)
            {
                var (_, parsed, parseError, idxs) = groups[g];
                var indexArray = idxs.ToArray();
                string[] cells;
                if (byText == null)
                {
                    cells = Array.Empty<string>();
                }
                else
                {
                    List<string>? domainCells = null;
                    HashSet<string>? seenText = null;
                    for (var j = 0; j < indexArray.Length; j++)
                    {
                        var t = table.Inputs[indexArray[j]];
                        if (seenText == null) seenText = new HashSet<string>();
                        if (!seenText.Add(t)) continue;
                        if (byText.TryGetValue(t, out var dom) && !DecisionTableRules.IsEmpty(dom))
                        {
                            (domainCells ??= new List<string>()).Add(dom);
                        }
                    }

                    cells = domainCells?.ToArray() ?? Array.Empty<string>();
                }

                columns[g] = new AnalyzedColumn(scope, options, table.Inputs[indexArray[0]], parsed, parseError, rows, indexArray, cells);
            }

            var analyzer = new TableAnalyzer(rows, table.HitPolicy, columns);
            return new TableAnalysis(analyzer.Run());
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
            if (_inconclusive.Count == 0) return _findings;
            var all = new List<TableFinding>(_findings.Count + _inconclusive.Count);
            all.AddRange(_findings);
            all.AddRange(_inconclusive);
            return all;
        }

        private void FindUnreachable()
        {
            var work = MaxWork;
            var count = 0;
            var colCount = _columns.Length;
            var above = new RowSet(_rows.Length);
            var region = new int[colCount][];
            var scratch = new RowSet(_rows.Length);
            var anyScratch = new RowSet(_rows.Length);
            var order = new int[colCount];

            for (var r = 0; r < _rows.Length; r++)
            {
                if (count == MaxFindings)
                {
                    AddIncomplete(false, "rows that are never reached");
                    return;
                }

                var hasEmpty = false;
                var allSingle = true;
                for (var c = 0; c < colCount; c++)
                {
                    var vals = _columns[c].GetUpperValues(r);
                    region[c] = vals;
                    if (vals.Length == 0) hasEmpty = true;
                    else if (vals.Length != 1) allSingle = false;
                }

                string? reason = null;
                if (hasEmpty)
                {
                    reason = "never matches, as its conditions contradict each other or do not allow any value the input can have";
                }
                else if (_hitPolicy == HitPolicy.First)
                {
                    var isCovered = false;
                    var coveringRow = -1;

                    if (r > 0)
                    {
                        if (colCount == 0)
                        {
                            // No input columns: row 0 already matches everything.
                            isCovered = true;
                            coveringRow = above.FirstRow();
                        }
                        else if (allSingle)
                        {
                            // Single point in product space: intersect directly without allocating Search.
                            scratch.CopyFrom(above);
                            for (var c = 0; c < colCount && !scratch.IsEmpty; c++)
                            {
                                scratch.IntersectWith(_columns[c].Lower[region[c][0]]);
                            }

                            if (!scratch.IsEmpty)
                            {
                                isCovered = true;
                                coveringRow = scratch.FirstRow();
                            }
                        }
                        else if (!HasUncoveredWitness(above, region))
                        {
                            // Pre-filter `above` to rows that overlap `region` in every column.
                            scratch.CopyFrom(above);
                            for (var c = 0; c < colCount && !scratch.IsEmpty; c++)
                            {
                                anyScratch.Clear();
                                var vals = region[c];
                                var lower = _columns[c].Lower;
                                for (var i = 0; i < vals.Length; i++) anyScratch.UnionWith(lower[vals[i]]);
                                scratch.IntersectWith(anyScratch);
                            }

                            if (!scratch.IsEmpty)
                            {
                                // Order columns by smallest region[c].Length first (safe for boolean coverage check).
                                var orderedCols = OrderColumnsByRegion(region, order, out var orderedRegion);
                                var search = new Search(orderedCols, _rows.Length, true, orderedRegion, work);
                                isCovered = search.IsCovered(scratch, _ => false);
                                work = search.Work;
                                if (work < 0)
                                {
                                    AddIncomplete(true, "rows that are never reached");
                                    return;
                                }

                                if (isCovered) coveringRow = search.FindCovering(scratch);
                            }
                        }
                    }

                    if (isCovered)
                    {
                        reason = coveringRow < 0
                            ? "is never reached, as the rows above it already match everything it does"
                            : $"is never reached, as {Label(coveringRow)} already matches everything it does";
                    }

                    above.Add(r);
                }

                if (reason == null) continue;
                count++;
                _unreachable.Add(r);
                _findings.Add(new TableFinding(TableFindingKind.Unreachable, $"{Label(r)} {reason}.", new[] { _rows[r].Number }));
            }
        }

        /// <summary>
        /// Since every <c>region[c]</c> is non-empty, if any column has a value in <c>region[c]</c> matched by no row in
        /// <paramref name="above"/>, then a point using that value is guaranteed uncovered in O(1).
        /// </summary>
        private bool HasUncoveredWitness(RowSet above, int[][] region)
        {
            for (var c = 0; c < _columns.Length; c++)
            {
                var lower = _columns[c].Lower;
                var vals = region[c];
                for (var i = 0; i < vals.Length; i++)
                {
                    if (!above.Overlaps(lower[vals[i]])) return true;
                }
            }

            return false;
        }

        private AnalyzedColumn[] OrderColumnsByRegion(int[][] region, int[] order, out int[][] orderedRegion)
        {
            var n = _columns.Length;
            for (var i = 0; i < n; i++) order[i] = i;
            // Insertion sort (column counts are small).
            for (var i = 1; i < n; i++)
            {
                var key = order[i];
                var keyLen = region[key].Length;
                var j = i - 1;
                while (j >= 0 && region[order[j]].Length > keyLen)
                {
                    order[j + 1] = order[j];
                    j--;
                }

                order[j + 1] = key;
            }

            var cols = new AnalyzedColumn[n];
            orderedRegion = new int[n][];
            for (var i = 0; i < n; i++)
            {
                cols[i] = _columns[order[i]];
                orderedRegion[i] = region[order[i]];
            }

            return cols;
        }

        private void FindOverlaps()
        {
            var work = MaxWork;
            var count = 0;
            var above = new RowSet(_rows.Length);
            var both = new RowSet(_rows.Length);
            var any = new RowSet(_rows.Length);
            var colCount = _columns.Length;

            for (var r = 0; r < _rows.Length; r++)
            {
                both.CopyFrom(above);
                above.Add(r);
                if (_unreachable.Contains(r) || r == 0) continue;

                for (var c = 0; c < colCount && !both.IsEmpty; c++)
                {
                    var column = _columns[c];
                    var vals = column.GetLowerValues(r);
                    if (vals.Length == 0)
                    {
                        both.Clear();
                        break;
                    }

                    if (vals.Length == 1)
                    {
                        both.IntersectWith(column.Lower[vals[0]]);
                    }
                    else
                    {
                        any.Clear();
                        var lower = column.Lower;
                        for (var i = 0; i < vals.Length; i++) any.UnionWith(lower[vals[i]]);
                        both.IntersectWith(any);
                    }

                    work -= (long)vals.Length * both.Size;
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
                    var isWithin = _hitPolicy == HitPolicy.First;
                    if (isWithin)
                    {
                        for (var c = 0; c < colCount; c++)
                        {
                            work -= _columns[c].GetLowerValues(other).Length + 1;
                            if (!_columns[c].IsWithin(other, r))
                            {
                                isWithin = false;
                                break;
                            }
                        }

                        if (isWithin) continue;
                    }

                    count++;
                    var example = new Example();
                    for (var c = 0; c < colCount; c++)
                    {
                        var column = _columns[c];
                        var vals = column.GetLowerValues(r);
                        var lower = column.Lower;
                        var firstMatch = -1;
                        var matchCount = 0;
                        for (var i = 0; i < vals.Length; i++)
                        {
                            var v = vals[i];
                            if (!lower[v].Contains(other)) continue;
                            if (firstMatch < 0) firstMatch = v;
                            matchCount++;
                        }

                        if (matchCount < column.Count && firstMatch >= 0) example.Add(column, firstMatch);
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
            var any = new RowSet(_rows.Length);
            var colCount = _columns.Length;
            var expectedRegion = new int[colCount][];
            for (var c = 0; c < colCount; c++)
            {
                var column = _columns[c];
                expectedRegion[c] = column.Expected;
                any.Clear();
                var upper = column.Upper;
                for (var i = 0; i < column.Expected.Length; i++) any.UnionWith(upper[column.Expected[i]]);
                possible.IntersectWith(any);
            }

            var widenScratch = new RowSet(_rows.Length);
            // Keep exact table column order in FindGaps to preserve deterministic gap discovery order.
            var search = new Search(_columns, _rows.Length, false, expectedRegion, MaxWork);
            search.IsCovered(all, path =>
            {
                var gap = Widen(path, possible, widenScratch);
                for (var i = 0; i < gaps.Count; i++)
                {
                    if (Contains(gaps[i], gap)) return true;
                }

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
        private int[] Widen(int[] gap, RowSet possible, RowSet scratch)
        {
            gap = (int[])gap.Clone();
            for (var c = gap.Length - 1; c >= 0; c--)
            {
                var value = gap[c];
                if (value < 0) continue;
                gap[c] = -1;
                scratch.CopyFrom(possible);
                for (var i = 0; i < gap.Length && !scratch.IsEmpty; i++)
                {
                    if (gap[i] >= 0) scratch.IntersectWith(_columns[i].Upper[gap[i]]);
                }

                if (!scratch.IsEmpty) gap[c] = value;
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

            private readonly Dictionary<string, AnalyzedCell?> _cells = new Dictionary<string, AnalyzedCell?>();
            private readonly int[][] _rowLowerValues;
            private readonly int[][] _rowUpperValues;
            private Type? _underlyingType;
            private bool _hasUnnamedEnumValues;
            private int _nullIndex = -1;

            public AnalyzedColumn(ExpressionScope scope, RuleEngineOptions options, string text, Expression? parsedInput,
                RuleExpressionException? parseError, RowNode[] rows, int[] indexes, string[] domains)
            {
                Text = text;
                Values = new object?[] { null };
                string? problem;
                if (parseError != null)
                {
                    problem = parseError.Message;
                }
                else
                {
                    try
                    {
                        problem = Prepare(parsedInput!, scope, options, rows, indexes, domains);
                    }
                    catch (RuleExpressionException ex)
                    {
                        problem = ex.Message;
                    }
                }

                if (problem != null && domains.Length > 0) throw new ArgumentException($"The domain of `{text}` cannot be used: {problem}", nameof(domains));
                var unknown = Match(rows, indexes, problem != null, out var cell);

                // Deduplicate values matched by the same rows, preferring named/null values over unnamed enum values.
                var kept = new List<int>(Count);
                var seen = new Dictionary<(RowSet, RowSet), int>(Count);
                for (var v = 0; v < Count; v++)
                {
                    var key = (Lower[v], Upper[v]);
                    if (seen.TryGetValue(key, out var slot))
                    {
                        if (_hasUnnamedEnumValues && ColumnValues.IsUnnamed(Values[kept[slot]]) && !ColumnValues.IsUnnamed(Values[v]))
                        {
                            kept[slot] = v;
                        }
                    }
                    else
                    {
                        seen[key] = kept.Count;
                        kept.Add(v);
                    }
                }

                var newValues = new object?[kept.Count];
                var newLower = new RowSet[kept.Count];
                var newUpper = new RowSet[kept.Count];
                for (var i = 0; i < kept.Count; i++)
                {
                    var v = kept[i];
                    newValues[i] = Values[v];
                    newLower[i] = Lower[v];
                    newUpper[i] = Upper[v];
                }

                Values = newValues;
                Lower = newLower;
                Upper = newUpper;

                if (!_hasUnnamedEnumValues)
                {
                    var expected = new int[Count];
                    for (var i = 0; i < expected.Length; i++) expected[i] = i;
                    Expected = expected;
                }
                else
                {
                    var expected = new List<int>(Count);
                    for (var i = 0; i < Count; i++)
                    {
                        if (!ColumnValues.IsUnnamed(Values[i])) expected.Add(i);
                    }

                    Expected = expected.ToArray();
                }

                _rowLowerValues = BuildRowIndex(Lower, rows.Length);
                _rowUpperValues = BuildRowIndex(Upper, rows.Length);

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

            public int[] GetLowerValues(int row) => _rowLowerValues[row];
            public int[] GetUpperValues(int row) => _rowUpperValues[row];

            /// <summary>Whether <paramref name="outer"/> matches every value that <paramref name="inner"/> does.</summary>
            public bool IsWithin(int inner, int outer)
            {
                var vals = _rowLowerValues[inner];
                var lower = Lower;
                for (var i = 0; i < vals.Length; i++)
                {
                    if (!lower[vals[i]].Contains(outer)) return false;
                }

                return true;
            }

            private static int[][] BuildRowIndex(RowSet[] byValue, int rowCount)
            {
                var counts = new int[rowCount];
                for (var v = 0; v < byValue.Length; v++)
                {
                    foreach (var r in byValue[v].GetRows()) counts[r]++;
                }

                var result = new int[rowCount][];
                for (var r = 0; r < rowCount; r++)
                {
                    result[r] = counts[r] == 0 ? Array.Empty<int>() : new int[counts[r]];
                    counts[r] = 0;
                }

                for (var v = 0; v < byValue.Length; v++)
                {
                    foreach (var r in byValue[v].GetRows())
                    {
                        result[r][counts[r]++] = v;
                    }
                }

                return result;
            }

            /// <summary>Reads the cells and chooses the values. Returns why that is not possible, or null.</summary>
            private string? Prepare(Expression input, ExpressionScope scope, RuleEngineOptions options, RowNode[] rows, int[] indexes, string[] domains)
            {
                var type = input.Type;
                var underlying = Nullable.GetUnderlyingType(type) ?? type;
                _underlyingType = underlying;
                if (!ColumnValues.IsSupported(underlying))
                {
                    return $"values of type {ExpressionPrinter.TypeName(underlying)} are not supported.";
                }

                _hasUnnamedEnumValues = underlying.IsEnum && !underlying.IsDefined(typeof(FlagsAttribute), false);
                var isDynamicLinq = ReferenceEquals(scope.Language, DynamicLinqLanguage.Instance);
                var canIntervalEval = IsOrderedIntervalType(underlying);
                var slot = new Slot(Name, type, 0);
                var cellScope = new ExpressionScope(options, scope.Language, scope.Types, scope.Slots.Append(slot).ToList());
                var slotArray = new[] { slot };
#if !NETSTANDARD2_0
                var shapes = new FastCompiler.ShapeCache();
#endif
                var reader = new CellReader(slot.Parameter);
                var filters = new List<AnalyzedCell>(domains.Length);
                for (var i = 0; i < domains.Length; i++)
                {
                    var domain = domains[i];
                    DecisionTableRules.ToCondition(Name, domain, out var problem);
                    if (problem != null) return problem;
                    if (!(CompileCell(domain, needDelegate: !canIntervalEval) is { } filter))
                    {
                        return $"`{domain}` is not a valid comparison with fixed values.";
                    }

                    filters.Add(filter);
                }

                for (var r = 0; r < rows.Length; r++)
                {
                    var when = rows[r].When;
                    for (var idx = 0; idx < indexes.Length; idx++)
                    {
                        var cell = when[indexes[idx]];
                        if (DecisionTableRules.IsEmpty(cell) || _cells.ContainsKey(cell)) continue;
                        _cells[cell] = CompileCell(cell, needDelegate: false);
                    }
                }

                var rawValues = ColumnValues.Around(underlying, reader.Values);
                if (rawValues == null) return "it is compared with a number that is not finite.";

                var values = new List<object?>(rawValues.Count + 1);
                if (input is ConstantExpression constant)
                {
                    values.Add(constant.Value); // such as true, for free conditions
                }
                else
                {
                    for (var i = 0; i < rawValues.Count; i++) values.Add(rawValues[i]);
                    if (!type.IsValueType || type != underlying) values.Add(null);
                }

                if (filters.Count > 0)
                {
                    var probe = new object?[1];
                    var keptCount = 0;
                    for (var i = 0; i < values.Count; i++)
                    {
                        var v = values[i];
                        var keep = true;
                        for (var f = 0; f < filters.Count; f++)
                        {
                            if (!EvaluateFilter(filters[f], v, probe))
                            {
                                keep = false;
                                break;
                            }
                        }

                        if (keep) values[keptCount++] = v;
                    }

                    if (keptCount < values.Count) values.RemoveRange(keptCount, values.Count - keptCount);
                }

                if (values.Count == 0) return "it allows no value.";
                if ((long)values.Count * rows.Length > MaxCells) return "it has too many different cells.";

                Values = values.ToArray();
                if (Values.Length > 0 && Values[Values.Length - 1] == null) _nullIndex = Values.Length - 1;
                return null;

                AnalyzedCell? CompileCell(string cell, bool needDelegate)
                {
                    // Fast path for strictly unambiguous literal cells (no Dynamic LINQ parse or DynamicMethod compile!).
                    if (isDynamicLinq && !underlying.IsEnum && CellLiteralParser.TryParseCell(cell, type, out var litExpr))
                    {
                        litExpr!.CollectValues(reader.Values);
                        return new AnalyzedCell(litExpr, null);
                    }

                    try
                    {
                        // One more name can change what others mean, so make sure that this is what the engine evaluates.
                        var body = cellScope.Parse(DecisionTableRules.ToCondition(Name, cell, out _), typeof(bool));
                        var original = scope.Parse(DecisionTableRules.ToCondition(Text, cell, out _), typeof(bool));
                        if (!MatchesWithReplacement(body, slot.Parameter, input, original)) return null;
                        if (!reader.TryRead(body)) return null;

                        if (!needDelegate && (canIntervalEval || underlying == typeof(string)) &&
                            CellLiteralParser.TryExtractFromAst(body, slot.Parameter, underlying, out var astExpr))
                        {
                            return new AnalyzedCell(astExpr!, null);
                        }

#if !NETSTANDARD2_0
                        var compiled = FrameLambda.Compile<bool>(body, slotArray, options.ExpressionCompiler, shapes);
#else
                        var compiled = FrameLambda.Compile<bool>(body, slotArray, options.ExpressionCompiler);
#endif
                        return new AnalyzedCell(null, compiled);
                    }
                    catch (RuleExpressionException)
                    {
                        return null; // Validate says why
                    }
                }
            }

            private bool EvaluateFilter(AnalyzedCell filter, object? value, object?[] probe)
            {
                if (filter.Expr != null)
                {
                    return EvaluateCellExprSingle(filter.Expr, value, _underlyingType!);
                }

                probe[0] = value;
                return filter.Compiled!(probe);
            }

            /// <summary>Evaluates the cells. Returns the rows for which that is not possible, and the first such cell.</summary>
            private List<int> Match(RowNode[] rows, int[] indexes, bool isUnknown, out string? unknownCell)
            {
                unknownCell = null;
                var valueCount = Values.Length;
                Lower = new RowSet[valueCount];
                Upper = new RowSet[valueCount];
                for (var v = 0; v < valueCount; v++)
                {
                    Lower[v] = new RowSet(rows.Length);
                    Upper[v] = new RowSet(rows.Length);
                }

                var underlying = _underlyingType;
                var nonNullCount = _nullIndex >= 0 ? _nullIndex : valueCount;
                var sortedEvaluator = !isUnknown && underlying != null && IsOrderedIntervalType(underlying)
                    ? SortedValueEvaluator.Create(underlying, Values, nonNullCount)
                    : null;

                var probe = new object?[1];
                var rangeCache = new Dictionary<string, IndexRangeSet>();
                var denseCache = new Dictionary<string, bool[]?>();
                var unknown = new List<int>();
                var wildcardKnown = new RowSet(rows.Length);
                var wildcardUnknown = new RowSet(rows.Length);
                var hasWildcardKnown = false;
                var hasWildcardUnknown = false;

                if (indexes.Length == 1)
                {
                    var colIdx = indexes[0];
                    for (var r = 0; r < rows.Length; r++)
                    {
                        var cell = rows[r].When[colIdx];
                        if (DecisionTableRules.IsEmpty(cell))
                        {
                            wildcardKnown.Add(r);
                            hasWildcardKnown = true;
                            continue;
                        }

                        if (isUnknown)
                        {
                            unknown.Add(r);
                            unknownCell ??= cell;
                            wildcardUnknown.Add(r);
                            hasWildcardUnknown = true;
                            continue;
                        }

                        if (!_cells.TryGetValue(cell, out var analyzed) || analyzed == null)
                        {
                            unknown.Add(r);
                            unknownCell ??= cell;
                            wildcardUnknown.Add(r);
                            hasWildcardUnknown = true;
                            continue;
                        }

                        if (analyzed.Expr != null && sortedEvaluator != null)
                        {
                            if (!rangeCache.TryGetValue(cell, out var rs))
                            {
                                rs = sortedEvaluator.Evaluate(analyzed.Expr);
                                rangeCache[cell] = rs;
                            }

                            var ranges = rs.Ranges;
                            for (var k = 0; k < ranges.Count; k++)
                            {
                                var (start, end) = ranges[k];
                                for (var v = start; v < end; v++)
                                {
                                    Upper[v].Add(r);
                                    Lower[v].Add(r);
                                }
                            }

                            if (_nullIndex >= 0 && rs.MatchesNull)
                            {
                                Upper[_nullIndex].Add(r);
                                Lower[_nullIndex].Add(r);
                            }

                            continue;
                        }

                        if (!denseCache.TryGetValue(cell, out var dense))
                        {
                            dense = EvaluateDense(analyzed, probe, underlying);
                            denseCache[cell] = dense;
                        }

                        if (dense == null)
                        {
                            unknown.Add(r);
                            unknownCell ??= cell;
                            wildcardUnknown.Add(r);
                            hasWildcardUnknown = true;
                            continue;
                        }

                        for (var v = 0; v < valueCount; v++)
                        {
                            if (!dense[v]) continue;
                            Upper[v].Add(r);
                            Lower[v].Add(r);
                        }
                    }
                }
                else
                {
                    var matches = new bool[valueCount];
                    for (var r = 0; r < rows.Length; r++)
                    {
                        for (var v = 0; v < valueCount; v++) matches[v] = true;
                        var isKnown = true;
                        var when = rows[r].When;
                        for (var i = 0; i < indexes.Length; i++)
                        {
                            var cell = when[indexes[i]];
                            if (DecisionTableRules.IsEmpty(cell)) continue;
                            if (isUnknown || !_cells.TryGetValue(cell, out var analyzed) || analyzed == null)
                            {
                                isKnown = false;
                                unknownCell ??= cell;
                                continue;
                            }

                            if (!denseCache.TryGetValue(cell, out var dense))
                            {
                                dense = EvaluateDense(analyzed, probe, underlying);
                                denseCache[cell] = dense;
                            }

                            if (dense == null)
                            {
                                isKnown = false;
                                unknownCell ??= cell;
                                continue;
                            }

                            for (var v = 0; v < valueCount; v++) matches[v] &= dense[v];
                        }

                        if (!isKnown) unknown.Add(r);
                        for (var v = 0; v < valueCount; v++)
                        {
                            if (!matches[v]) continue;
                            Upper[v].Add(r);
                            if (isKnown) Lower[v].Add(r);
                        }
                    }
                }

                if (hasWildcardKnown)
                {
                    for (var v = 0; v < valueCount; v++)
                    {
                        Upper[v].UnionWith(wildcardKnown);
                        Lower[v].UnionWith(wildcardKnown);
                    }
                }

                if (hasWildcardUnknown)
                {
                    for (var v = 0; v < valueCount; v++)
                    {
                        Upper[v].UnionWith(wildcardUnknown);
                    }
                }

                return unknown;
            }

            private bool[]? EvaluateDense(AnalyzedCell cell, object?[] probe, Type? underlying)
            {
                var result = new bool[Values.Length];
                if (cell.Expr != null && underlying != null)
                {
                    for (var v = 0; v < Values.Length; v++)
                    {
                        result[v] = EvaluateCellExprSingle(cell.Expr, Values[v], underlying);
                    }

                    return result;
                }

                var compiled = cell.Compiled;
                if (compiled == null) return null;
                try
                {
                    for (var v = 0; v < Values.Length; v++)
                    {
                        probe[0] = Values[v];
                        result[v] = compiled(probe);
                    }

                    return result;
                }
                catch (Exception)
                {
                    return null; // it fails for some values, and a row that fails neither matches nor lets others match
                }
            }

            private static bool IsOrderedIntervalType(Type type) =>
                type == typeof(decimal) || type == typeof(int) || type == typeof(long) || type == typeof(double) ||
                type == typeof(float) || type == typeof(short) || type == typeof(ushort) || type == typeof(byte) ||
                type == typeof(sbyte) || type == typeof(uint) || type == typeof(ulong) ||
                type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan);

            private static bool EvaluateCellExprSingle(CellExpr expr, object? value, Type underlying)
            {
                switch (expr)
                {
                    case CellExpr.Const c: return c.Value;
                    case CellExpr.Not n: return !EvaluateCellExprSingle(n.Inner, value, underlying);
                    case CellExpr.And a: return EvaluateCellExprSingle(a.Left, value, underlying) && EvaluateCellExprSingle(a.Right, value, underlying);
                    case CellExpr.Or o: return EvaluateCellExprSingle(o.Left, value, underlying) || EvaluateCellExprSingle(o.Right, value, underlying);
                    case CellExpr.Compare cmp:
                        if (cmp.Value == null)
                        {
                            if (cmp.Op == ExpressionType.Equal) return value == null;
                            if (cmp.Op == ExpressionType.NotEqual) return value != null;
                            return false;
                        }

                        if (value == null) return cmp.Op == ExpressionType.NotEqual;
                        if (underlying == typeof(string))
                        {
                            var eq = string.Equals((string)value, (string)cmp.Value, StringComparison.Ordinal);
                            return cmp.Op == ExpressionType.Equal ? eq : !eq;
                        }

                        if (underlying == typeof(bool))
                        {
                            var eq = (bool)value == (bool)cmp.Value;
                            return cmp.Op == ExpressionType.Equal ? eq : !eq;
                        }

                        if (value is double d && double.IsNaN(d)) return cmp.Op == ExpressionType.NotEqual;
                        if (value is float f && float.IsNaN(f)) return cmp.Op == ExpressionType.NotEqual;
                        var c2 = ((IComparable)value).CompareTo(cmp.Value);
                        switch (cmp.Op)
                        {
                            case ExpressionType.Equal: return c2 == 0;
                            case ExpressionType.NotEqual: return c2 != 0;
                            case ExpressionType.LessThan: return c2 < 0;
                            case ExpressionType.LessThanOrEqual: return c2 <= 0;
                            case ExpressionType.GreaterThan: return c2 > 0;
                            case ExpressionType.GreaterThanOrEqual: return c2 >= 0;
                            default: return false;
                        }
                    default:
                        return false;
                }
            }

            private static bool MatchesWithReplacement(Expression body, ParameterExpression param, Expression replacement, Expression original)
            {
                if (ReferenceEquals(body, param)) return StructurallyEqual(replacement, original);
                if (body.NodeType != original.NodeType || body.Type != original.Type) return false;
                switch (body)
                {
                    case ConstantExpression bc when original is ConstantExpression oc:
                        return Equals(bc.Value, oc.Value);
                    case ParameterExpression bp when original is ParameterExpression op:
                        return bp == op;
                    case UnaryExpression bu when original is UnaryExpression ou:
                        return bu.Method == ou.Method && bu.IsLifted == ou.IsLifted && bu.IsLiftedToNull == ou.IsLiftedToNull &&
                            MatchesWithReplacement(bu.Operand, param, replacement, ou.Operand);
                    case BinaryExpression bb when original is BinaryExpression ob:
                        return bb.Method == ob.Method && bb.IsLifted == ob.IsLifted && bb.IsLiftedToNull == ob.IsLiftedToNull &&
                            MatchesWithReplacement(bb.Left, param, replacement, ob.Left) &&
                            MatchesWithReplacement(bb.Right, param, replacement, ob.Right);
                    case ConditionalExpression bcond when original is ConditionalExpression ocond:
                        return MatchesWithReplacement(bcond.Test, param, replacement, ocond.Test) &&
                            MatchesWithReplacement(bcond.IfTrue, param, replacement, ocond.IfTrue) &&
                            MatchesWithReplacement(bcond.IfFalse, param, replacement, ocond.IfFalse);
                    case MemberExpression bm when original is MemberExpression om:
                        if (bm.Member != om.Member) return false;
                        if (bm.Expression == null && om.Expression == null) return true;
                        if (bm.Expression == null || om.Expression == null) return false;
                        return MatchesWithReplacement(bm.Expression, param, replacement, om.Expression);
                    case NewExpression bn when original is NewExpression on:
                        if (bn.Constructor != on.Constructor || bn.Arguments.Count != on.Arguments.Count) return false;
                        for (var i = 0; i < bn.Arguments.Count; i++)
                        {
                            if (!MatchesWithReplacement(bn.Arguments[i], param, replacement, on.Arguments[i])) return false;
                        }

                        return true;
                    case MethodCallExpression bcall when original is MethodCallExpression ocall:
                        if (bcall.Method != ocall.Method || bcall.Arguments.Count != ocall.Arguments.Count) return false;
                        if ((bcall.Object == null) != (ocall.Object == null)) return false;
                        if (bcall.Object != null && !MatchesWithReplacement(bcall.Object, param, replacement, ocall.Object!)) return false;
                        for (var i = 0; i < bcall.Arguments.Count; i++)
                        {
                            if (!MatchesWithReplacement(bcall.Arguments[i], param, replacement, ocall.Arguments[i])) return false;
                        }

                        return true;
                    default:
                        return new Replacer(param, replacement).Visit(body)!.ToString() == original.ToString();
                }
            }

            private static bool StructurallyEqual(Expression a, Expression b)
            {
                if (ReferenceEquals(a, b)) return true;
                if (a.NodeType != b.NodeType || a.Type != b.Type) return false;
                switch (a)
                {
                    case ConstantExpression ac when b is ConstantExpression bc:
                        return Equals(ac.Value, bc.Value);
                    case ParameterExpression ap when b is ParameterExpression bp:
                        return ap == bp;
                    case MemberExpression am when b is MemberExpression bm:
                        if (am.Member != bm.Member) return false;
                        if (am.Expression == null && bm.Expression == null) return true;
                        if (am.Expression == null || bm.Expression == null) return false;
                        return StructurallyEqual(am.Expression, bm.Expression);
                    case UnaryExpression au when b is UnaryExpression bu:
                        return au.Method == bu.Method && StructurallyEqual(au.Operand, bu.Operand);
                    case BinaryExpression ab when b is BinaryExpression bb:
                        return ab.Method == bb.Method && StructurallyEqual(ab.Left, bb.Left) && StructurallyEqual(ab.Right, bb.Right);
                    default:
                        return a.ToString() == b.ToString();
                }
            }

            private sealed class AnalyzedCell
            {
                public AnalyzedCell(CellExpr? expr, Func<object?[], bool>? compiled)
                {
                    Expr = expr;
                    Compiled = compiled;
                }

                public CellExpr? Expr { get; }
                public Func<object?[], bool>? Compiled { get; }
            }

            private abstract class SortedValueEvaluator
            {
                public abstract IndexRangeSet Evaluate(CellExpr expr);

                public static SortedValueEvaluator? Create(Type underlying, object?[] values, int count)
                {
                    if (underlying == typeof(decimal)) return new Typed<decimal>(values, count);
                    if (underlying == typeof(int)) return new Typed<int>(values, count);
                    if (underlying == typeof(long)) return new Typed<long>(values, count);
                    if (underlying == typeof(double)) return new Typed<double>(values, count);
                    if (underlying == typeof(float)) return new Typed<float>(values, count);
                    if (underlying == typeof(short)) return new Typed<short>(values, count);
                    if (underlying == typeof(ushort)) return new Typed<ushort>(values, count);
                    if (underlying == typeof(byte)) return new Typed<byte>(values, count);
                    if (underlying == typeof(sbyte)) return new Typed<sbyte>(values, count);
                    if (underlying == typeof(uint)) return new Typed<uint>(values, count);
                    if (underlying == typeof(ulong)) return new Typed<ulong>(values, count);
                    if (underlying == typeof(DateTime)) return new Typed<DateTime>(values, count);
                    if (underlying == typeof(DateTimeOffset)) return new Typed<DateTimeOffset>(values, count);
                    if (underlying == typeof(TimeSpan)) return new Typed<TimeSpan>(values, count);
                    return null;
                }

                private sealed class Typed<T> : SortedValueEvaluator where T : IComparable<T>
                {
                    private readonly T[] _sorted;

                    public Typed(object?[] values, int count)
                    {
                        _sorted = new T[count];
                        for (var i = 0; i < count; i++) _sorted[i] = (T)values[i]!;
                    }

                    public override IndexRangeSet Evaluate(CellExpr expr) =>
                        IndexRangeSet.EvaluateSorted(expr, _sorted, elementaryBuckets: false);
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
            private readonly RowSet[] _scratch;
            private readonly int[] _path;
            private readonly HashSet<(int, RowSet)> _covered = new HashSet<(int, RowSet)>();
            private Func<int[], bool> _onGap = null!;
            private bool _isStopped;

            /// <param name="columns">The columns.</param>
            /// <param name="rowCount">The number of rows of the table.</param>
            /// <param name="useLower">True to use <see cref="AnalyzedColumn.Lower"/>, false for <see cref="AnalyzedColumn.Upper"/>.</param>
            /// <param name="region">By column, the values that matter.</param>
            /// <param name="work">How much to do before giving up.</param>
            public Search(AnalyzedColumn[] columns, int rowCount, bool useLower, int[][] region, long work)
            {
                var n = columns.Length;
                _matches = new RowSet[n][];
                _scratch = new RowSet[n];
                for (var c = 0; c < n; c++)
                {
                    _matches[c] = useLower ? columns[c].Lower : columns[c].Upper;
                    _scratch[c] = new RowSet(rowCount);
                }

                _region = region;
                _path = new int[n];
                _full = new RowSet[n + 1];
                Work = work;
                _full[n] = RowSet.Full(rowCount);
                for (var c = n - 1; c >= 0; c--)
                {
                    var full = _full[c + 1].Clone();
                    var colMatches = _matches[c];
                    var reg = region[c];
                    for (var i = 0; i < reg.Length; i++) full.IntersectWith(colMatches[reg[i]]);
                    _full[c] = full;
                    Work -= (long)reg.Length * full.Size;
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
                return alone.FirstRow();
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
                var scratch = _scratch[column];
                var colMatches = _matches[column];
                var nextFull = _full[column + 1];
                var hadCoveredBranch = false;

                for (var i = 0; i < region.Length; i++)
                {
                    var value = region[i];
                    scratch.IntersectFrom(rows, colMatches[value]);
                    if (scratch.Overlaps(nextFull))
                    {
                        hadCoveredBranch = true;
                        continue;
                    }

                    if (!known.Contains(scratch))
                    {
                        var copy = scratch.Clone();
                        known.Add(copy);
                        groups.Add((copy, value));
                    }
                }

                var isCovered = true;
                var singleGroup = groups.Count == 1 && !hadCoveredBranch;
                for (var i = 0; i < groups.Count; i++)
                {
                    var (matching, value) = groups[i];
                    _path[column] = singleGroup ? -1 : value;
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

            public bool IsEmpty
            {
                get
                {
                    var bits = _bits;
                    for (var i = 0; i < bits.Length; i++)
                    {
                        if (bits[i] != 0) return false;
                    }

                    return true;
                }
            }

            public static RowSet Full(int capacity)
            {
                var set = new RowSet(capacity);
                var bits = set._bits;
                var fullWords = capacity >> 6;
                for (var i = 0; i < fullWords; i++) bits[i] = ulong.MaxValue;
                var rem = capacity & 63;
                if (rem > 0) bits[fullWords] = (1UL << rem) - 1;
                return set;
            }

            public RowSet Clone() => new RowSet((ulong[])_bits.Clone(), Capacity);

            public void Clear() => Array.Clear(_bits, 0, _bits.Length);

            public void CopyFrom(RowSet other) => Array.Copy(other._bits, _bits, _bits.Length);

            public void IntersectFrom(RowSet a, RowSet b)
            {
                var dst = _bits;
                var ab = a._bits;
                var bb = b._bits;
                for (var i = 0; i < dst.Length; i++) dst[i] = ab[i] & bb[i];
            }

            public void Add(int row) => _bits[row >> 6] |= 1UL << (row & 63);
            public bool Contains(int row) => ((_bits[row >> 6] >> (row & 63)) & 1UL) != 0;

            public void IntersectWith(RowSet other)
            {
                var bits = _bits;
                var ob = other._bits;
                for (var i = 0; i < bits.Length; i++) bits[i] &= ob[i];
            }

            public void UnionWith(RowSet other)
            {
                var bits = _bits;
                var ob = other._bits;
                for (var i = 0; i < bits.Length; i++) bits[i] |= ob[i];
            }

            public bool Overlaps(RowSet other)
            {
                var bits = _bits;
                var ob = other._bits;
                for (var i = 0; i < bits.Length; i++)
                {
                    if ((bits[i] & ob[i]) != 0) return true;
                }

                return false;
            }

            public int FirstRow()
            {
                var bits = _bits;
                for (var w = 0; w < bits.Length; w++)
                {
                    var word = bits[w];
                    if (word != 0) return (w << 6) + BitOps.TrailingZeroCount(word);
                }

                return -1;
            }

            public IEnumerable<int> GetRows()
            {
                var bits = _bits;
                for (var w = 0; w < bits.Length; w++)
                {
                    var word = bits[w];
                    var baseIndex = w << 6;
                    while (word != 0)
                    {
                        yield return baseIndex + BitOps.TrailingZeroCount(word);
                        word &= word - 1;
                    }
                }
            }

            public bool Equals(RowSet? other)
            {
                if (other == null) return false;
                var a = _bits;
                var b = other._bits;
                for (var i = 0; i < a.Length; i++)
                {
                    if (a[i] != b[i]) return false;
                }

                return true;
            }

            public override bool Equals(object? obj) => Equals(obj as RowSet);

            public override int GetHashCode()
            {
                var hash = 17UL;
                var bits = _bits;
                for (var i = 0; i < bits.Length; i++) hash = unchecked((hash ^ bits[i]) * 1099511628211UL);
                return unchecked((int)(hash ^ (hash >> 32)));
            }
        }
    }
}
