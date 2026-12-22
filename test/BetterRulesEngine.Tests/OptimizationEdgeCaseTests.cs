using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

/// <summary>Edge cases for fast IL compilation, shape sharing, action dispatch, decision hits, and utilities.</summary>
public class OptimizationEdgeCaseTests
{
    public struct Counter
    {
        public int Value;
        public bool Increment() { Value++; return true; }
    }

    public sealed class StructHolder
    {
        public List<int>.Enumerator E;
        public Counter[] Counters;
        public readonly Counter ReadonlyCounter;
        public StructHolder(List<int> list)
        {
            E = list.GetEnumerator();
            Counters = [new Counter()];
            ReadonlyCounter = new Counter();
        }
    }

    public sealed class Kid
    {
        public int Age { get; set; }
        public List<int> Tags { get; set; }
    }

    public sealed class NumericModel
    {
        public byte B { get; set; }
        public short S { get; set; }
        public ushort Us { get; set; }
        public uint Ui { get; set; }
        public ulong Ul { get; set; }
        public float F { get; set; }
        public double D { get; set; }
        public float? Nf { get; set; }
        public double? Ndb { get; set; }
        public long? Nl { get; set; }
        public bool? Nb { get; set; }
        public int? Ni { get; set; }
        public decimal? Nd { get; set; }
        public object Obj { get; set; }
        public string Text { get; set; }
        public int[] Numbers { get; set; }
        public List<int> List { get; set; }
        public IEnumerable<int> Seq { get; set; }
        public List<Kid> Kids { get; set; }
    }

    [Fact]
    public void Unsigned_comparisons_and_arithmetic_match_clr_semantics()
    {
        var engine = new RuleEngine();
        var model = new NumericModel { B = 250, Us = 60000, Ui = uint.MaxValue, Ul = ulong.MaxValue };
        RuleInput input = ("m", model);

        // High-bit unsigned values would look negative if signed IL opcodes were emitted.
        Assert.True(engine.EvaluateExpression<bool>("m.Ui > 1 && m.Ul > 1 && m.B > 127 && m.Us > 32767", input));
        Assert.False(engine.EvaluateExpression<bool>("m.Ui < 1 || m.Ul < 1 || m.B < 127 || m.Us < 32767", input));
        Assert.True(engine.EvaluateExpression<bool>("m.Ui >= 1 && m.Ul >= 1", input));
        Assert.False(engine.EvaluateExpression<bool>("m.Ui <= 1 || m.Ul <= 1", input));
        Assert.Equal(uint.MaxValue / 2u, engine.EvaluateExpression<uint>("m.Ui / 2", input));
        Assert.Equal(uint.MaxValue % 10u, engine.EvaluateExpression<uint>("m.Ui % 10", input));
    }

