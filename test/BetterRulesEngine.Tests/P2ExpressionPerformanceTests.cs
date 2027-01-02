using System.Dynamic;

namespace BetterRulesEngine.Tests;

/// <summary>Correctness and regression tests for P2 expression optimizations (P2-1, P2-3, P2-4, P2-6, P2-7).</summary>
public class P2ExpressionPerformanceTests
{
    public sealed class SideEffectTarget
    {
        public int Calls { get; private set; }
        public string Boom()
        {
            Calls++;
            throw new InvalidOperationException("target evaluated");
        }

        public string Get(string value)
        {
            Calls++;
            return value;
        }
    }

    public readonly struct CustomMoney
    {
        public decimal Amount { get; }
        public CustomMoney(decimal amount) => Amount = amount;
        public static implicit operator CustomMoney(int value) => new(value);
        public static bool operator >(CustomMoney a, CustomMoney b) => a.Amount > b.Amount;
        public static bool operator <(CustomMoney a, CustomMoney b) => a.Amount < b.Amount;
    }

    public sealed class MoneyHost
    {
        public CustomMoney Balance { get; set; }
        public byte Small { get; set; }
        public decimal? MaybeDec { get; set; }
        public List<decimal?> NullableDecimals { get; set; }
        public decimal?[] NullableDecimalArray { get; set; }
        public HashSet<int> IntSet { get; set; }
        public IEnumerable<int> IntSeq { get; set; }
    }

    private static RuleEngine CreateEngine(bool otherCompiler) =>
        new((otherCompiler ? new RuleEngineOptions { ExpressionCompiler = e => e.Compile() } : new RuleEngineOptions())
            .AddTypes(typeof(OrderStatus)));

    // --- P2-3: Constant ExpressionUtils.CheckContains & NewArrayInit.Contains lowering ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Constant_CheckContains_lowering_preserves_all_edge_cases(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);

        var cases = new (string List, string Target, bool Expected)[]
        {
            ("", "a", false),
            ("", "", false),
            ("", null, false),
            (",,,", "a", false),
            (",,,", "", false),
            (",,,", null, false),
            ("a", "a", true),
            ("a", "A", false),
            ("a", "", false),
            ("a", null, false),
            (",a,", "a", true),
            (",a,", "", false),
            (",a,", null, false),
            ("a,,b", "b", true),
            ("a,,b", "", false),
            (" a , b ", " a ", true),
            (" a , b ", "a", false),
            ("a,b,c,d", "d", true),
            ("a,b,c,d", "e", false),
            ("a,b,c,d,e,f", "e", true),
            ("a,b,c,d,e,f", "z", false),
            ("a,b,c,d,e,f", "", false),
            ("a,b,c,d,e,f", null, false),
            ("dup,dup,dup,dup,dup", "dup", true),
            ("dup,dup,dup,dup,dup", "other", false),
        };

        foreach (var (list, target, expected) in cases)
        {
            var expr = $"ExpressionUtils.CheckContains(s, \"{list}\")";
            Assert.Equal(expected, engine.EvaluateExpression<bool>(expr, RuleInput.Of<string>("s", target)));
        }

        // Target expression MUST still execute (once!) even when valList is empty or only commas.
        var probe1 = new SideEffectTarget();
        var ex1 = Assert.Throws<RuleException>(() => engine.EvaluateExpression<bool>("ExpressionUtils.CheckContains(t.Boom(), \"\")", ("t", probe1)));
        Assert.IsType<InvalidOperationException>(ex1.InnerException);

        var probe2 = new SideEffectTarget();
        var ex2 = Assert.Throws<RuleException>(() => engine.EvaluateExpression<bool>("ExpressionUtils.CheckContains(t.Boom(), \",,,\")", ("t", probe2)));
        Assert.IsType<InvalidOperationException>(ex2.InnerException);

