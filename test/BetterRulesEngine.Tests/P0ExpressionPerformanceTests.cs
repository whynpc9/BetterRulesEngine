using System.Globalization;

namespace BetterRulesEngine.Tests;

/// <summary>Regression and correctness tests for P0 expression, compiler, collector, and template optimizations.</summary>
public class P0ExpressionPerformanceTests
{
    public sealed class CollectionHost
    {
        public IReadOnlyList<int> ReadOnlyInts { get; set; }
        public IEnumerable<int> EnumInts { get; set; }
        public IList<int> ListInterfaceInts { get; set; }
        public IReadOnlyList<FrameLinqTests.Amount> ReadOnlyAmounts { get; set; }
        public IEnumerable<FrameLinqTests.Amount> EnumAmounts { get; set; }
        public IReadOnlyList<object> ReadOnlyObjects { get; set; }
        public OrderLine[] ArrayLines { get; set; }
        public List<OrderLine> ListLines { get; set; }
        public IReadOnlyList<OrderLine> ReadOnlyLines { get; set; }
        public HashSet<OrderLine> SetLines { get; set; }
        public Dictionary<string, OrderLine> DictLines { get; set; }
        public int[,] Grid { get; set; }
        public FrameLinqTests.Doubled DoubledInts { get; set; }
    }

    public sealed class CallCounter
    {
        public int Count { get; private set; }
        public string Boom()
        {
            Count++;
            throw new InvalidOperationException("template boom");
        }

        public string Cancel()
        {
            Count++;
            throw new OperationCanceledException("template cancelled");
        }
    }

    public static class PromotionHelper
    {
        public static string Pick(decimal d) => "decimal:" + d.ToString(CultureInfo.InvariantCulture);
        public static string Pick(string s) => "string:" + s;
    }

    // --- P0-4: ExpressionScope.GetRuntimeScope MRU & Type[] cache ---

    [Fact]
    public void Untyped_object_slots_handle_repeated_alternating_and_null_runtime_types()
    {
        // Order has fixed static type so every call shares one WorkflowPlan & ExpressionScope, while
        // GlobalParam `g` has static type `object` (HasUntypedSlots == true), exercising GetRuntimeScope MRU & dict.
        var workflow = new Workflow
        {
            WorkflowName = "Untyped",
            GlobalParams = [new ScopedParam("g", "order.Untyped")],
            Rules =
            [
                new Rule("Big", "true") { Output = "g > 10" },
                new Rule("Text", "true") { Output = "g.Length >= 3" },
                new Rule("IsNull", "true") { Output = "g == null" },
            ],
        };
        var engine = new RuleEngine([workflow]);

        // Repeated same runtime type (hits MRU cache)
        for (var i = 0; i < 5; i++)
        {
            var r = engine.Evaluate("Untyped", ("order", new Order { Untyped = 20 + i }));
            Assert.Equal(true, r["Big"].Output);
            Assert.Equal(false, r["IsNull"].Output);
        }

        // Switch runtime type to string
        var strResult = engine.Evaluate("Untyped", ("order", new Order { Untyped = "hello" }));
        Assert.Equal(true, strResult["Text"].Output);
        Assert.Equal(false, strResult["IsNull"].Output);

        // Switch back to int (hits _runtimeScopes dictionary and updates MRU)
        var intAgain = engine.Evaluate("Untyped", ("order", new Order { Untyped = 5 }));
        Assert.Equal(false, intAgain["Big"].Output);

        // Null runtime value (unchanged from static typeof(object))
        var nullResult = engine.Evaluate("Untyped", ("order", new Order { Untyped = null }));
        Assert.Equal(true, nullResult["IsNull"].Output);
    }

    [Fact]
    public void Untyped_global_param_evaluates_consistently_across_threads()
    {
        var workflow = new Workflow
        {
            WorkflowName = "W",
            GlobalParams = [new ScopedParam("g", "object(order)")],
            Rules = Enumerable.Range(1, 10).Select(i => new Rule($"R{i}", "true") { Output = $"g.Total > {i * 10}m" }).ToList(),
        };
        var engine = new RuleEngine([workflow]);
        var order = new Order { Total = 55m };

        var counts = Enumerable.Range(0, 200).AsParallel()
            .Select(_ => engine.Evaluate("W", ("order", order)).ThrowIfErrors().Count(r => (bool)r.Output))
            .ToList();
        Assert.All(counts, c => Assert.Equal(5, c));
    }

    // --- P0-6: ReferenceCollector memoization & GetItemType ---