    [Fact]
    public void Floating_point_nan_comparisons_are_ieee_754_compliant()
    {
        var engine = new RuleEngine();
        var nan = new NumericModel { F = float.NaN, D = double.NaN };
        RuleInput input = ("m", nan);

        // Both standalone expressions and branch-optimized && / || / ! forms.
        Assert.False(engine.EvaluateExpression<bool>("m.D < 1.0", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D <= 1.0", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D > 1.0", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D >= 1.0", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D == m.D", input));
        Assert.True(engine.EvaluateExpression<bool>("m.D != m.D", input));

        Assert.False(engine.EvaluateExpression<bool>("m.D < 1.0 && m.F < 1.0", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D <= 1.0 && m.F <= 1.0", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D > 1.0 && m.F > 1.0", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D >= 1.0 && m.F >= 1.0", input));
        Assert.True(engine.EvaluateExpression<bool>("!(m.D < 1.0) && !(m.D <= 1.0) && !(m.D > 1.0) && !(m.D >= 1.0)", input));
        Assert.False(engine.EvaluateExpression<bool>("m.D < 1.0 || m.D <= 1.0 || m.D > 1.0 || m.D >= 1.0 || m.D == 1.0", input));
        Assert.True(engine.EvaluateExpression<bool>("m.D != 1.0 || m.F != 1.0", input));
    }

    [Fact]
    public void Nullable_comparisons_and_coalesce_match_clr_semantics()
    {
        var engine = new RuleEngine();
        var nulls = new NumericModel { Ni = null, Nd = null, Text = null };
        var values = new NumericModel { Ni = 10, Nd = 20.5m, Text = "hi" };

        Assert.True(engine.EvaluateExpression<bool>("m.Ni == null && m.Nd == null", ("m", nulls)));
        Assert.False(engine.EvaluateExpression<bool>("m.Ni != null || m.Nd != null", ("m", nulls)));
        Assert.False(engine.EvaluateExpression<bool>("m.Ni > 5 || m.Ni < 5 || m.Ni >= 5 || m.Ni <= 5 || m.Ni == 5", ("m", nulls)));
        Assert.True(engine.EvaluateExpression<bool>("m.Ni != 5 && m.Nd != 20.5m", ("m", nulls)));
        Assert.Equal(42, engine.EvaluateExpression<int>("m.Ni ?? 42", ("m", nulls)));
        Assert.Equal("fallback", engine.EvaluateExpression<string>("m.Text ?? \"fallback\"", ("m", nulls)));

        Assert.True(engine.EvaluateExpression<bool>("m.Ni != null && m.Ni == 10 && m.Ni >= 10 && m.Ni <= 10 && m.Nd > 20m", ("m", values)));
        Assert.Equal(10, engine.EvaluateExpression<int>("m.Ni ?? 42", ("m", values)));
        Assert.Equal("hi", engine.EvaluateExpression<string>("m.Text ?? \"fallback\"", ("m", values)));
    }

    [Fact]
    public void Shape_sharing_keeps_constants_isolated_across_rules_and_fallbacks()
    {
        // Multiple rules with identical AST shapes but different constants, including LazyFallback on List subclass.
        var rules = new RuleSet(
        [
            new Rule("R1", "m.List.Any(x => x == 2)"),
            new Rule("R2", "m.List.Any(x => x == 4)"),
            new Rule("R3", "m.List.Any(x => x == 6)"),
            new Rule("N1", "m.List.Any(x => m.List.Any(y => x + y == 6 && x == 2))"),
            new Rule("N2", "m.List.Any(x => m.List.Any(y => x + y == 6 && x == 4))"),
            new Rule("N3", "m.List.Any(x => m.List.Any(y => x + y == 10 && x == 2))"),
        ]);

        // Plain List<int> (inlined fast path)
        var plain = new NumericModel { List = [1, 2, 4] };
        var rPlain = rules.Evaluate(("m", plain)).ThrowIfErrors();
        Assert.Equal([true, true, false, true, true, false], rPlain.Select(r => r.IsSuccess));

        // Derived List<int> (Doubled: yields 2, 4, 8 -> triggers LazyFallback on each rule!)
        var doubled = new NumericModel { List = new FrameLinqTests.Doubled { 1, 2, 4 } };
        var rDoubled = rules.Evaluate(("m", doubled)).ThrowIfErrors();
        Assert.Equal([true, true, false, true, true, true], rDoubled.Select(r => r.IsSuccess));
    }

    [Fact]
    public void Sealed_array_loops_handle_any_all_count_and_null()
    {
        var rules = new RuleSet(
        [
            new Rule("Any", "m.Numbers.Any(x => x > 2)"),
            new Rule("All", "m.Numbers.All(x => x > 0)"),
            new Rule("Cnt", "m.Numbers.Count(x => x >= 2) == 2"),
            new Rule("Nested", "m.Numbers.Any(x => m.Numbers.Any(y => x + y == 5))"),
        ]);

        var m = new NumericModel { Numbers = [1, 2, 3] };
        Assert.True(rules.Evaluate(("m", m)).ThrowIfErrors().AllPassed);

        var mNull = new NumericModel { Numbers = null };
        Assert.All(rules.Evaluate(("m", mNull)), r => Assert.IsType<ArgumentNullException>(r.Exception.InnerException));
    }

    [Fact]
    public async Task Sync_and_async_actions_and_custom_OutputExpression_behave_correctly()
    {
        // Replacing built-in OutputExpression with a custom action must still invoke the custom action.
        var customCalls = 0;
        var options = new RuleEngineOptions()
            .AddAction("OutputExpression", ctx => { customCalls++; return "custom:" + ctx.Arguments.Get<string>("expression"); })
            .AddAsyncAction("Slow", async ctx => { await Task.Yield(); return ctx.Evaluate<int>("x * 10"); });

        var rules = new RuleSet(
        [
            new Rule("A", "x > 0") { Actions = new() { OnSuccess = new() { Name = "OutputExpression", Context = new() { ["expression"] = "x + 1" } } } },
            new Rule("B", "x > 0") { Actions = new() { OnSuccess = new() { Name = "Slow" } } },
            new Rule("C", "x > 0") { Actions = new() { OnSuccess = new() { Name = "OutputExpression", Context = new() { ["expression"] = "x + 2" } } } },
        ], options);

        var result = (await rules.ExecuteAsync(("x", 5))).ThrowIfErrors();
        Assert.Equal(2, customCalls);
        Assert.Equal("custom:x + 1", result["A"].Output);
        Assert.Equal(50, result["B"].Output);
        Assert.Equal("custom:x + 2", result["C"].Output);
    }

    [Fact]
    public async Task Builtin_OutputExpression_reports_missing_argument_and_runtime_errors()
    {
        var rules = new RuleSet(
        [
            new Rule("Missing", "true") { Actions = new() { OnSuccess = new() { Name = "OutputExpression", Context = new() } } },
            new Rule("Div0", "true") { Actions = new() { OnSuccess = new() { Name = "OutputExpression", Context = new() { ["expression"] = "1 / x" } } } },
        ]);

        var result = await rules.ExecuteAsync(("x", 0));
        Assert.IsType<ArgumentException>(result["Missing"].OutputException.InnerException);
        Assert.IsType<DivideByZeroException>(result["Div0"].OutputException.InnerException);
    }

    [Fact]
    public void DecisionHit_direct_lookup_and_Values_dictionary_stay_consistent()
    {
        var table = new DecisionTable
        {
            Inputs = ["x"],
            Outputs = ["A", "B", "C", "D", "E", "F", "G", "H", "I"], // > 8 outputs to exercise dictionary lookup path
            Rows = [new DecisionRow("R1", ["> 0"], ["10m", "", "\"hi\"", "1", "2", "3", "4", "5", "999999999999999m"])],
        };

        var hit = table.Evaluate(("x", 1))[0];
        // Direct lookup before .Values is materialized
        Assert.Equal(10, hit.Get<int>("a"));
        Assert.Equal(10.0, hit.Get<double>("A"));
        Assert.Equal(1m, hit.Get<decimal>("D"));
        Assert.Null(hit["b"]);
        Assert.Throws<KeyNotFoundException>(() => hit["Missing"]);
        Assert.Throws<InvalidCastException>(() => hit.Get<int>("I")); // decimal overflow

        // Now materialize .Values and verify identical results
        Assert.Equal(10m, hit.Values["a"]);
        Assert.Null(hit.Values["B"]);
        Assert.Equal("hi", hit["C"]);
        Assert.Throws<KeyNotFoundException>(() => hit["Missing"]);
    }

    [Theory]
    [InlineData("a", "a,b,c", true)]
    [InlineData("b", "a,b,c", true)]
    [InlineData("c", "a,b,c", true)]
    [InlineData("a", "a", true)]
    [InlineData("a", "ab,ba", false)]
    [InlineData("A", "a,b,c", false)]
    [InlineData("", "a,,b", false)]
    [InlineData(null, "a,b", false)]
    [InlineData("a", "", false)]
    [InlineData("a", null, false)]
    [InlineData("a", ",a,", true)]
    public void ExpressionUtils_CheckContains_edge_cases(string check, string list, bool expected) =>
        Assert.Equal(expected, ExpressionUtils.CheckContains(check, list));

    [Fact]
    public void Coalesce_with_large_right_operand_does_not_overflow_short_branch()
    {
        var engine = new RuleEngine();
        var m = new NumericModel { Text = null, Ni = null, List = [1, 2, 3], Numbers = [4, 5] };

        Assert.Equal("multi", engine.EvaluateExpression<string>("m.Text ?? (m.List.Any(x => x > 1) ? \"multi\" : \"single\")", ("m", m)));
        Assert.True(engine.EvaluateExpression<bool>("(m.Ni ?? (m.List.Count(x => x > 0) + m.Numbers.Count(x => x > 0))) > 1", ("m", m)));

        m.Text = "present";
        m.Ni = 10;
        Assert.Equal("present", engine.EvaluateExpression<string>("m.Text ?? (m.List.Any(x => x > 1) ? \"multi\" : \"single\")", ("m", m)));
        Assert.True(engine.EvaluateExpression<bool>("(m.Ni ?? (m.List.Count(x => x > 0) + m.Numbers.Count(x => x > 0))) > 1", ("m", m)));
    }

    [Fact]
    public void Deep_additive_chain_falls_back_cleanly_without_faulting()
    {
        var expr = string.Join(" + ", Enumerable.Repeat("1", 400)) + " == 400";
        var rules = new RuleSet([new Rule("DeepAdd", expr)]);
        Assert.True(rules.Evaluate().ThrowIfErrors().AllPassed);
    }

    private sealed class ThrowingObserver : IRuleObserver
    {
        public int ActionEvents { get; private set; }
        public void OnRuleEvaluated(RuleEvent e) { }
        public void OnActionExecuted(RuleEvent e)
        {
            ActionEvents++;
            throw new InvalidOperationException("observer boom");
        }
    }

    [Fact]
    public async Task Observer_exception_in_sync_action_propagates_and_fires_once()
    {
        var observer = new ThrowingObserver();
        var options = new RuleEngineOptions()
            .AddObserver(observer)
            .AddAction("Sync", _ => 42);
        var rules = new RuleSet([new Rule("R", "true") { Actions = new() { OnSuccess = new() { Name = "Sync" } } }], options);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await rules.ExecuteAsync());
        Assert.Equal("observer boom", ex.Message);
        Assert.Equal(1, observer.ActionEvents);
    }

    [Fact]
    public async Task Sync_cancellation_throws_OperationCanceledException_and_ExecuteRuleAsync_faults_ValueTask()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var options = new RuleEngineOptions().AddAction("Sync", _ => 1);
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "W",
            Rules = [new Rule("R", "true") { Actions = new() { OnSuccess = new() { Name = "Sync" } } }],
        }], options);

        // Missing workflow/rule on ExecuteRuleAsync returns a faulted ValueTask rather than throwing synchronously.
        var missingWorkflowTask = engine.ExecuteRuleAsync("Missing", "R");
        await Assert.ThrowsAsync<ArgumentException>(async () => await missingWorkflowTask);

        var missingRuleTask = engine.ExecuteRuleAsync("W", "Missing");
        await Assert.ThrowsAsync<ArgumentException>(async () => await missingRuleTask);

        // Action cancellation throws exact OperationCanceledException, not TaskCanceledException.
        using var actionCts = new CancellationTokenSource();
        var cancelDuringFirst = new RuleEngineOptions().AddAction("Cancel", ctx =>
        {
            actionCts.Cancel();
            return 1;
        });
        var twoRules = new RuleSet(
        [
            new Rule("R1", "true") { Actions = new() { OnSuccess = new() { Name = "Cancel" } } },
            new Rule("R2", "true") { Actions = new() { OnSuccess = new() { Name = "Cancel" } } },
        ], cancelDuringFirst);
        var cancelEx = await Assert.ThrowsAsync<OperationCanceledException>(async () => await twoRules.ExecuteAsync([], actionCts.Token));
        Assert.Equal(typeof(OperationCanceledException), cancelEx.GetType());
    }

    private sealed class CustomTreeLanguage(Func<ExpressionSource, Expression> build) : IExpressionLanguage
    {
        public Expression Parse(ExpressionSource source) => build(source);
    }

    [Fact]
    public void Custom_language_subint_unsigned_double_void_conditional_shift_and_block_capture_match_linq()
    {
        void Check(Expression<Func<NumericModel, bool>> template, Func<ParameterExpression, Expression> build, NumericModel model)
        {
            var expected = template.Compile()(model);
            var engine = new RuleEngine(
                [new Workflow { WorkflowName = "W", Rules = [new Rule("R", "x") { RuleExpressionType = "C" }] }],
                new RuleEngineOptions().AddLanguage("C", new CustomTreeLanguage(s => build(s.Parameters[0]))));
            var result = engine.Evaluate("W", ("m", model)).ThrowIfErrors();
            Assert.Equal(expected, result[0].IsSuccess);
        }

        var model = new NumericModel { S = short.MaxValue, B = 200, D = 1e19, Ui = 1, List = new FrameLinqTests.Doubled { 1, 2, 3 } };

        // Int16 wrap-around addition: unchecked((short)(short.MaxValue + short.MaxValue)) == -2 -> > 0 is false.
        Check(m => unchecked((short)(m.S + m.S)) > 0,
            p => Expression.GreaterThan(
                Expression.Add(Expression.Property(p, nameof(NumericModel.S)), Expression.Property(p, nameof(NumericModel.S))),
                Expression.Constant((short)0)),
            model);

        // Byte bitwise Not: unchecked((byte)~(byte)200) == 55.
        Check(m => unchecked((byte)~m.B) == 55,
            p => Expression.Equal(
                Expression.Not(Expression.Property(p, nameof(NumericModel.B))),
                Expression.Constant((byte)55)),
            model);

        // Unchecked double -> ulong for value > long.MaxValue.
        Check(m => (ulong)m.D > (ulong)long.MaxValue,
            p => Expression.GreaterThan(
                Expression.Convert(Expression.Property(p, nameof(NumericModel.D)), typeof(ulong)),
                Expression.Constant((ulong)long.MaxValue)),
            model);

        // Void Conditional with differently typed arms inside Block.
        Check(m => m.Ui == 1,
            p => Expression.Block(
                Expression.Condition(
                    Expression.Equal(Expression.Property(p, nameof(NumericModel.Ui)), Expression.Constant(1u)),
                    Expression.Constant(123),
                    Expression.Constant("abc"),
                    typeof(void)),
                Expression.Constant(true)),
            model);

        // Oversized shift count (masked to 31 bits: 1 << 33 == 2).
        Check(m => (1 << 33) == 2,
            _ => Expression.Equal(Expression.LeftShift(Expression.Constant(1), Expression.Constant(33)), Expression.Constant(2)),
            model);

        // Block variable (no assignment, so FastCompiler compiles it directly) captured inside inlined List.Any (hitting LazyFallback via Doubled subclass!).
        var modelWithZero = new NumericModel { List = new FrameLinqTests.Doubled { 0, 1, 2 } };
        Check(m => m.List.Any(x => x == 0),
            p =>
            {
                var bv = Expression.Variable(typeof(int), "bv");
                var item = Expression.Parameter(typeof(int), "x");
                var anyMethod = typeof(Enumerable).GetMethods()
                    .Single(mi => mi.Name == nameof(Enumerable.Any) && mi.GetParameters().Length == 2)
                    .MakeGenericMethod(typeof(int));
                var pred = Expression.Lambda<Func<int, bool>>(Expression.Equal(item, bv), item);
                return Expression.Block(
                    [bv],
                    Expression.Call(anyMethod, Expression.Property(p, nameof(NumericModel.List)), pred));
            },
            modelWithZero);
    }

    [Fact]
    public void Nested_lambda_using_only_outer_lambda_param_works_on_both_fast_and_linq_paths()
    {
        var model = new NumericModel
        {
            Kids = [new Kid { Age = 5, Tags = [1, 2] }, new Kid { Age = 3, Tags = [1, 4] }],
            Seq = new HashSet<int> { 1, 5, 10 },
            List = [1, 2, 3],
        };

        var defaultEngine = new RuleEngine();
        var customCompilerEngine = new RuleEngine(new RuleEngineOptions { ExpressionCompiler = l => l.Compile() });

        foreach (var engine in new[] { defaultEngine, customCompilerEngine })
        {
            Assert.True(engine.EvaluateExpression<bool>("m.Kids.Any(k => k.Tags.Any(t => t > k.Age))", ("m", model)));
            Assert.True(engine.EvaluateExpression<bool>("m.Kids.Where(k => k.Age > 0).Any(k => k.Tags.Any(t => t > k.Age))", ("m", model)));
            // IEnumerable slow path with outer variable
            Assert.True(engine.EvaluateExpression<bool>("m.List.Any(x => m.Seq.Any(y => y == x + 4))", ("m", model)));
        }
    }

    [Fact]
    public void Loops_with_non_empty_eval_stack_and_nullable_expressions_work()
    {
        var engine = new RuleEngine();
        var m = new NumericModel { Ui = 3, List = [1, 2, 3], Numbers = [4, 5], Nb = true, Ni = 10, Nd = 25m };

        Assert.True(engine.EvaluateExpression<bool>("m.Ui == m.List.Count(x => x > 0)", ("m", m)));
        Assert.True(engine.EvaluateExpression<bool>("m.List.Count(x => x > 0) + m.Numbers.Count(x => x > 0) == 5", ("m", m)));
        Assert.True(engine.EvaluateExpression<bool>("m.Nb == true && m.Nd > 20m && m.Ni + 1 > 5", ("m", m)));
    }

    private sealed class CountingAdapter : IInputAdapter
    {
        public int Calls { get; private set; }
        public bool TryAdapt(object value, out object adapted)
        {
            Calls++;
            adapted = null;
            return false;
        }
    }

    [Fact]
    public void AdHoc_shape_mismatch_does_not_adapt_inputs_twice()
    {
        var adapter = new CountingAdapter();
        var engine = new RuleEngine(new RuleEngineOptions().AddInputAdapter(adapter));

        Assert.True(engine.EvaluateExpression<bool>("a > 0", ("a", 1)));
        Assert.Equal(1, adapter.Calls);

        Assert.True(engine.EvaluateExpression<bool>("a.Length > 0", ("a", "hi")));
        Assert.Equal(2, adapter.Calls);

        Assert.True(engine.EvaluateExpression<bool>("a > 0", ("a", 2)));
        Assert.Equal(3, adapter.Calls);
    }

    [Fact]
    public void Param_error_attribution_reports_the_param_that_reads_null_value_type()
    {
        var rules = new RuleSet(
        [
            new Rule("R", "p2 > 0")
            {
                LocalParams = [new ScopedParam("p1", "1"), new ScopedParam("p2", "x + 1")],
            },
        ]);

        var result = rules.Evaluate(RuleInput.OfType("x", typeof(int)))[0];
        Assert.Equal(RuleStatus.Faulted, result.Status);
        var error = Assert.IsType<RuleException>(result.Exception);
        Assert.Contains("param `p2`", error.Message);
        Assert.Contains("`x` is null", error.Message);
    }

    [Fact]
    public void Coalesce_with_converting_or_boxing_right_operand_matches_linq()
    {
        var engine = new RuleEngine();
        var m = new NumericModel { Nd = null, Ndb = null, Nf = null, Nl = null, Ni = -2147483648, Obj = null, S = 7 };

#if !NETFRAMEWORK
        // .NET Framework's own LambdaCompiler throws ArgumentException ("Unhandled convert: System.Decimal") for decimal? ?? int.
        Assert.True(engine.EvaluateExpression<bool>("(m.Nd ?? 100) >= 100", ("m", m)));
        Assert.Equal(1m, engine.EvaluateExpression<decimal>("m.Nd ?? 1", ("m", m)));
#endif
        Assert.True(engine.EvaluateExpression<bool>("(m.Ndb ?? 1) > 0.5", ("m", m)));
        Assert.Equal(2f, engine.EvaluateExpression<float>("m.Nf ?? 2", ("m", m)));
        Assert.Equal(-2147483648L, engine.EvaluateExpression<long?>("m.Nl ?? m.Ni", ("m", m)));
        Assert.Equal(7, engine.EvaluateExpression<object>("m.Obj ?? 7", ("m", m)));
        Assert.Equal((short)7, engine.EvaluateExpression<object>("m.Obj ?? m.S", ("m", m)));
    }

    [Fact]
    public async Task ExecuteRuleAsync_cancelled_during_evaluation_returns_canceled_task()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new Rule("R", "true")] }]);

        var vt = engine.ExecuteRuleAsync("W", "R", [], cts.Token);
        var task = vt.AsTask();
        Assert.True(task.IsCanceled);
        var ex = await Assert.ThrowsAsync<OperationCanceledException>(async () => await task);
        Assert.Equal(typeof(OperationCanceledException), ex.GetType());
    }

    [Fact]
    public void Value_type_slot_used_only_inside_loop_is_not_unboxed_when_list_is_empty()
    {
        var rules = new RuleSet(
        [
            new Rule("R", "list.Any(i => i > x)"),
            new Rule("P", "hit") { LocalParams = [new ScopedParam("hit", "list.Any(i => i > x)")] },
        ]);
        var results = rules.Evaluate(("list", new List<int>()), RuleInput.OfType("x", typeof(int)));
        Assert.Equal(RuleStatus.Failed, results["R"].Status);
        Assert.Equal(RuleStatus.Failed, results["P"].Status);
    }

    [Fact]
    public void Null_argument_checks_for_DecisionHit_and_RowSchema_throw_ArgumentNullException()
    {
        var table = new DecisionTable { Inputs = ["x"], Outputs = ["A"], Rows = [new DecisionRow("R", ["> 0"], ["1"])] };
        var hit = table.Evaluate(("x", 1))[0];
        Assert.Throws<ArgumentNullException>(() => hit[null]);

        var schema = new RowSchema(("A", typeof(int)));
        Assert.Throws<ArgumentNullException>(() => schema.Input("row", (IEnumerable<KeyValuePair<string, object>>)null));
    }

    [Fact]
    public void Writable_struct_field_and_array_element_receivers_preserve_mutations()
    {
        var engine = new RuleEngine(new RuleEngineOptions().AddTypes(typeof(List<int>.Enumerator), typeof(Counter)));
        var holder = new StructHolder([1]);

        Assert.True(engine.EvaluateExpression<bool>("h.E.MoveNext() && h.E.Current == 1", ("h", holder)));
        Assert.True(engine.EvaluateExpression<bool>("h.Counters[0].Increment() && h.Counters[0].Value == 1", ("h", holder)));
        // Readonly struct field must operate on a defensive copy and not mutate the stored field.
        Assert.True(engine.EvaluateExpression<bool>("h.ReadonlyCounter.Increment() && h.ReadonlyCounter.Value == 0", ("h", holder)));
        // Mutable struct input used only inside an inlined predicate must share a local per predicate invocation.
        Assert.True(engine.EvaluateExpression<bool>("numbers.Any(n => e.MoveNext() && e.Current == n)",
            ("numbers", new[] { 1 }), ("e", new List<int> { 1 }.GetEnumerator())));

        // Mutable struct input used both outside and inside an inlined predicate must get a fresh copy per predicate invocation.
        Assert.True(engine.EvaluateExpression<bool>("e.MoveNext() && numbers.Any(n => e.MoveNext())",
            ("numbers", new[] { 1 }), ("e", new List<int> { 1 }.GetEnumerator())));

        // Mutable struct outer lambda variable must also get a fresh copy per inner predicate invocation.
        Assert.True(engine.EvaluateExpression<bool>("enums.Any(e => numbers.Any(n => e.MoveNext()) && e.MoveNext())",
            ("enums", new[] { new List<int> { 1 }.GetEnumerator() }), ("numbers", new[] { 1 })));

        // Mutable struct inputs and params must not leak mutations across separate scoped-param assignments.
        var rules = new RuleSet(
        [
            new Rule("R", "p1 && p2")
            {
                LocalParams = [new ScopedParam("p1", "e.MoveNext()"), new ScopedParam("p2", "e.MoveNext()")],
            },
        ], new RuleEngineOptions().AddTypes(typeof(List<int>.Enumerator)));
        Assert.True(rules.Evaluate(("e", new List<int> { 1 }.GetEnumerator())).ThrowIfErrors().AllPassed);
    }
}
