using System.Data;
using System.Dynamic;
using System.Globalization;
using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

public class P2TablePerformanceTests
{
    public sealed class SideEffectProbe
    {
        public int Calls;
        public bool Fail() { Calls++; throw new InvalidOperationException("side-effect boom"); }
        public int NextValue => ++Calls;
    }

    private sealed class MutableDictOnly : IDictionary<string, object>
    {
        private readonly Dictionary<string, object> _inner;
        public MutableDictOnly(Dictionary<string, object> inner) => _inner = inner;
        public object this[string key] { get => _inner[key]; set => _inner[key] = value; }
        public ICollection<string> Keys => _inner.Keys;
        public ICollection<object> Values => _inner.Values;
        public int Count => _inner.Count;
        public bool IsReadOnly => false;
        public void Add(string key, object value) => _inner.Add(key, value);
        public void Add(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)_inner).Add(item);
        public void Clear() => _inner.Clear();
        public bool Contains(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)_inner).Contains(item);
        public bool ContainsKey(string key) => _inner.ContainsKey(key);
        public void CopyTo(KeyValuePair<string, object>[] array, int arrayIndex) => ((ICollection<KeyValuePair<string, object>>)_inner).CopyTo(array, arrayIndex);
        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _inner.GetEnumerator();
        public bool Remove(string key) => _inner.Remove(key);
        public bool Remove(KeyValuePair<string, object> item) => ((ICollection<KeyValuePair<string, object>>)_inner).Remove(item);
        public bool TryGetValue(string key, out object value) => _inner.TryGetValue(key, out value);
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _inner.GetEnumerator();
    }

    [Fact]
    public void RowSchema_DataRow_cache_invalidates_on_add_remove_rename_reorder_and_case_sensitivity()
    {
        var schema = new RowSchema(("Code", typeof(string)), ("Amount", typeof(decimal?)), ("Count", typeof(int)));
        var rules = new RuleSet([new Rule("R", "r.Code == \"OK\" && r.Amount == 12.5m && r.Count == 7")]);

        var table = new DataTable();
        table.Columns.Add("Code", typeof(string));
        table.Columns.Add("Amount", typeof(decimal));
        table.Columns.Add("Count", typeof(int));
        var row = table.Rows.Add("OK", 12.5m, 7);

        // Prime cache + verify repeated reads.
        Assert.True(rules.Evaluate(schema.Input("r", row)).AllPassed);
        Assert.True(rules.Evaluate(schema.Input("r", row)).AllPassed);

        // 1. Reorder columns via SetOrdinal.
        table.Columns["Count"].SetOrdinal(0);
        table.Columns["Code"].SetOrdinal(2);
        Assert.True(rules.Evaluate(schema.Input("r", row)).AllPassed);

        // 2. Add an extra column (changes Count).
        table.Columns.Add("Extra", typeof(string));
        row["Extra"] = "ignored";
        Assert.True(rules.Evaluate(schema.Input("r", row)).AllPassed);

        // 3. Remove an optional column (Amount becomes missing -> null).
        table.Columns.Remove("Amount");
        var checkNullAmount = new RuleSet([new Rule("R", "r.Code == \"OK\" && r.Amount == null && r.Count == 7")]);
        Assert.True(checkNullAmount.Evaluate(schema.Input("r", row)).AllPassed);

        // 4. Rename an unrelated column ("Extra") to the previously missing column ("Amount") with same Count!
        table.Columns["Extra"].ColumnName = "Amount";
        row["Amount"] = "12.5";
        Assert.True(rules.Evaluate(schema.Input("r", row)).AllPassed);

        // 5. Rename a required column ("Count") away -> must throw missing required column!
        table.Columns["Count"].ColumnName = "Qty";
        var err = Assert.Throws<ArgumentException>(() => schema.Input("r", row));
        Assert.Contains("Column `Count` has no value", err.Message);

        // Rename back -> succeeds again.
        table.Columns["Qty"].ColumnName = "Count";
        Assert.True(rules.Evaluate(schema.Input("r", row)).AllPassed);

        // 6. Remove and immediately add a different column (same Count, different DataColumn object reference).
        table.Columns.Remove("Amount");
        table.Columns.Add("Other", typeof(string));
        Assert.True(checkNullAmount.Evaluate(schema.Input("r", row)).AllPassed);

        // 7. Case-insensitive fallback column shadowed when another column is renamed to exact case.
        var ciTable = new DataTable();
        ciTable.Columns.Add("code", typeof(string));
        ciTable.Columns.Add("count", typeof(int));
        ciTable.Columns.Add("other", typeof(string));
        ciTable.CaseSensitive = true;
        var ciRow = ciTable.Rows.Add("OLD", 7, "OK");
        var checkOld = new RuleSet([new Rule("R", "r.Code == \"OLD\" && r.Count == 7")]);
        Assert.True(checkOld.Evaluate(schema.Input("r", ciRow)).AllPassed);

        // Renaming "other" to exact-case "Code" must now win over "code"!
        ciTable.Columns["other"].ColumnName = "Code";
        var checkNew = new RuleSet([new Rule("R", "r.Code == \"OK\" && r.Count == 7")]);
        Assert.True(checkNew.Evaluate(schema.Input("r", ciRow)).AllPassed);
    }

    [Fact]
    public void RowSchema_DataRow_cache_invalidates_when_DataTable_Locale_changes()
    {
        var table = new DataTable { Locale = CultureInfo.GetCultureInfo("en-US") };
        table.Columns.Add("i", typeof(int));
        var row = table.Rows.Add(42);

        // Optional column: resolves "i" under en-US, becomes missing (null) under tr-TR where "I" != "i".
        var optionalSchema = new RowSchema(("I", typeof(int?)));
        var checkPresent = new RuleSet([new Rule("R", "r.I == 42")]);
        var checkMissing = new RuleSet([new Rule("R", "r.I == null")]);

        Assert.True(checkPresent.Evaluate(optionalSchema.Input("r", row)).AllPassed);
        table.Locale = CultureInfo.GetCultureInfo("tr-TR");
        Assert.True(checkMissing.Evaluate(optionalSchema.Input("r", row)).AllPassed);
        table.Locale = CultureInfo.GetCultureInfo("en-US");
        Assert.True(checkPresent.Evaluate(optionalSchema.Input("r", row)).AllPassed);

        // Required column: resolves under en-US, throws missing column under tr-TR.
        var requiredSchema = new RowSchema(("I", typeof(int)));
        Assert.True(checkPresent.Evaluate(requiredSchema.Input("r", row)).AllPassed);
        table.Locale = CultureInfo.GetCultureInfo("tr-TR");
        var err = Assert.Throws<ArgumentException>(() => requiredSchema.Input("r", row));
        Assert.Contains("Column `I` has no value", err.Message);
    }

    [Fact]
    public void RowSchema_DataRow_null_argument_throws_ArgumentNullException()
    {
        var schema = new RowSchema(("A", typeof(int)));
        Assert.Throws<ArgumentNullException>(() => schema.Input("r", (DataRow)null));
    }

    [Fact]
    public void RowSchema_IDictionary_Expando_and_non_dictionary_enumerables_preserve_last_key_wins_and_null_handling()
    {
        var schema = new RowSchema(("A", typeof(int)), ("B", typeof(string)), ("C", typeof(decimal?)));
        var rules = new RuleSet([new Rule("R", "r.A == 42 && r.B == \"hi\" && r.C == 3.5m")]);

        // 1. Concrete Dictionary<string, object>
        var concrete = new Dictionary<string, object> { ["A"] = 42, ["B"] = "hi", ["C"] = 3.5m, ["Unused"] = 999 };
        Assert.True(rules.Evaluate(schema.Input("r", concrete)).AllPassed);

        // 2. IDictionary<string, object> that does NOT implement IReadOnlyDictionary (custom + ExpandoObject)
        var dictOnly = new MutableDictOnly(concrete);
        Assert.True(rules.Evaluate(schema.Input("r", dictOnly)).AllPassed);

        dynamic expando = new ExpandoObject();
        expando.A = 42;
        expando.B = "hi";
        expando.C = 3.5m;
        Assert.True(rules.Evaluate(schema.Input("r", (IDictionary<string, object>)expando)).AllPassed);

        // 3. KeyValuePair[] with duplicate keys (last-key-wins), unknown keys, and null key ignored safely.
        KeyValuePair<string, object>[] arrayInput =
        [
            new("A", 1),
            new(null, 999),
            new("Unknown", "x"),
            new("B", "old"),
            new("C", 1.0m),
            new("A", 42),
            new("B", "hi"),
            new("C", 3.5m),
        ];
        Assert.True(rules.Evaluate(schema.Input("r", arrayInput)).AllPassed);

        // 4. List<KeyValuePair<string, object>> with later null/DBNull overriding earlier value on optional columns.
        var listInput = new List<KeyValuePair<string, object>>
        {
            new("A", 42),
            new("B", "first"),
            new("C", 9.9m),
            new("B", null),
            new("C", DBNull.Value),
        };
        var checkNulls = new RuleSet([new Rule("R", "r.A == 42 && r.B == null && r.C == null")]);
        Assert.True(checkNulls.Evaluate(schema.Input("r", listInput)).AllPassed);

        // 5. Lazy IEnumerable<KeyValuePair<string, object>> where later null/DBNull overrides required column -> throws!
        static IEnumerable<KeyValuePair<string, object>> LazyOverride(object lastA)
        {
            yield return new("A", 42);
            yield return new("B", "ok");
            yield return new("A", lastA);
        }

        Assert.Throws<ArgumentException>(() => schema.Input("r", LazyOverride(null)));
        Assert.Throws<ArgumentException>(() => schema.Input("r", LazyOverride(DBNull.Value)));

        // 6. Concurrent RowSchema.Input calls across DataRow, Dictionary, KVP[] share pools/caches cleanly.
        var dt = new DataTable();
        dt.Columns.Add("A", typeof(int));
        dt.Columns.Add("B", typeof(string));
        dt.Columns.Add("C", typeof(decimal));
        var dataRow = dt.Rows.Add(42, "hi", 3.5m);
        Parallel.For(0, 500, i =>
        {
            var input = (i % 3) switch
            {
                0 => schema.Input("r", dataRow),
                1 => schema.Input("r", arrayInput),
                _ => schema.Input("r", dictOnly),
            };
            Assert.True(rules.Evaluate(input).AllPassed);
        });
    }

    [Fact]
    public void ExplainTable_100_rows_parse_only_and_pure_fast_path_match_evaluate_for_all_policies()
    {
        var rows = Enumerable.Range(0, 100)
            .Select(i => new DecisionRow($"R{i}", [$"[{i}..{i + 1})", "> 5", "< 5"], [$"\"L{i}\""]))
            .ToList();

        foreach (var policy in new[] { HitPolicy.First, HitPolicy.Collect, HitPolicy.Unique })
        {
            var table = new DecisionTable
            {
                HitPolicy = policy,
                Inputs = ["order.Total", "order.Quantity", "order.Lines.Count"],
                Outputs = ["Label"],
                Rows = rows,
            };
            var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);
            var order = new Order
            {
                Total = 99.5m,
                Quantity = 10,
                Lines = [new OrderLine { Position = 0 }, new OrderLine { Position = 1 }],
            };

            // Cold ExplainTable + warm ExplainTable must agree completely with Evaluate.
            for (var pass = 0; pass < 2; pass++)
            {
                var explained = engine.ExplainTable("T", ("order", order));
                Assert.Equal(100, explained.Count);
                for (var i = 0; i < 99; i++)
                {
                    Assert.Equal(MatchStatus.NotMatched, explained[i].Status);
                    Assert.Equal([MatchStatus.NotMatched, MatchStatus.NotEvaluated, MatchStatus.NotEvaluated],
                        explained[i].Cells.Select(c => c.Status));
                }

                Assert.Equal(MatchStatus.Matched, explained[99].Status);
                Assert.Equal([MatchStatus.Matched, MatchStatus.Matched, MatchStatus.Matched],
                    explained[99].Cells.Select(c => c.Status));
            }
        }
    }

    [Fact]
    public void ExplainTable_preserves_ExplainErrors_false_side_effect_single_run_and_pure_fault_explanations()
    {
        // 1. ExplainErrors = false: pure fault reports CellFailure with Failure == null; side-effecting call runs ONCE.
        var quietOptions = new RuleEngineOptions { ExplainErrors = false };
        var pureTable = new DecisionTable
        {
            Inputs = ["order.Quantity", "order.Number"],
            Rows = [new("R1", ["> 0", "_.Length > 1"], [])],
        };
        var quietPure = new RuleEngine([new Workflow { WorkflowName = "QP", DecisionTable = pureTable }], quietOptions);
        var quietExplained = quietPure.ExplainTable("QP", ("order", new Order { Quantity = 5, Number = null }));
        Assert.Equal(MatchStatus.Faulted, quietExplained[0].Status);
        Assert.Equal([MatchStatus.Matched, MatchStatus.Faulted], quietExplained[0].Cells.Select(c => c.Status));
        Assert.NotNull(quietExplained[0].Cells[1].Error);
        Assert.Null(quietExplained[0].Cells[1].Error.Failure);
        Assert.IsType<NullReferenceException>(quietExplained[0].Cells[1].Error.InnerException);

        // 2. ExplainErrors = true: pure fault on null dereference IS explained with ExpressionFailure.
        var loudPure = new RuleEngine([new Workflow { WorkflowName = "LP", DecisionTable = pureTable }]);
        var loudExplained = loudPure.ExplainTable("LP", ("order", new Order { Quantity = 5, Number = null }));
        Assert.Equal(MatchStatus.Faulted, loudExplained[0].Status);
        var cellErr = loudExplained[0].Cells[1].Error;
        Assert.NotNull(cellErr);
        Assert.NotNull(cellErr.Failure);
        Assert.Equal("Row 1 `R1`, input `order.Number`, cell `_.Length > 1`: `order.Number` is null, so `.Length` cannot be read.", cellErr.Message);

        // 3. Impure method call & hand-written getter execute ONCE under both ExplainErrors = true and false!
        foreach (var explain in new[] { true, false })
        {
            var probe1 = new SideEffectProbe();
            var failTable = new DecisionTable
            {
                Inputs = ["p"],
                Rows = [new("Fail", ["_.Fail()"], []), new("Next", [""], [])],
            };
            var failEngine = new RuleEngine([new Workflow { WorkflowName = "F", DecisionTable = failTable }],
                new RuleEngineOptions { ExplainErrors = explain });
            var failExplained = failEngine.ExplainTable("F", ("p", probe1));
            Assert.Equal(1, probe1.Calls);
            Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], failExplained.Select(r => r.Status));

            // Hand-written stateful property getter in Collect table must execute once per evaluated row.
            var probe2 = new SideEffectProbe();
            var getterTable = new DecisionTable
            {
                HitPolicy = HitPolicy.Collect,
                Inputs = ["p.NextValue"],
                Rows = [new("First", ["1"], []), new("Second", ["2"], [])],
            };
            var getterEngine = new RuleEngine([new Workflow { WorkflowName = "G", DecisionTable = getterTable }],
                new RuleEngineOptions { ExplainErrors = explain });
            var getterExplained = getterEngine.ExplainTable("G", ("p", probe2));
            Assert.Equal(2, probe2.Calls);
            Assert.Equal([MatchStatus.Matched, MatchStatus.Matched], getterExplained.Select(r => r.Status));
        }

        // 4. Invalid cell later in a row still faults the row without running earlier side-effecting cells!
        var probe3 = new SideEffectProbe();
        var invalidLater = new DecisionTable
        {
            Inputs = ["p", "x"],
            Rows = [new("Bad", ["_.Fail()", "not_a_valid_symbol"], []), new("Rest", ["", ""], [])],
        };
        var badEngine = new RuleEngine([new Workflow { WorkflowName = "B", DecisionTable = invalidLater }]);
        var badExplained = badEngine.ExplainTable("B", ("p", probe3), ("x", 1));
        Assert.Equal(0, probe3.Calls);
        Assert.Equal([MatchStatus.NotEvaluated, MatchStatus.Faulted], badExplained[0].Cells.Select(c => c.Status));
        Assert.Equal(MatchStatus.NotEvaluated, badExplained[1].Status);
    }

    [Fact]
    public void ExplainTable_custom_compiler_throwing_RuleExpressionException_returns_Faulted_cell()
    {
        foreach (var explain in new[] { true, false })
        {
            var thrown = 0;
            var options = new RuleEngineOptions
            {
                ExplainErrors = explain,
                ExpressionCompiler = lambda =>
                {
                    var body = lambda.Body;
                    while (body is BlockExpression block) body = block.Result;
                    if (body.ToString().Contains("Quantity"))
                    {
                        thrown++;
                        throw new RuleExpressionException("custom", new InvalidOperationException("rejected by custom compiler"));
                    }

                    return lambda.Compile();
                },
            };

            var order = new Order { Total = 1m, Quantity = 1 };

            // 1. Failing cell is cell 0 (uses order.Quantity).
            var tableCell0 = new DecisionTable
            {
                Inputs = ["order.Quantity", "order.Total"],
                Rows = [new("R1", ["> 0", "> 0"], []), new("R2", ["", ""], [])],
            };
            var engine0 = new RuleEngine([new Workflow { WorkflowName = "C0", DecisionTable = tableCell0 }], options);
            var explained0 = engine0.ExplainTable("C0", ("order", order));
            Assert.True(thrown > 0);
            Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained0.Select(r => r.Status));
            Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained0[0].Cells.Select(c => c.Status));
            var err0 = explained0[0].Cells[0].Error;
            Assert.NotNull(err0);
            Assert.IsType<RuleExpressionException>(err0.InnerException);
            Assert.Contains("rejected by custom compiler", err0.Message);

            // 2. Failing cell is cell 1 AFTER cell 0 evaluates false: must still fault cell 1 and mark cell 0 NotEvaluated!
            var beforeSecond = thrown;
            var tableCell1 = new DecisionTable
            {
                Inputs = ["order.Total", "order.Quantity"],
                Rows = [new("R1", ["> 10", "> 0"], []), new("R2", ["", ""], [])],
            };
            var engine1 = new RuleEngine([new Workflow { WorkflowName = "C1", DecisionTable = tableCell1 }], options);
            var explained1 = engine1.ExplainTable("C1", ("order", order));
            Assert.True(thrown > beforeSecond);
            Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained1.Select(r => r.Status));
            Assert.Equal([MatchStatus.NotEvaluated, MatchStatus.Faulted], explained1[0].Cells.Select(c => c.Status));
            var err1 = explained1[0].Cells[1].Error;
            Assert.NotNull(err1);
            Assert.IsType<RuleExpressionException>(err1.InnerException);
            Assert.Contains("rejected by custom compiler", err1.Message);
        }
    }
}