    [Fact]
    public void ReferenceCollector_handles_deep_branching_param_dag_without_exponential_blowup()
    {
        // A 24-level DAG where each param references the previous param twice would take 2^24 walks without memoization.
        var localParams = new List<ScopedParam>
        {
            new("p0", "order.Deposit ?? order.Total"),
        };
        for (var i = 1; i <= 24; i++)
        {
            localParams.Add(new ScopedParam($"p{i}", $"order.OnHold ? p{i - 1} : p{i - 1}"));
        }

        var workflow = new Workflow
        {
            WorkflowName = "Dag",
            Rules = [new Rule("R", "p24 > 0m") { LocalParams = localParams }],
        };
        var engine = new RuleEngine([workflow]);
        var refs = Assert.Single(engine.GetRuleReferences("Dag", RuleInput.OfType("order", typeof(Order))));

        Assert.Empty(refs.Errors);
        Assert.Contains("order", refs.Inputs);
        Assert.Contains("order.Deposit", refs.Members);
        Assert.Contains("order.Total", refs.Members);
        Assert.Contains("order.OnHold", refs.Members);
    }

    [Fact]
    public void ReferenceCollector_tracks_members_across_arrays_collections_dictionaries_and_multidim_arrays()
    {
        var workflow = new Workflow
        {
            WorkflowName = "Colls",
            Rules =
            [
                new Rule("Arr", "h.ArrayLines.Any(l => l.Sku == \"A\")"),
                new Rule("List", "h.ListLines.Any(l => l.LineId == \"1\")"),
                new Rule("ReadOnly", "h.ReadOnlyLines.Any(l => l.IsGift)"),
                new Rule("Set", "h.SetLines.Any(l => l.Position > 0)"),
                new Rule("Dict", "h.DictLines.Any(kv => kv.Value.Sku == \"B\")"),
                new Rule("Grid", "h.Grid.Length > 0"),
                new Rule("Doubled", "h.DoubledInts.Any(x => x > 0)"),
            ],
        };
        var engine = new RuleEngine([workflow]);
        var allRefs = engine.GetRuleReferences("Colls", RuleInput.OfType("h", typeof(CollectionHost)));
        var inputs = allRefs.SelectMany(r => r.Inputs).ToHashSet();
        var members = allRefs.SelectMany(r => r.Members).ToHashSet();

        Assert.All(allRefs, r => Assert.Empty(r.Errors));
        Assert.Contains("h", inputs);
        Assert.Contains("h.ArrayLines.Sku", members);
        Assert.Contains("h.ListLines.LineId", members);
        Assert.Contains("h.ReadOnlyLines.IsGift", members);
        Assert.Contains("h.SetLines.Position", members);
        Assert.Contains("h.DictLines.Value.Sku", members);
        Assert.Contains("h.Grid.Length", members);
        Assert.Contains("h.DoubledInts", members);
    }

    // --- P0-8: FastCompiler runtime T[] in IReadOnlyList/IEnumerable & FrameLinq.Sum fallback ---

    [Theory]
    [InlineData("array")]
    [InlineData("emptyArray")]
    [InlineData("list")]
    [InlineData("hashSet")]
    [InlineData("iterator")]
    [InlineData("doubled")]
    public void Runtime_array_and_enumerable_behind_interfaces_match_linq_for_all_loop_ops(string kind)
    {
        IEnumerable<int> seq = kind switch
        {
            "array" => new[] { 1, 2, 4, 8 },
            "emptyArray" => Array.Empty<int>(),
            "list" => new List<int> { 1, 2, 4, 8 },
            "hashSet" => new HashSet<int> { 1, 2, 4, 8 },
            "iterator" => Enumerable.Range(1, 4).Select(x => x * 2),
            _ => new FrameLinqTests.Doubled { 1, 2, 4 },
        };

        var host = new CollectionHost
        {
            EnumInts = seq,
            ReadOnlyInts = seq as IReadOnlyList<int>,
            ListInterfaceInts = seq as IList<int>,
        };

        var rules = new RuleSet(
        [
            new Rule("Any", "h.EnumInts.Any(x => x > 5)"),
            new Rule("All", "h.EnumInts.All(x => x > 0)"),
            new Rule("Count", "h.EnumInts.Count(x => x >= 2) == expectedCount"),
            new Rule("Sum", "h.EnumInts.Sum(x => x) == expectedSum"),
            new Rule("NestedSum", "h.EnumInts.Any(x => h.EnumInts.Sum(y => x + y) > 20)"),
        ]);

        var expectedCount = seq.Count(x => x >= 2);
        var expectedSum = seq.Sum(x => x);
        var results = rules.Evaluate(("h", host), ("expectedCount", expectedCount), ("expectedSum", expectedSum)).ThrowIfErrors();

        Assert.Equal(seq.Any(x => x > 5), results["Any"].IsSuccess);
        Assert.Equal(seq.All(x => x > 0), results["All"].IsSuccess);
        Assert.True(results["Count"].IsSuccess);
        Assert.True(results["Sum"].IsSuccess);
        Assert.Equal(seq.Any(x => seq.Sum(y => x + y) > 20), results["NestedSum"].IsSuccess);

        if (host.ReadOnlyInts != null)
        {
            var engine = new RuleEngine();
            Assert.Equal(expectedSum, engine.EvaluateExpression<int>("h.ReadOnlyInts.Sum(x => x)", ("h", host)));
            Assert.Equal(seq.Any(x => x > 5), engine.EvaluateExpression<bool>("h.ReadOnlyInts.Any(x => x > 5)", ("h", host)));
        }

        if (host.ListInterfaceInts != null)
        {
            var engine = new RuleEngine();
            Assert.Equal(expectedSum, engine.EvaluateExpression<int>("h.ListInterfaceInts.Sum(x => x)", ("h", host)));
        }
    }