        // Multi-item (N = 2..4 and N >= 5) evaluates target exactly once!
        var probe3 = new SideEffectTarget();
        Assert.True(engine.EvaluateExpression<bool>("ExpressionUtils.CheckContains(t.Get(\"c\"), \"a,b,c,d\")", ("t", probe3)));
        Assert.Equal(1, probe3.Calls);

        var probe4 = new SideEffectTarget();
        Assert.True(engine.EvaluateExpression<bool>("ExpressionUtils.CheckContains(t.Get(\"e\"), \"a,b,c,d,e,f\")", ("t", probe4)));
        Assert.Equal(1, probe4.Calls);

        // Shape-sharing across rules with different constant CheckContains lists
        var rules = new RuleSet(
        [
            new Rule("R1", "ExpressionUtils.CheckContains(s, \"US,CA,UK\")"),
            new Rule("R2", "ExpressionUtils.CheckContains(s, \"DE,FR,IT\")"),
            new Rule("R3", "ExpressionUtils.CheckContains(s, \"A,B,C,D,E\")"),
            new Rule("R4", "ExpressionUtils.CheckContains(s, \"F,G,H,I,J,K\")"),
        ]);
        var res = rules.Evaluate(("s", "FR")).ThrowIfErrors();
        Assert.Equal([false, true, false, false], res.Select(r => r.IsSuccess));
        var res2 = rules.Evaluate(("s", "J")).ThrowIfErrors();
        Assert.Equal([false, false, false, true], res2.Select(r => r.IsSuccess));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Constant_NewArrayInit_Contains_lowering_covers_strings_nulls_numbers_enums_decimals_and_NaN(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);