    [Fact]
    public void Covariant_array_in_IReadOnlyList_of_object_does_not_throw_ArrayTypeMismatchException()
    {
        var host = new CollectionHost { ReadOnlyObjects = new string[] { "a", null, "bb" } };
        var rules = new RuleSet(
        [
            new Rule("AnyNull", "h.ReadOnlyObjects.Any(x => x == null)"),
            new Rule("CountNonNull", "h.ReadOnlyObjects.Count(x => x != null) == 2"),
            new Rule("SumLen", "h.ReadOnlyObjects.Sum(x => x == null ? 0 : x.ToString().Length) == 3"),
        ]);

        Assert.True(rules.Evaluate(("h", host)).ThrowIfErrors().AllPassed);
    }

    [Theory]
    [InlineData("array")]
    [InlineData("iterator")]
    [InlineData("emptyArray")]
    [InlineData("emptyIterator")]
    public void FrameLinq_Sum_fallback_and_runtime_array_cover_all_ten_numeric_types_with_and_without_outer(string kind)
    {
        FrameLinqTests.Amount[] sample =
        [
            new() { Int = 2, Long = 1L << 35, Float = 0.25f, Double = 1.5, Decimal = 1.10m, NullableInt = 3, NullableLong = 5, NullableFloat = 0.5f, NullableDouble = 0.25, NullableDecimal = 2.00m },
            new() { Int = -5, Long = 4, Float = 1e18f, Double = 2.5, Decimal = 2.255m },
            new() { Int = 7, Long = 6, Float = 0.75f, Double = -1.0, Decimal = -0.10m, NullableInt = 4, NullableLong = 7, NullableFloat = 1.5f, NullableDouble = 0.75, NullableDecimal = 1.5m },
        ];

        IEnumerable<FrameLinqTests.Amount> source = kind switch
        {
            "array" => sample,
            "iterator" => sample.Select(x => x),
            "emptyArray" => Array.Empty<FrameLinqTests.Amount>(),
            _ => Enumerable.Empty<FrameLinqTests.Amount>(),
        };

        var host = new CollectionHost { EnumAmounts = source, ReadOnlyAmounts = source as IReadOnlyList<FrameLinqTests.Amount> };
        var engine = new RuleEngine();
        var outerList = new[] { 1 };

        void Check<T>(Func<FrameLinqTests.Amount, T> sel, Func<IEnumerable<T>, T> sum, string prop)
        {
            var expected = sum(source.Select(sel));
            Assert.Equal(expected, engine.EvaluateExpression<T>($"h.EnumAmounts.Sum(x => x.{prop})", ("h", host)));
            // Also exercise Sum*Outer via nested loop capturing outer variable `k`
            var expectedOuter = outerList.Select(k => sum(source.Select(sel))).First();
            Assert.Equal(expectedOuter, engine.EvaluateExpression<T>($"outer.Sum(k => k == 1 ? h.EnumAmounts.Sum(x => x.{prop}) : h.EnumAmounts.Sum(x => x.{prop}))",
                ("outer", outerList), ("h", host)));
        }

        Check(x => x.Int, s => s.Sum(), "Int");
        Check(x => x.Long, s => s.Sum(), "Long");
        Check(x => x.Float, s => s.Sum(), "Float");
        Check(x => x.Double, s => s.Sum(), "Double");
        Check(x => x.Decimal, s => s.Sum(), "Decimal");
        Check(x => x.NullableInt, s => s.Sum(), "NullableInt");
        Check(x => x.NullableLong, s => s.Sum(), "NullableLong");
        Check(x => x.NullableFloat, s => s.Sum(), "NullableFloat");
        Check(x => x.NullableDouble, s => s.Sum(), "NullableDouble");
        Check(x => x.NullableDecimal, s => s.Sum(), "NullableDecimal");

        // Exercise Sum*Outer where inner lambda directly references outer variable `k`
        Assert.Equal(source.Sum(x => x.Int + 1),
            engine.EvaluateExpression<int>("outer.Sum(k => h.EnumAmounts.Sum(x => x.Int + k))", ("outer", outerList), ("h", host)));
        Assert.Equal(source.Sum(x => x.Decimal + 1m),
            engine.EvaluateExpression<decimal>("outer.Sum(k => h.EnumAmounts.Sum(x => x.Decimal + k))", ("outer", outerList), ("h", host)));
        Assert.Equal(source.Sum(x => x.NullableDecimal + 1m),
            engine.EvaluateExpression<decimal?>("outer.Sum(k => h.EnumAmounts.Sum(x => x.NullableDecimal + k))",
                ("outer", outerList), ("h", host)));
    }

    // --- P0-9: FastCompiler ShapeCache for loop-free rules & tables ---

    [Fact]
    public void Shape_shared_loop_free_rules_and_tables_isolate_constants_and_short_circuit()
    {
        var table = new DecisionTable
        {
            Inputs = ["order.Number", "order.Total", "order.Quantity"],
            Outputs = ["Tier"],
            Rows = Enumerable.Range(1, 200).Select(i => new DecisionRow(
                $"R{i}",
                [$"\"N{i}\"", $">= {i * 10}m", $">= {i}"],
                [$"\"T{i}\""])).ToList(),
        };

        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);
        Assert.Empty(engine.Validate("T", RuleInput.OfType("order", typeof(Order))));

        var hit1 = engine.EvaluateTable("T", ("order", new Order { Number = "N1", Total = 10m, Quantity = 1 }));
        Assert.Single(hit1);
        Assert.Equal("T1", hit1[0].Get<string>("Tier"));

        var hit150 = engine.EvaluateTable("T", ("order", new Order { Number = "N150", Total = 1500m, Quantity = 150 }));
        Assert.Single(hit150);
        Assert.Equal("T150", hit150[0].Get<string>("Tier"));

        var miss = engine.EvaluateTable("T", ("order", new Order { Number = "N150", Total = 1499m, Quantity = 150 }));
        Assert.Empty(miss);