        // Strings: N = 0, 1, 2..4, >= 5, with and without null
        Assert.False(engine.EvaluateExpression<bool>("new string[] { }.Contains(s)", RuleInput.Of<string>("s", "a")));
        Assert.True(engine.EvaluateExpression<bool>("new[] { \"US\" }.Contains(s)", ("s", "US")));
        Assert.False(engine.EvaluateExpression<bool>("new[] { \"US\" }.Contains(s)", ("s", "us")));
        Assert.True(engine.EvaluateExpression<bool>("new[] { \"US\", \"CA\", \"UK\" }.Contains(s)", ("s", "CA")));
        Assert.False(engine.EvaluateExpression<bool>("new[] { \"US\", \"CA\", \"UK\" }.Contains(s)", RuleInput.Of<string>("s", null)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { \"US\", null, \"UK\" }.Contains(s)", RuleInput.Of<string>("s", null)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { \"A\", \"B\", \"C\", \"D\", \"E\" }.Contains(s)", ("s", "D")));
        Assert.False(engine.EvaluateExpression<bool>("new[] { \"A\", \"B\", \"C\", \"D\", \"E\" }.Contains(s)", RuleInput.Of<string>("s", null)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { \"A\", \"B\", \"C\", \"D\", null }.Contains(s)", RuleInput.Of<string>("s", null)));

        // Primitives, decimals (scale equality), enums
        Assert.True(engine.EvaluateExpression<bool>("new[] { 10, 20, 30 }.Contains(n)", ("n", 20)));
        Assert.False(engine.EvaluateExpression<bool>("new[] { 10, 20, 30 }.Contains(n)", ("n", 25)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { 1, 2, 3, 4, 5, 6 }.Contains(n)", ("n", 6)));
        Assert.False(engine.EvaluateExpression<bool>("new[] { 1, 2, 3, 4, 5, 6 }.Contains(n)", ("n", 9)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { 1.0m, 2.5m, 3.0m }.Contains(d)", ("d", 1.00m)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { 1m, 2m, 3m, 4m, 5m }.Contains(d)", ("d", 5.00m)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { OrderStatus.Draft, OrderStatus.Paid }.Contains(order.Status)", ("order", Order.Sample())));
        Assert.False(engine.EvaluateExpression<bool>("new[] { OrderStatus.Draft, OrderStatus.Closed }.Contains(order.Status)", ("order", Order.Sample())));

        // Double NaN inside constant array matches double.NaN just like Enumerable.Contains (EqualityComparer<double>.Default)
        Assert.True(engine.EvaluateExpression<bool>("new[] { double.NaN }.Contains(d)", ("d", double.NaN)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { 1.0, double.NaN }.Contains(d)", ("d", double.NaN)));
        Assert.True(engine.EvaluateExpression<bool>("new[] { 1.0, 2.0, 3.0, 4.0, double.NaN }.Contains(d)", ("d", double.NaN)));
        Assert.False(engine.EvaluateExpression<bool>("new[] { 1.0, 2.0 }.Contains(d)", ("d", double.NaN)));

        // Non-constant array element must NOT be mis-lowered
        Assert.True(engine.EvaluateExpression<bool>("new[] { a, b }.Contains(target)", ("a", 3), ("b", 7), ("target", 7)));

        // Target evaluated exactly once (including empty constant array)
        var probe = new SideEffectTarget();
        Assert.True(engine.EvaluateExpression<bool>("new[] { \"A\", \"B\", \"C\" }.Contains(t.Get(\"B\"))", ("t", probe)));
        Assert.Equal(1, probe.Calls);

        var probeEmpty = new SideEffectTarget();
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() =>
            engine.EvaluateExpression<bool>("new string[] { }.Contains(t.Boom())", ("t", probeEmpty))).InnerException);
    }

    // --- P2-4: CachingPromoter, DynamicLinqLanguage, ReflectionGuard ---

    [Fact]
    public void CachingPromoter_and_DynamicLinqLanguage_preserve_implicit_ops_value_checks_and_case_sensitivity()
    {
        var opts = new RuleEngineOptions().AddTypes(typeof(CustomMoney), typeof(MoneyHost));
        var engine1 = new RuleEngine(opts);
        var engine2 = new RuleEngine(opts); // shares structurally cached ParsingConfig
        var caseSensitive = new RuleEngine(new RuleEngineOptions { CaseSensitive = true }.AddTypes(typeof(Order)));

        var host = new MoneyHost { Balance = new CustomMoney(100m), Small = 5 };
        // Repeated user-defined implicit conversion (int -> CustomMoney) + value-dependent byte comparison
        Assert.True(engine1.EvaluateExpression<bool>("h.Balance > 50 && h.Small < 10 && h.Small < 500", ("h", host)));
        Assert.True(engine2.EvaluateExpression<bool>("h.Balance > 20 && h.Small == 5", ("h", host)));

        // Case-sensitive engine MUST NOT share a case-insensitive ParsingConfig
        Assert.Equal(40, engine1.EvaluateExpression<int>("order.quantity", ("order", Order.Sample())));
        Assert.Throws<RuleExpressionException>(() => caseSensitive.EvaluateExpression<int>("order.quantity", ("order", Order.Sample())));
        Assert.Equal(40, caseSensitive.EvaluateExpression<int>("order.Quantity", ("order", Order.Sample())));

        // Dynamic ExpandoObject types remain isolated and work cleanly across engines
        dynamic exp = new ExpandoObject();
        exp.Score = 42;
        Assert.Equal(42, engine1.EvaluateExpression<int>("e.Score", ("e", (object)exp)));
    }

    // --- P2-6: FastCompiler / FrameLambda / WhereMerger IL wins ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void String_null_checks_nullable_constants_boxed_bools_and_nullable_decimal_sum_match_clr(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);

        // string == null / string != null in both branch and value contexts
        Assert.True(engine.EvaluateExpression<bool>("s == null", RuleInput.Of<string>("s", null)));
        Assert.False(engine.EvaluateExpression<bool>("s != null", RuleInput.Of<string>("s", null)));
        Assert.False(engine.EvaluateExpression<bool>("s == null", ("s", "ok")));
        Assert.True(engine.EvaluateExpression<bool>("s != null", ("s", "ok")));
        Assert.True(engine.EvaluateExpression<bool>("null == s || s == \"ok\"", RuleInput.Of<string>("s", null)));
        Assert.True(engine.EvaluateExpression<bool>("s != null && s.Length == 2", ("s", "ok")));
        Assert.False(engine.EvaluateExpression<bool>("s != null && s.Length == 2", RuleInput.Of<string>("s", null)));

        // Nullable constant comparisons and arithmetic (skip Nullable<T> wrap/HasValue on constant operand)
        var orderWithDeposit = new Order { Deposit = 200m, Total = 150m };
        var orderNullDeposit = new Order { Deposit = null, Total = 150m };
        var rules = new RuleSet(
        [
            new Rule("Gt", "order.Deposit > 100m"),
            new Rule("Eq", "order.Deposit == 200m"),
            new Rule("Ne", "order.Deposit != 200m"),
            new Rule("VsProp", "order.Deposit > order.Total"),
            new Rule("Add", "(order.Deposit + 50m) == 250m"),
            new Rule("BoxedTrue", "true") { LocalParams = [new ScopedParam("flag", "order.Total > 0m")], Output = "object(flag)" },
            new Rule("BoxedFalse", "true") { LocalParams = [new ScopedParam("flag", "order.Total < 0m")], Output = "object(flag)" },
        ], otherCompiler ? new RuleEngineOptions { ExpressionCompiler = e => e.Compile() } : null);

        var r1 = rules.Evaluate(("order", orderWithDeposit)).ThrowIfErrors();
        Assert.Equal([true, true, false, true, true, true, true], r1.Select(r => r.IsSuccess));
        Assert.Equal(true, r1["BoxedTrue"].Output);
        Assert.Equal(false, r1["BoxedFalse"].Output);

        var r2 = rules.Evaluate(("order", orderNullDeposit)).ThrowIfErrors();
        Assert.Equal([false, false, true, false, false, true, true], r2.Select(r => r.IsSuccess));

        // Nullable decimal? Sum skipping nulls (array, list, all-null, empty)
        var host = new MoneyHost
        {
            NullableDecimals = [null, 1.25m, null, 2.75m, null],
            NullableDecimalArray = [null, 10.5m, null, 4.5m],
        };
        Assert.Equal(4.00m, engine.EvaluateExpression<decimal?>("h.NullableDecimals.Sum(x => x)", ("h", host)));
        Assert.Equal(15.0m, engine.EvaluateExpression<decimal?>("h.NullableDecimalArray.Sum(x => x)", ("h", host)));
        Assert.Equal(0m, engine.EvaluateExpression<decimal?>("h.NullableDecimals.Sum(x => x)", ("h", new MoneyHost { NullableDecimals = [null, null] })));
        Assert.Equal(0m, engine.EvaluateExpression<decimal?>("h.NullableDecimals.Sum(x => x)", ("h", new MoneyHost { NullableDecimals = [] })));
    }

    [Fact]
    public void Hoisted_loop_immutable_value_slots_and_mutable_structs_behave_correctly()
    {
        var engine = new RuleEngine(new RuleEngineOptions().AddTypes(typeof(OptimizationEdgeCaseTests.Counter)));

        // Immutable value-type slot used only inside loop: empty list/array with null slot must NOT unbox/throw
        var rules = new RuleSet(
        [
            new Rule("List", "xs.Any(i => i > limit)"),
            new Rule("Arr", "arr.Count(i => i > limit) > 0"),
            new Rule("ListVal", "xs.Count(i => i > limit) == 2"),
            new Rule("ArrVal", "arr.Sum(i => i + limit) == 16"),
        ]);

        var emptyRes = rules.Evaluate(("xs", new List<int>()), ("arr", Array.Empty<int>()), RuleInput.OfType("limit", typeof(int)));
        Assert.Equal(RuleStatus.Failed, emptyRes["List"].Status);
        Assert.Equal(RuleStatus.Failed, emptyRes["Arr"].Status);

        var nonEmptyRes = rules.Evaluate(("xs", new List<int> { 1, 5, 8 }), ("arr", new[] { 2, 4 }), ("limit", 5)).ThrowIfErrors();
        Assert.True(nonEmptyRes["List"].IsSuccess);
        Assert.False(nonEmptyRes["Arr"].IsSuccess);
        Assert.False(nonEmptyRes["ListVal"].IsSuccess); // only 8 > 5
        Assert.True(nonEmptyRes["ArrVal"].IsSuccess);   // (2+5)+(4+5) = 16

        // Mutable struct slot inside loop MUST still get a fresh copy per iteration!
        Assert.True(engine.EvaluateExpression<bool>(
            "xs.All(i => c.Increment() && c.Value == 1)",
            ("xs", new List<int> { 1, 2, 3 }),
            ("c", new OptimizationEdgeCaseTests.Counter())));
        Assert.True(engine.EvaluateExpression<bool>(
            "arr.All(i => c.Increment() && c.Value == 1)",
            ("arr", new[] { 1, 2, 3 }),
            ("c", new OptimizationEdgeCaseTests.Counter())));
    }

    [Fact]
    public void Typed_Compile_fallbacks_and_ReadAsWhere_unwrapping_work_on_non_list_and_List_subclasses()
    {
        var engine = new RuleEngine();
        var host = new MoneyHost
        {
            IntSet = new HashSet<int> { 1, 5, 9 },
            IntSeq = Enumerable.Range(1, 5),
        };

        // 0-slot captured predicate on HashSet<T> (TypedLazyFallback.Any0/Count0/First0/FirstOrDefault0)
        var any0 = engine.Compile<MoneyHost, bool>("h.IntSet.Any(x => x > 7)", "h");
        var all0 = engine.Compile<MoneyHost, bool>("h.IntSet.All(x => x > 0)", "h");
        var count0 = engine.Compile<MoneyHost, int>("h.IntSet.Count(x => x >= 5)", "h");
        var first0 = engine.Compile<MoneyHost, int>("h.IntSeq.First(x => x > 3)", "h");
        var firstDef0 = engine.Compile<MoneyHost, int>("h.IntSeq.FirstOrDefault(x => x > 99)", "h");
        var sum0 = engine.Compile<MoneyHost, int>("h.IntSeq.Sum(x => x * 2)", "h");

        Assert.True(any0(host));
        Assert.True(all0(host));
        Assert.Equal(2, count0(host));
        Assert.Equal(4, first0(host));
        Assert.Equal(0, firstDef0(host));
        Assert.Equal(30, sum0(host));

        // 1-slot captured predicate on HashSet<T> / IEnumerable<T> (TypedLazyFallback.Any1/All1/Count1/First1/FirstOrDefault1)
        var any1 = engine.Compile<MoneyHost, int, bool>("h.IntSet.Any(x => x > min)", "h", "min");
        var all1 = engine.Compile<MoneyHost, int, bool>("h.IntSet.All(x => x >= min)", "h", "min");
        var count1 = engine.Compile<MoneyHost, int, int>("h.IntSet.Count(x => x >= min)", "h", "min");
        var first1 = engine.Compile<MoneyHost, int, int>("h.IntSeq.First(x => x > min)", "h", "min");
        var firstDef1 = engine.Compile<MoneyHost, int, int>("h.IntSeq.FirstOrDefault(x => x > min)", "h", "min");

        Assert.True(any1(host, 8));
        Assert.False(any1(host, 10));
        Assert.True(all1(host, 1));
        Assert.Equal(2, count1(host, 5));
        Assert.Equal(4, first1(host, 3));
        Assert.Equal(0, firstDef1(host, 10));

        // List<T> subclass (Doubled) with Where / Select fusion through FastCompiler unwrapped ReadAsWhere
        var doubled = new FrameLinqTests.Doubled { 1, 2, 3 };
        var whereAny = engine.Compile<List<int>, bool>("xs.Where(x => x > 2).Any()", "xs");
        var selectSum = engine.Compile<List<int>, int>("xs.Select(x => x * 10).Sum()", "xs");
        Assert.Equal(doubled.Where(x => x > 2).Any(), whereAny(doubled));
        Assert.Equal(doubled.Select(x => x * 10).Sum(), selectSum(doubled));
        Assert.Equal(new List<int> { 1, 2, 3 }.Where(x => x > 2).Any(), whereAny(new List<int> { 1, 2, 3 }));
        Assert.Equal(new List<int> { 1, 2, 3 }.Select(x => x * 10).Sum(), selectSum(new List<int> { 1, 2, 3 }));
    }

    [Fact]
    public void FrameLambda_hoists_single_captured_reference_or_nullable_slot_without_breaking_null_value_slots()
    {
        var engine = CreateEngine(otherCompiler: true);
        var order = Order.Sample();

        // Single captured reference slot (order) inside loop
        Assert.True(engine.EvaluateExpression<bool>("order.Lines.Any(l => l.Position < order.Quantity)", ("order", order)));
        // Single captured nullable slot (limit) inside loop
        Assert.True(engine.EvaluateExpression<bool>("xs.Any(x => x > limit)", ("xs", new List<int> { 1, 5, 10 }), RuleInput.Of<int?>("limit", 4)));
        Assert.False(engine.EvaluateExpression<bool>("xs.Any(x => x > limit)", ("xs", new List<int> { 1, 5, 10 }), RuleInput.Of<int?>("limit", null)));
        // Non-nullable value-type slot with empty list & null frame value must NOT throw
        var rules = new RuleSet([new Rule("R", "xs.Any(x => x > limit)")], new RuleEngineOptions { ExpressionCompiler = e => e.Compile() });
        Assert.Equal(RuleStatus.Failed, rules.Evaluate(("xs", new List<int>()), RuleInput.OfType("limit", typeof(int)))["R"].Status);
    }

    // --- P2-7: TracedExpression flat slots & ExpressionScope.CollectLate ---

    [Fact]
    public void TracedExpression_flat_slots_attribute_loop_and_nested_loop_failures_accurately()
    {
        var engine = new RuleEngine(new RuleEngineOptions { ExplainErrors = true });

        // Loop failing after many iterations (exercises flat slot reuse across 500 iterations!)
        var manyLines = Enumerable.Range(0, 500)
            .Select(i => new OrderLine { LineId = $"L{i}", Position = i, Sku = i == 499 ? null : $"SKU-{i}" })
            .ToList();
        var bigOrder = new Order { Number = "BIG", Lines = manyLines };

        var ex = Assert.Throws<RuleException>(() => engine.EvaluateExpression<bool>("order.Lines.All(l => l.Sku.Length > 0)", ("order", bigOrder)));
        Assert.IsType<NullReferenceException>(ex.InnerException);
        Assert.NotNull(ex.Failure);
        Assert.Contains("order.Lines[499]", ex.Failure.Message);
        Assert.Contains("l.Sku", ex.Failure.Message);

        // Nested loop failure attribution
        var order = Order.Sample();
        var nestedEx = Assert.Throws<RuleException>(() =>
            engine.EvaluateExpression<bool>("order.Shipments.Any(s => order.Lines.Any(l => l.Sku.StartsWith(s.Sku)))", ("order", order)));
        Assert.IsType<NullReferenceException>(nestedEx.InnerException);
        Assert.NotNull(nestedEx.Failure);
        Assert.Contains("order.Lines[3]", nestedEx.Failure.Message);
        Assert.Contains("order.Shipments[0]", nestedEx.Failure.Message);
    }

    [Fact]
    public void CollectLate_identifies_untyped_slot_references_with_exact_word_and_dot_boundaries()
    {
        var workflow = new Workflow
        {
            WorkflowName = "W",
            Rules =
            [
                new Rule("R1", "true") { Output = "ORDER.Total > 10" },
                new Rule("R2", "true") { Output = "x.order > 10" },
                new Rule("R3", "true") { Output = "x.myorder + x.order2 + x._order + x.order_1 > 0" },
                new Rule("R4", "true") { Output = "x.order + order.Total > 0" },
            ],
        };
        var engine = new RuleEngine([workflow]);
        RuleInput[] untypedInputs =
        [
            RuleInput.OfType("order", typeof(object)),
            RuleInput.OfType("x", typeof(object)),
        ];

        var refs = engine.GetRuleReferences("W", untypedInputs).ToDictionary(r => r.RuleName);

        // "order" matched at start and case-insensitively
        Assert.Contains("order", refs["R1"].Inputs);
        Assert.DoesNotContain("x", refs["R1"].Inputs);

        // "x.order" MUST NOT match slot "order" (preceded by '.')
        Assert.Contains("x", refs["R2"].Inputs);
        Assert.DoesNotContain("order", refs["R2"].Inputs);

        // "myorder", "order2", "_order", "order_1" MUST NOT match slot "order"
        Assert.Contains("x", refs["R3"].Inputs);
        Assert.DoesNotContain("order", refs["R3"].Inputs);

        // "x.order + order.Total" matches BOTH "x" and "order"
        Assert.Contains("x", refs["R4"].Inputs);
        Assert.Contains("order", refs["R4"].Inputs);
    }

    public sealed class ThrowingToStringProbe
    {
        public int ToStringCalls { get; private set; }

        public override string ToString()
        {
            ToStringCalls++;
            throw new InvalidOperationException("ToString side effect");
        }
    }

    [Theory]
    [InlineData("string.Concat(_) == \"x\"")]
    [InlineData("\"prefix\" + _ == \"x\"")]
    [InlineData("string.Format(\"{0}\", _) == \"x\"")]
    public void ConditionCache_treats_string_object_overloads_as_impure_so_ExplainTable_runs_ToString_once(string cell)
    {
        var table = new DecisionTable
        {
            Inputs = ["probe"],
            Rows = [new("R1", [cell], []), new("R2", [""], [])],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);
        var probe = new ThrowingToStringProbe();

        var explained = engine.ExplainTable("T", ("probe", probe));

        Assert.Equal(1, probe.ToStringCalls);
        Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained.Select(r => r.Status));
        Assert.IsType<InvalidOperationException>(explained[0].Cells[0].Error?.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Explicit_bool_boxing_preserves_distinct_reference_identity(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);
        var box = engine.Compile<bool, object>("object(flag)", "flag");

        var t1 = box(true);
        var t2 = box(true);
        var f1 = box(false);
        var f2 = box(false);

        Assert.Equal(true, t1);
        Assert.Equal(true, t2);
        Assert.False(ReferenceEquals(t1, t2));
        Assert.Equal(false, f1);
        Assert.Equal(false, f2);
        Assert.False(ReferenceEquals(f1, f2));
    }

    [Fact]
    public void ConditionCache_handles_long_flat_binary_chains_without_stack_overflow()
    {
        var chain1000 = string.Join(" || ", Enumerable.Range(100, 1000).Select(i => $"_ == {i}"));
        var chain2500 = string.Join(" || ", Enumerable.Range(100, 2500).Select(i => $"_ == {i}"));

        // ExplainTable checks all rows upfront via ConditionCache.Check (iterative IsPureExpression) on all TFMs.
        var table = new DecisionTable
        {
            Inputs = ["x"],
            Rows =
            [
                new("Short", ["_ == 1"], []),
                new("Deep", [chain2500], []),
            ],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);
        var shortExplained = engine.ExplainTable("T", ("x", 1));
        Assert.Equal([MatchStatus.Matched, MatchStatus.NotEvaluated], shortExplained.Select(r => r.Status));

        // Full compile + evaluate on a 1,000-term chain across all TFMs (including net48).
        var evalTable = new DecisionTable
        {
            Inputs = ["x"],
            Rows = [new("Eval1000", [chain1000], [])],
        };
        var evalEngine = new RuleEngine([new Workflow { WorkflowName = "E", DecisionTable = evalTable }]);
        Assert.Equal(MatchStatus.Matched, evalEngine.ExplainTable("E", ("x", 1099))[0].Status);
        Assert.True(evalEngine.EvaluateExpression<bool>(chain1000.Replace("_", "x"), ("x", 1099)));

#if !NETFRAMEWORK
        // On .NET 8/10 (FastCompiler), also compile + evaluate the full 2,500-term chain end-to-end.
        Assert.Equal(MatchStatus.Matched, engine.ExplainTable("T", ("x", 2599))[1].Status);
        Assert.True(engine.EvaluateExpression<bool>(chain2500.Replace("_", "x"), ("x", 2599)));
#endif
    }

    public sealed class ThrowingDynamicClassProbe : System.Linq.Dynamic.Core.DynamicClass
    {
        public int ValueCalls { get; private set; }

        public int Value
        {
            get
            {
                ValueCalls++;
                throw new InvalidOperationException("DynamicClass getter side effect");
            }
        }
    }

    [Fact]
    public void ConditionCache_treats_user_DynamicClass_subclass_as_impure_so_ExplainTable_runs_getter_once()
    {
        var table = new DecisionTable
        {
            Inputs = ["probe"],
            Rows = [new("R1", ["_.Value > 0"], []), new("R2", [""], [])],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);
        var probe = new ThrowingDynamicClassProbe();

        var explained = engine.ExplainTable("T", ("probe", probe));

        Assert.Equal(1, probe.ValueCalls);
        Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained.Select(r => r.Status));
        Assert.IsType<InvalidOperationException>(explained[0].Cells[0].Error?.InnerException);
        Assert.NotNull(explained[0].Cells[0].Error?.Failure);

        // Generated ExpandoObject and RowSchema types still work and remain explained on pure faults.
        dynamic expando = new ExpandoObject();
        expando.Name = "ok";
        var expTable = new DecisionTable
        {
            Inputs = ["row.Name"],
            Rows = [new("R1", ["_.Length == 2"], [])],
        };
        var expEngine = new RuleEngine([new Workflow { WorkflowName = "E", DecisionTable = expTable }]);
        var expExplained = expEngine.ExplainTable("E", ("row", (object)expando));
        Assert.Equal(MatchStatus.Matched, expExplained[0].Status);

        var schema = new RowSchema(("Name", typeof(string)));
        var nullRow = schema.Input("row", new Dictionary<string, object> { ["Name"] = null });
        var rowExplained = expEngine.ExplainTable("E", nullRow);
        Assert.Equal(MatchStatus.Faulted, rowExplained[0].Status);
        Assert.NotNull(rowExplained[0].Cells[0].Error?.Failure);
    }

    public sealed class ExpandoListUserProbe
    {
        public int ValueCalls { get; private set; }
        public string Name { get; set; }
        public int BadValue
        {
            get
            {
                ValueCalls++;
                throw new InvalidOperationException("User probe getter side effect");
            }
        }
    }

    [Fact]
    public void ExpandoAdapter_ConvertList_does_not_mark_user_class_as_generated_pure_type()
    {
        // Trigger ExpandoAdapter.ConvertList -> AdaptExpandoToType -> new DynamicObjectBinder(typeof(ExpandoListUserProbe)).
        dynamic nested = new ExpandoObject();
        nested.Name = "second";
        dynamic root = new ExpandoObject();
        root.Items = new object[] { new ExpandoListUserProbe { Name = "first" }, (object)nested };

        var table = new DecisionTable
        {
            Inputs = ["probe"],
            Rows = [new("R1", ["_.BadValue > 0"], []), new("R2", [""], [])],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);

        Assert.Equal(2, engine.EvaluateExpression<int>("root.Items.Count", ("root", (object)root)));

        var probe = new ExpandoListUserProbe { Name = "probe" };
        var explained = engine.ExplainTable("T", ("probe", probe));

        Assert.Equal(1, probe.ValueCalls);
        Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained.Select(r => r.Status));
        Assert.IsType<InvalidOperationException>(explained[0].Cells[0].Error?.InnerException);
        Assert.NotNull(explained[0].Cells[0].Error?.Failure);
    }
}