        // Short-circuiting with null reference must not fault when first check is false
        var guarded = new RuleSet(
        [
            new Rule("G1", "order.Number != null && order.Number.Length > 2 && order.Total > 10m"),
            new Rule("G2", "order.Number != null && order.Number.Length > 5 && order.Total > 20m"),
        ]);
        var nullRes = guarded.Evaluate(("order", new Order { Number = null, Total = 50m })).ThrowIfErrors();
        Assert.All(nullRes, r => Assert.False(r.IsSuccess));
    }

    // --- P0-10: Template.Format ---

    [Fact]
    public void Template_formatting_covers_single_multi_null_raw_format_and_composite_fallback()
    {
        var rules = new RuleSet(
        [
            new Rule("Literal", "true") { Message = "plain text" },
            new Rule("SingleStr", "true") { Message = "{order.Number}" },
            new Rule("SingleNull", "true") { Message = "{order.Deposit}" },
            new Rule("SingleFormatted", "true") { Message = "{order.Total:F2}" },
            new Rule("TwoParts", "true") { Message = "Total: {order.Total:F2}" },
            new Rule("ThreeParts", "true") { Message = "{order.Total:F2} qty {order.Quantity}" },
            new Rule("FourParts", "true") { Message = "{order.Number} = {order.Total:F1}!" },
            new Rule("FivePlusParts", "true") { Message = "Order {order.Number}: {order.Total:F2} x {order.Quantity} ({order.OnHold:F2}, {order.Number:F2})" },
            new Rule("NullableFormatted", "true") { Message = "{order.Deposit:F2}|{order.ShippedAt:yyyy}" },
            new Rule("BadComposite", "true") { Message = "{order.Total:{0}}" },
        ]);

        var order = new Order { Number = "N42", Total = 123.45m, Quantity = 7, OnHold = true, Deposit = null, ShippedAt = new DateTime(2026, 3, 15) };
        var prevCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var res = rules.Evaluate(("order", order));
            Assert.Equal("plain text", res["Literal"].Message);
            Assert.Equal("N42", res["SingleStr"].Message);
            Assert.Equal("", res["SingleNull"].Message);
            Assert.Equal("123.45", res["SingleFormatted"].Message);
            Assert.Equal("Total: 123.45", res["TwoParts"].Message);
            Assert.Equal("123.45 qty 7", res["ThreeParts"].Message);
            Assert.Equal("N42 = 123.5!", res["FourParts"].Message);
            Assert.Equal("Order N42: 123.45 x 7 (True, N42)", res["FivePlusParts"].Message);
            Assert.Equal("|2026", res["NullableFormatted"].Message);
            Assert.Equal(RuleStatus.Passed, res["BadComposite"].Status);
            var badEx = Assert.IsType<RuleException>(res["BadComposite"].OutputException);
            Assert.IsType<FormatException>(badEx.InnerException);

            // Non-null nullable value
            order.Deposit = 50.5m;
            var res2 = rules.Evaluate(("order", order));
            Assert.Equal("50.50|2026", res2["NullableFormatted"].Message);

            // Direct Format() throws raw FormatException for invalid format specifiers (both raw and composite),
            // while FormatException thrown by the expression itself still wraps in RuleException.
            // Use a single unknown specifier ("Z"): on .NET Framework 4.8, precision > 99 (e.g. "Z999") falls back to a custom format string instead of throwing.
            var engine = new RuleEngine();
            Assert.Throws<FormatException>(() => engine.Format("{x:Z}", ("x", 42)));
            Assert.Throws<FormatException>(() => engine.Format("{x:Z}", RuleInput.Of<int?>("x", 42)));
            Assert.Throws<FormatException>(() => engine.Format("{order.Untyped:Z}", ("order", order)));
            Assert.Throws<FormatException>(() => engine.Format("{x:Z}", RuleInput.Of<object>("x", 42)));
            Assert.Throws<FormatException>(() => engine.Format("{order.Total:{0}}", ("order", order)));
            var exprFmtErr = Assert.Throws<RuleException>(() => engine.Format("{Convert.ToInt32(\"bad\"):F2}", ("x", 1)));
            Assert.IsType<FormatException>(exprFmtErr.InnerException);
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Template_placeholder_error_runs_exact_call_count_and_preserves_attribution(bool explain)
    {
        var rules = new RuleSet(
        [
            new Rule("Multi", "true") { Message = "ok={order.Quantity}, bad={calls.Boom()}" },
        ], new RuleEngineOptions { ExplainErrors = explain });

        var calls = new CallCounter();
        var result = rules.Evaluate(("order", new Order { Quantity = 3 }), ("calls", calls))["Multi"];

        Assert.Equal(RuleStatus.Passed, result.Status);
        var ex = Assert.IsType<RuleException>(result.OutputException);
        Assert.Equal("calls.Boom()", ex.Expression);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal(explain ? 2 : 1, calls.Count);
        Assert.Equal(explain, ex.Failure != null);
    }

    [Fact]
    public void Template_propagates_OperationCanceledException_unwrapped()
    {
        var engine = new RuleEngine();
        var calls = new CallCounter();
        Assert.Throws<OperationCanceledException>(() => engine.Format("x={calls.Cancel()}", ("calls", calls)));
        Assert.Equal(1, calls.Count);
    }

    // --- Hygiene-1: CachingPromoter exact flag in key ---

    [Fact]
    public void CachingPromoter_overload_resolution_and_implicit_conversions_remain_consistent()
    {
        var engine = new RuleEngine(new RuleEngineOptions().AddTypes(typeof(PromotionHelper)));
        var input = ("x", 7);

        // Exercises exact and non-exact promotion for int -> decimal within the same CachingPromoter instance
        Assert.Equal("decimal:7", engine.EvaluateExpression<string>("PromotionHelper.Pick(x)", input));
        Assert.True(engine.EvaluateExpression<bool>("x + 1.5m == 8.5m", input));
        Assert.Equal("string:hi", engine.EvaluateExpression<string>("PromotionHelper.Pick(\"hi\")", input));
    }
}
