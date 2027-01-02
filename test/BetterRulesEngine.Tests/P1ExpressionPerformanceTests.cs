using System.Data;
using System.Dynamic;
using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

/// <summary>Correctness and regression tests for P1 expression optimizations (P1-2, P1-4, P1-5).</summary>
public class P1ExpressionPerformanceTests
{
    public sealed class LiftedModel
    {
        public int? Ni { get; set; }
        public int? Ni2 { get; set; }
        public long? Nl { get; set; }
        public short? Ns { get; set; }
        public byte? Nb { get; set; }
        public double? Ndbl { get; set; }
        public float? Nf { get; set; }
        public decimal? Ndec { get; set; }
        public decimal? Ndec2 { get; set; }
        public bool? Nbool { get; set; }
        public bool? Nbool2 { get; set; }
        public OrderStatus? NStatus { get; set; }
        public DateTime? NDate1 { get; set; }
        public DateTime? NDate2 { get; set; }
        public int Calls { get; private set; }

        public int? SideEffectValue(int? v)
        {
            Calls++;
            return v;
        }

        public int? ThrowInt()
        {
            Calls++;
            throw new InvalidOperationException("rhs evaluated");
        }

        public bool? ThrowBool()
        {
            Calls++;
            throw new InvalidOperationException("rhs bool evaluated");
        }
    }

    public sealed class SequenceModel
    {
        public int[] IntArray { get; set; }
        public List<int> IntList { get; set; }
        public IEnumerable<int> IntSeq { get; set; }
        public int?[] NullableIntArray { get; set; }
        public List<int?> NullableIntList { get; set; }
        public IEnumerable<int?> NullableIntSeq { get; set; }
        public double[] DoubleArray { get; set; }
        public List<double> DoubleList { get; set; }
        public IEnumerable<double> DoubleSeq { get; set; }
        public double?[] NullableDoubleArray { get; set; }
        public List<double?> NullableDoubleList { get; set; }
        public float[] FloatArray { get; set; }
        public List<float?> NullableFloatList { get; set; }
        public decimal[] DecimalArray { get; set; }
        public List<decimal?> NullableDecimalList { get; set; }
        public string[] StringArray { get; set; }
        public List<string> StringList { get; set; }
        public DateTime[] DateArray { get; set; }
        public List<DateTime?> NullableDateList { get; set; }
        public short[] ShortArray { get; set; }
        public OrderStatus[] StatusArray { get; set; }
        public List<OrderLine> Lines { get; set; }
        public OrderLine[] LineArray { get; set; }
        public IEnumerable<OrderLine> LineSeq { get; set; }
    }

    private sealed class TreeLanguage : IExpressionLanguage
    {
        private readonly Func<IReadOnlyList<ParameterExpression>, Expression> _build;
        public TreeLanguage(Func<IReadOnlyList<ParameterExpression>, Expression> build) => _build = build;
        public Expression Parse(ExpressionSource source) => _build(source.Parameters);
    }

    private static RuleEngine CreateEngine(bool otherCompiler) =>
        new(otherCompiler ? new RuleEngineOptions { ExpressionCompiler = e => e.Compile() } : new RuleEngineOptions());

    // --- P1-2: Lifted conversions, IsLiftedToNull binary ops, and lifted unary ops ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Lifted_arithmetic_bitwise_shift_and_unary_ops_match_clr_semantics(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);
        var present = new LiftedModel
        {
            Ni = 10, Ni2 = 3, Nl = 100L, Ns = 7, Nb = 5, Ndbl = 2.5, Nf = 1.5f,
            Ndec = 12.5m, Ndec2 = 2.5m, Nbool = true, Nbool2 = false, NStatus = OrderStatus.Paid,
            NDate1 = new DateTime(2026, 5, 10), NDate2 = new DateTime(2026, 5, 3),
        };
        var nulls = new LiftedModel();

        // Lifted binary arithmetic (including user-defined decimal and DateTime operators)
        Assert.Equal(13, engine.EvaluateExpression<int?>("m.Ni + m.Ni2", ("m", present)));
        Assert.Null(engine.EvaluateExpression<int?>("m.Ni + m.Ni2", ("m", nulls)));
        Assert.Null(engine.EvaluateExpression<int?>("m.Ni + 5", ("m", nulls)));
        Assert.Equal(15, engine.EvaluateExpression<int?>("m.Ni + 5", ("m", present)));
        Assert.Equal(7, engine.EvaluateExpression<int?>("m.Ni - m.Ni2", ("m", present)));
        Assert.Equal(30, engine.EvaluateExpression<int?>("m.Ni * m.Ni2", ("m", present)));
        Assert.Equal(3, engine.EvaluateExpression<int?>("m.Ni / m.Ni2", ("m", present)));
        Assert.Equal(1, engine.EvaluateExpression<int?>("m.Ni % m.Ni2", ("m", present)));

        Assert.Equal(15.0m, engine.EvaluateExpression<decimal?>("m.Ndec + m.Ndec2", ("m", present)));
        Assert.Equal(31.25m, engine.EvaluateExpression<decimal?>("m.Ndec * m.Ndec2", ("m", present)));
        Assert.Equal(5.0m, engine.EvaluateExpression<decimal?>("m.Ndec / m.Ndec2", ("m", present)));
        Assert.Null(engine.EvaluateExpression<decimal?>("m.Ndec + m.Ndec2", ("m", nulls)));

        Assert.Equal(TimeSpan.FromDays(7), engine.EvaluateExpression<TimeSpan?>("m.NDate1 - m.NDate2", ("m", present)));
        Assert.Null(engine.EvaluateExpression<TimeSpan?>("m.NDate1 - m.NDate2", ("m", nulls)));

        // Lifted bitwise & shifts (ExclusiveOr is tested via TreeLanguage since Dynamic LINQ has no ^ operator)
        Assert.Equal(10 & 3, engine.EvaluateExpression<int?>("m.Ni & m.Ni2", ("m", present)));
        Assert.Equal(10 | 3, engine.EvaluateExpression<int?>("m.Ni | m.Ni2", ("m", present)));
        Assert.Equal(10 << 3, engine.EvaluateExpression<int?>("m.Ni << m.Ni2", ("m", present)));
        Assert.Equal(10 >> 1, engine.EvaluateExpression<int?>("m.Ni >> 1", ("m", present)));
        Assert.Null(engine.EvaluateExpression<int?>("m.Ni << m.Ni2", ("m", nulls)));
        Assert.Null(engine.EvaluateExpression<int?>("m.Ni & m.Ni2", ("m", nulls)));

        // Lifted unary ops (-, !; UnaryPlus and OnesComplement are tested via TreeLanguage since Dynamic LINQ has no unary + or ~)
        Assert.Equal(-10, engine.EvaluateExpression<int?>("-m.Ni", ("m", present)));
        Assert.Null(engine.EvaluateExpression<int?>("-m.Ni", ("m", nulls)));
        Assert.Equal(-12.5m, engine.EvaluateExpression<decimal?>("-m.Ndec", ("m", present)));
        Assert.Null(engine.EvaluateExpression<decimal?>("-m.Ndec", ("m", nulls)));
        Assert.Equal(false, engine.EvaluateExpression<bool?>("!m.Nbool", ("m", present)));
        Assert.Equal(true, engine.EvaluateExpression<bool?>("!m.Nbool2", ("m", present)));
        Assert.Null(engine.EvaluateExpression<bool?>("!m.Nbool", ("m", nulls)));

        // Nullable<T1> -> Nullable<T2> conversions (primitive, enum, and user-defined decimal)
        Assert.Equal(10L, engine.EvaluateExpression<long?>("long?(m.Ni)", ("m", present)));
        Assert.Null(engine.EvaluateExpression<long?>("long?(m.Ni)", ("m", nulls)));
        Assert.Equal(10.0, engine.EvaluateExpression<double?>("double?(m.Ni)", ("m", present)));
        Assert.Null(engine.EvaluateExpression<double?>("double?(m.Ni)", ("m", nulls)));
        Assert.Equal(10m, engine.EvaluateExpression<decimal?>("decimal?(m.Ni)", ("m", present)));
        Assert.Null(engine.EvaluateExpression<decimal?>("decimal?(m.Ni)", ("m", nulls)));
        Assert.Equal(2.5m, engine.EvaluateExpression<decimal?>("decimal?(m.Ndbl)", ("m", present)));
        Assert.Null(engine.EvaluateExpression<decimal?>("decimal?(m.Ndbl)", ("m", nulls)));
        Assert.Equal(12, engine.EvaluateExpression<int?>("int?(m.Ndec)", ("m", present)));
        Assert.Null(engine.EvaluateExpression<int?>("int?(m.Ndec)", ("m", nulls)));
        Assert.Equal(2, engine.EvaluateExpression<int?>("int?(m.NStatus)", ("m", present)));
        Assert.Null(engine.EvaluateExpression<int?>("int?(m.NStatus)", ("m", nulls)));

        // Mixed nullable + non-nullable user-defined conversion: int? + decimal? via int? -> decimal?
        Assert.Equal(22.5m, engine.EvaluateExpression<decimal?>("m.Ni + m.Ndec", ("m", present)));
        Assert.Null(engine.EvaluateExpression<decimal?>("m.Ni + m.Ndec", ("m", nulls)));
    }

    [Fact]
    public void Lifted_binary_evaluates_both_operands_before_null_check()
    {
        var engine = new RuleEngine(new RuleEngineOptions { ExplainErrors = false });
        var model = new LiftedModel { Ni = null, Nbool = false };

        // Left is null, right throws -> MUST still throw (matching C# / Expression.Compile())
        var ex = Assert.Throws<RuleException>(() => engine.EvaluateExpression<int?>("m.Ni + m.ThrowInt()", ("m", model)));
        Assert.IsType<InvalidOperationException>(ex.InnerException);
        Assert.Equal(1, model.Calls);

        // Left is null, right has side effect -> right MUST run and result is null
        Assert.Null(engine.EvaluateExpression<int?>("m.Ni + m.SideEffectValue(5)", ("m", model)));
        Assert.Equal(2, model.Calls);

        // Nullable bool & evaluates both sides even when left is false
        var exBool = Assert.Throws<RuleException>(() => engine.EvaluateExpression<bool?>("m.Nbool & m.ThrowBool()", ("m", model)));
        Assert.IsType<InvalidOperationException>(exBool.InnerException);
        Assert.Equal(3, model.Calls);
    }

    [Fact]
    public void Lifted_nullable_bool_three_valued_logic_matches_clr()
    {
        bool?[] vals = [null, false, true];
        var andLang = new TreeLanguage(ps => Expression.And(ps[0], ps[1]));
        var orLang = new TreeLanguage(ps => Expression.Or(ps[0], ps[1]));
        var xorLang = new TreeLanguage(ps => Expression.ExclusiveOr(ps[0], ps[1]));

        var andEngine = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, andLang));
        var orEngine = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, orLang));
        var xorEngine = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, xorLang));

        foreach (var a in vals)
        {
            foreach (var b in vals)
            {
                Assert.Equal(a & b, andEngine.EvaluateExpression<bool?>("and", RuleInput.Of<bool?>("a", a), RuleInput.Of<bool?>("b", b)));
                Assert.Equal(a | b, orEngine.EvaluateExpression<bool?>("or", RuleInput.Of<bool?>("a", a), RuleInput.Of<bool?>("b", b)));
                Assert.Equal(a ^ b, xorEngine.EvaluateExpression<bool?>("xor", RuleInput.Of<bool?>("a", a), RuleInput.Of<bool?>("b", b)));
            }
        }

        // Lifted integer ExclusiveOr (int? ^ int?), UnaryPlus (+int?), OnesComplement (~int?), and bitwise Not(int?)
        Assert.Equal(10 ^ 3, xorEngine.EvaluateExpression<int?>("xor", RuleInput.Of<int?>("a", 10), RuleInput.Of<int?>("b", 3)));
        Assert.Null(xorEngine.EvaluateExpression<int?>("xor", RuleInput.Of<int?>("a", null), RuleInput.Of<int?>("b", 3)));

        var unaryPlusEngine = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.UnaryPlus(ps[0]))));
        var onesCompEngine = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.OnesComplement(ps[0]))));
        var bitNotEngine = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.Not(ps[0]))));

        Assert.Equal(10, unaryPlusEngine.EvaluateExpression<int?>("plus", RuleInput.Of<int?>("a", 10)));
        Assert.Null(unaryPlusEngine.EvaluateExpression<int?>("plus", RuleInput.Of<int?>("a", null)));
        Assert.Equal(12.5m, unaryPlusEngine.EvaluateExpression<decimal?>("plus", RuleInput.Of<decimal?>("a", 12.5m)));
        Assert.Null(unaryPlusEngine.EvaluateExpression<decimal?>("plus", RuleInput.Of<decimal?>("a", null)));
        Assert.Equal(~10, onesCompEngine.EvaluateExpression<int?>("comp", RuleInput.Of<int?>("a", 10)));
        Assert.Null(onesCompEngine.EvaluateExpression<int?>("comp", RuleInput.Of<int?>("a", null)));
        Assert.Equal(~10, bitNotEngine.EvaluateExpression<int?>("not", RuleInput.Of<int?>("a", 10)));
        Assert.Null(bitNotEngine.EvaluateExpression<int?>("not", RuleInput.Of<int?>("a", null)));
    }

    [Fact]
    public void Lifted_checked_arithmetic_unary_and_conversions_respect_overflow()
    {
        var addChecked = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.AddChecked(ps[0], ps[1]))));
        var subChecked = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.SubtractChecked(ps[0], ps[1]))));
        var mulChecked = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.MultiplyChecked(ps[0], ps[1]))));
        var negChecked = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.NegateChecked(ps[0]))));
        var convChecked = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.ConvertChecked(ps[0], typeof(short?)))));
        var convUnchecked = new RuleEngine(new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new TreeLanguage(ps => Expression.Convert(ps[0], typeof(short?)))));

        // Normal values & null propagation
        Assert.Equal(30, addChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", 10), RuleInput.Of<int?>("b", 20)));
        Assert.Null(addChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", null), RuleInput.Of<int?>("b", int.MaxValue)));
        Assert.Equal(-5, negChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", 5)));
        Assert.Null(negChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", null)));
        Assert.Equal((short?)100, convChecked.EvaluateExpression<short?>("x", RuleInput.Of<int?>("a", 100)));
        Assert.Null(convChecked.EvaluateExpression<short?>("x", RuleInput.Of<int?>("a", null)));

        // Overflows throw OverflowException when checked, wrap when unchecked
        Assert.IsType<OverflowException>(Assert.Throws<RuleException>(() =>
            addChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", int.MaxValue), RuleInput.Of<int?>("b", 1))).InnerException);
        Assert.IsType<OverflowException>(Assert.Throws<RuleException>(() =>
            subChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", int.MinValue), RuleInput.Of<int?>("b", 1))).InnerException);
        Assert.IsType<OverflowException>(Assert.Throws<RuleException>(() =>
            mulChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", int.MaxValue), RuleInput.Of<int?>("b", 2))).InnerException);
        Assert.IsType<OverflowException>(Assert.Throws<RuleException>(() =>
            negChecked.EvaluateExpression<int?>("x", RuleInput.Of<int?>("a", int.MinValue))).InnerException);
        Assert.IsType<OverflowException>(Assert.Throws<RuleException>(() =>
            convChecked.EvaluateExpression<short?>("x", RuleInput.Of<int?>("a", 100_000))).InnerException);
        Assert.Equal(unchecked((short)100_000), convUnchecked.EvaluateExpression<short?>("x", RuleInput.Of<int?>("a", 100_000)));
    }

    [Fact]
    public void Lifted_ops_share_shape_cache_safely_across_rules()
    {
        var rules = new RuleSet(
        [
            new Rule("R1", "(m.Ni + 10) > 15"),
            new Rule("R2", "(m.Ni + 20) > 25"),
            new Rule("R3", "(decimal?(m.Ni) + 1.5m) == 11.5m"),
            new Rule("R4", "(decimal?(m.Ni) + 2.5m) == 12.5m"),
            new Rule("R5", "(-m.Ni) == -10"),
        ]);

        var m10 = new LiftedModel { Ni = 10 };
        var res = rules.Evaluate(("m", m10)).ThrowIfErrors();
        Assert.Equal([true, true, true, true, true], res.Select(r => r.IsSuccess));

        var mNull = new LiftedModel { Ni = null };
        var resNull = rules.Evaluate(("m", mNull)).ThrowIfErrors();
        Assert.Equal([false, false, false, false, false], resNull.Select(r => r.IsSuccess));
    }

    // --- P1-4: WhereMerger fusion + FastCompiler/FrameLinq First/FirstOrDefault/Min/Max ---

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Where_and_Select_fusion_covers_first_last_single_and_aggregates(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);
        IEnumerable<int>[] sources =
        [
            new[] { 1, 2, 3, 4, 5 },
            new List<int> { 1, 2, 3, 4, 5 },
            Enumerable.Range(1, 5),
            new FrameLinqTests.Doubled { 1, 2, 3, 4, 5 },
        ];

        foreach (var xs in sources)
        {
            T Run<T>(string expr) => engine.EvaluateExpression<T>(expr, RuleInput.Of("xs", xs), ("k", 2));

            // Where + First/FirstOrDefault/Last/LastOrDefault/Single/SingleOrDefault (1-arg and 2-arg)
            Assert.Equal(xs.Where(x => x > 2).First(), Run<int>("xs.Where(x => x > 2).First()"));
            Assert.Equal(xs.Where(x => x > 2).First(y => y % 2 == 0), Run<int>("xs.Where(x => x > 2).First(y => y % 2 == 0)"));
            Assert.Equal(xs.Where(x => x > 99).FirstOrDefault(), Run<int>("xs.Where(x => x > 99).FirstOrDefault()"));
            Assert.Equal(xs.Where(x => x > 2).FirstOrDefault(y => y > 99), Run<int>("xs.Where(x => x > 2).FirstOrDefault(y => y > 99)"));
            Assert.Equal(xs.Where(x => x > 2).Last(), Run<int>("xs.Where(x => x > 2).Last()"));
            Assert.Equal(xs.Where(x => x > 2).Last(y => y < 5), Run<int>("xs.Where(x => x > 2).Last(y => y < 5)"));
            Assert.Equal(xs.Where(x => x > 99).LastOrDefault(), Run<int>("xs.Where(x => x > 99).LastOrDefault()"));
            Assert.Equal(xs.Where(x => x > 2).LastOrDefault(y => y > 99), Run<int>("xs.Where(x => x > 2).LastOrDefault(y => y > 99)"));
            Assert.Equal(xs.Where(x => x == 3).Single(), Run<int>("xs.Where(x => x == 3).Single()"));
            Assert.Equal(xs.Where(x => x > 2).Single(y => y == 4), Run<int>("xs.Where(x => x > 2).Single(y => y == 4)"));
            Assert.Equal(xs.Where(x => x > 99).SingleOrDefault(), Run<int>("xs.Where(x => x > 99).SingleOrDefault()"));
            Assert.Equal(xs.Where(x => x > 2).SingleOrDefault(y => y > 99), Run<int>("xs.Where(x => x > 2).SingleOrDefault(y => y > 99)"));

            // Select + Sum/Min/Max/Average, plus chained Where + Select + Sum
            Assert.Equal(xs.Select(x => x * 2).Sum(), Run<int>("xs.Select(x => x * k).Sum()"));
            Assert.Equal(xs.Select(x => x * 2).Min(), Run<int>("xs.Select(x => x * k).Min()"));
            Assert.Equal(xs.Select(x => x * 2).Max(), Run<int>("xs.Select(x => x * k).Max()"));
            Assert.Equal(xs.Select(x => x * 2).Average(), Run<double>("xs.Select(x => x * k).Average()"));
            Assert.Equal(xs.Where(x => x > 2).Select(x => x * 2).Sum(), Run<int>("xs.Where(x => x > 2).Select(x => x * k).Sum()"));
            Assert.Equal(xs.Where(x => x > 2).Select(x => x * 2).Min(), Run<int>("xs.Where(x => x > 2).Select(x => x * k).Min()"));
            Assert.Equal(xs.Where(x => x > 2).Select(x => x * 2).Max(), Run<int>("xs.Where(x => x > 2).Select(x => x * k).Max()"));
        }

        // Select(s).Any() / Count() MUST NOT drop throwing selector s
        var lines = Order.Sample().Lines; // contains null Sku on line 4
        Assert.IsType<NullReferenceException>(Assert.Throws<RuleException>(() =>
            engine.EvaluateExpression<int>("lines.Select(l => l.Sku.Length).Count()", ("lines", lines))).InnerException);
        Assert.IsType<NullReferenceException>(Assert.Throws<RuleException>(() =>
            engine.EvaluateExpression<bool>("lines.Where(l => l.Sku == null).Select(l => l.Sku.Length).Any()", ("lines", lines))).InnerException);

        // Exact InvalidOperationException message fidelity for 1-arg vs 2-arg Where + First/Last/Single/SingleOrDefault
        var nums = new List<int> { 1, 2, 3, 4, 5 };
        void AssertSameInvalidOp(Action linqCall, string expr)
        {
            var expected = Assert.Throws<InvalidOperationException>(linqCall);
            var actual = Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() =>
                engine.EvaluateExpression<int>(expr, ("xs", nums))).InnerException);
            Assert.Equal(expected.Message, actual.Message);
        }

        AssertSameInvalidOp(() => nums.Where(x => x > 99).First(), "xs.Where(x => x > 99).First()");
        AssertSameInvalidOp(() => nums.Where(x => x > 99).Last(), "xs.Where(x => x > 99).Last()");
        AssertSameInvalidOp(() => nums.Where(x => x > 99).Single(), "xs.Where(x => x > 99).Single()");
        AssertSameInvalidOp(() => nums.Where(x => x > 1).Single(), "xs.Where(x => x > 1).Single()");
        AssertSameInvalidOp(() => nums.Where(x => x > 1).SingleOrDefault(), "xs.Where(x => x > 1).SingleOrDefault()");
        AssertSameInvalidOp(() => nums.Where(x => x > 2).First(y => y > 99), "xs.Where(x => x > 2).First(y => y > 99)");
        AssertSameInvalidOp(() => nums.Where(x => x > 2).Last(y => y > 99), "xs.Where(x => x > 2).Last(y => y > 99)");
        AssertSameInvalidOp(() => nums.Where(x => x > 2).Single(y => y > 99), "xs.Where(x => x > 2).Single(y => y > 99)");
        AssertSameInvalidOp(() => nums.Where(x => x > 1).Single(y => y > 2), "xs.Where(x => x > 1).Single(y => y > 2)");
        AssertSameInvalidOp(() => nums.Where(x => x > 1).SingleOrDefault(y => y > 2), "xs.Where(x => x > 1).SingleOrDefault(y => y > 2)");

        // Where(...).Last* MUST match BCL evaluation order (not fused into backward-scanning Enumerable.Last*(IList<T>, pred))
        var zeroFirstArr = new[] { 0, 1 };
        var zeroFirstList = new List<int> { 0, 1 };
        foreach (var expr in new[]
        {
            "xs.Where(x => 1 / x > 0).LastOrDefault(y => true)",
            "xs.Where(x => 1 / x > 0).Last(y => true)",
        })
        {
            Assert.IsType<DivideByZeroException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>(expr, ("xs", zeroFirstArr))).InnerException);
            Assert.IsType<DivideByZeroException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>(expr, ("xs", zeroFirstList))).InnerException);
        }

        void AssertSameOutcome(Func<int> bcl, string expr, RuleInput input)
        {
            Exception expectedEx = null;
            int expectedVal = 0;
            try { expectedVal = bcl(); }
            catch (Exception ex) { expectedEx = ex; }

            if (expectedEx != null)
            {
                Assert.IsType(expectedEx.GetType(), Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>(expr, input)).InnerException);
            }
            else
            {
                Assert.Equal(expectedVal, engine.EvaluateExpression<int>(expr, input));
            }
        }

        AssertSameOutcome(() => zeroFirstArr.Where(x => 1 / x > 0).LastOrDefault(), "xs.Where(x => 1 / x > 0).LastOrDefault()", ("xs", zeroFirstArr));
        AssertSameOutcome(() => zeroFirstList.Where(x => 1 / x > 0).LastOrDefault(), "xs.Where(x => 1 / x > 0).LastOrDefault()", ("xs", zeroFirstList));
        AssertSameOutcome(() => zeroFirstArr.Where(x => 1 / x > 0).Last(), "xs.Where(x => 1 / x > 0).Last()", ("xs", zeroFirstArr));
        AssertSameOutcome(() => zeroFirstList.Where(x => 1 / x > 0).Last(), "xs.Where(x => 1 / x > 0).Last()", ("xs", zeroFirstList));

        // List<T> subclass with custom enumerator: 1-arg First()/FirstOrDefault() use IList<T> indexer like BCL,
        // while 2-arg First(predicate) enumerates via GetEnumerator().
        var doubled = new FrameLinqTests.Doubled { 1, 2 };
        var emptyDoubled = new FrameLinqTests.Doubled();
        var doubledModel = new SequenceModel { IntList = doubled, IntSeq = doubled };
        var emptyDoubledModel = new SequenceModel { IntList = emptyDoubled, IntSeq = emptyDoubled };

        Assert.Equal(((IEnumerable<int>)doubled).First(), engine.EvaluateExpression<int>("m.IntList.First()", ("m", doubledModel)));
        Assert.Equal(((IEnumerable<int>)doubled).First(), engine.EvaluateExpression<int>("m.IntSeq.First()", ("m", doubledModel)));
        Assert.Equal(((IEnumerable<int>)doubled).FirstOrDefault(), engine.EvaluateExpression<int>("m.IntList.FirstOrDefault()", ("m", doubledModel)));
        Assert.Equal(((IEnumerable<int>)doubled).FirstOrDefault(), engine.EvaluateExpression<int>("m.IntSeq.FirstOrDefault()", ("m", doubledModel)));
        Assert.Equal(((IEnumerable<int>)doubled).First(x => x > 1), engine.EvaluateExpression<int>("m.IntList.First(x => x > 1)", ("m", doubledModel)));
        Assert.Equal(((IEnumerable<int>)doubled).First(x => x > 1), engine.EvaluateExpression<int>("m.IntSeq.First(x => x > 1)", ("m", doubledModel)));
        Assert.Equal(0, engine.EvaluateExpression<int>("m.IntList.FirstOrDefault()", ("m", emptyDoubledModel)));
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() =>
            engine.EvaluateExpression<int>("m.IntList.First()", ("m", emptyDoubledModel))).InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void First_FirstOrDefault_Min_Max_match_linq_across_collections_empty_null_and_nested(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);
        var model = new SequenceModel
        {
            IntArray = [5, 2, 9, 1, 7],
            IntList = [5, 2, 9, 1, 7],
            IntSeq = new HashSet<int> { 5, 2, 9, 1, 7 },
            NullableIntArray = [null, 4, null, 2, 8],
            NullableIntList = [null, null],
            NullableIntSeq = Enumerable.Range(1, 4).Select(i => (int?)(i % 2 == 0 ? i : null)),
            DecimalArray = [3.5m, 1.25m, 9.75m],
            NullableDecimalList = [null, 2.5m, 0.5m],
            StringArray = [null, "charlie", "alpha", "bravo"],
            StringList = [null, null],
            DateArray = [new DateTime(2026, 5, 1), new DateTime(2024, 1, 1), new DateTime(2027, 1, 1)],
            NullableDateList = [null, new DateTime(2025, 6, 1), new DateTime(2023, 3, 1)],
            ShortArray = [10, -4, 30],
            StatusArray = [OrderStatus.Paid, OrderStatus.Closed, OrderStatus.Draft],
            Lines = Order.Sample().Lines,
            LineArray = Order.Sample().Lines.ToArray(),
            LineSeq = Order.Sample().Lines.Select(l => l),
        };

        // 1-arg and 2-arg First / FirstOrDefault
        Assert.Equal(5, engine.EvaluateExpression<int>("m.IntArray.First()", ("m", model)));
        Assert.Equal(5, engine.EvaluateExpression<int>("m.IntList.First()", ("m", model)));
        Assert.Equal(5, engine.EvaluateExpression<int>("m.IntSeq.First()", ("m", model)));
        Assert.Equal(9, engine.EvaluateExpression<int>("m.IntArray.First(x => x > 5)", ("m", model)));
        Assert.Equal(9, engine.EvaluateExpression<int>("m.IntList.First(x => x > 5)", ("m", model)));
        Assert.Equal(9, engine.EvaluateExpression<int>("m.IntSeq.First(x => x > 5)", ("m", model)));
        Assert.Equal(0, engine.EvaluateExpression<int>("m.IntArray.FirstOrDefault(x => x > 100)", ("m", model)));
        Assert.Equal(0, engine.EvaluateExpression<int>("m.IntList.FirstOrDefault(x => x > 100)", ("m", model)));
        Assert.Equal(0, engine.EvaluateExpression<int>("m.IntSeq.FirstOrDefault(x => x > 100)", ("m", model)));

        // Runtime T[] passed as IEnumerable<T>
        var runtimeArrModel = new SequenceModel { IntSeq = new[] { 10, 20, 30 }, LineSeq = Order.Sample().Lines.ToArray() };
        Assert.Equal(10, engine.EvaluateExpression<int>("m.IntSeq.First()", ("m", runtimeArrModel)));
        Assert.Equal(20, engine.EvaluateExpression<int>("m.IntSeq.First(x => x > 15)", ("m", runtimeArrModel)));
        Assert.Equal(10, engine.EvaluateExpression<int>("m.IntSeq.Min()", ("m", runtimeArrModel)));
        Assert.Equal(30, engine.EvaluateExpression<int>("m.IntSeq.Max()", ("m", runtimeArrModel)));
        Assert.Equal("A-100", engine.EvaluateExpression<string>("m.LineSeq.First().Sku", ("m", runtimeArrModel)));

        // Min / Max (1-arg & 2-arg, numeric, nullable, decimal, string, DateTime, short, enum)
        Assert.Equal(1, engine.EvaluateExpression<int>("m.IntArray.Min()", ("m", model)));
        Assert.Equal(9, engine.EvaluateExpression<int>("m.IntArray.Max()", ("m", model)));
        Assert.Equal(1, engine.EvaluateExpression<int>("m.IntList.Min()", ("m", model)));
        Assert.Equal(9, engine.EvaluateExpression<int>("m.IntList.Max()", ("m", model)));
        Assert.Equal(1, engine.EvaluateExpression<int>("m.IntSeq.Min()", ("m", model)));
        Assert.Equal(9, engine.EvaluateExpression<int>("m.IntSeq.Max()", ("m", model)));

        Assert.Equal(2, engine.EvaluateExpression<int?>("m.NullableIntArray.Min()", ("m", model)));
        Assert.Equal(8, engine.EvaluateExpression<int?>("m.NullableIntArray.Max()", ("m", model)));
        Assert.Null(engine.EvaluateExpression<int?>("m.NullableIntList.Min()", ("m", model)));
        Assert.Null(engine.EvaluateExpression<int?>("m.NullableIntList.Max()", ("m", model)));
        Assert.Equal(2, engine.EvaluateExpression<int?>("m.NullableIntSeq.Min()", ("m", model)));
        Assert.Equal(4, engine.EvaluateExpression<int?>("m.NullableIntSeq.Max()", ("m", model)));

        Assert.Equal(1.25m, engine.EvaluateExpression<decimal>("m.DecimalArray.Min()", ("m", model)));
        Assert.Equal(9.75m, engine.EvaluateExpression<decimal>("m.DecimalArray.Max()", ("m", model)));
        Assert.Equal(0.5m, engine.EvaluateExpression<decimal?>("m.NullableDecimalList.Min()", ("m", model)));
        Assert.Equal(2.5m, engine.EvaluateExpression<decimal?>("m.NullableDecimalList.Max()", ("m", model)));

        Assert.Equal("alpha", engine.EvaluateExpression<string>("m.StringArray.Min()", ("m", model)));
        Assert.Equal("charlie", engine.EvaluateExpression<string>("m.StringArray.Max()", ("m", model)));
        Assert.Null(engine.EvaluateExpression<string>("m.StringList.Min()", ("m", model)));
        Assert.Null(engine.EvaluateExpression<string>("m.StringList.Max()", ("m", model)));

        Assert.Equal(new DateTime(2024, 1, 1), engine.EvaluateExpression<DateTime>("m.DateArray.Min()", ("m", model)));
        Assert.Equal(new DateTime(2027, 1, 1), engine.EvaluateExpression<DateTime>("m.DateArray.Max()", ("m", model)));
        Assert.Equal(new DateTime(2023, 3, 1), engine.EvaluateExpression<DateTime?>("m.NullableDateList.Min()", ("m", model)));
        Assert.Equal(new DateTime(2025, 6, 1), engine.EvaluateExpression<DateTime?>("m.NullableDateList.Max()", ("m", model)));

        Assert.Equal((short)-4, engine.EvaluateExpression<short>("m.ShortArray.Min()", ("m", model)));
        Assert.Equal((short)30, engine.EvaluateExpression<short>("m.ShortArray.Max()", ("m", model)));
        Assert.Equal(OrderStatus.Draft, engine.EvaluateExpression<OrderStatus>("m.StatusArray.Min()", ("m", model)));
        Assert.Equal(OrderStatus.Closed, engine.EvaluateExpression<OrderStatus>("m.StatusArray.Max()", ("m", model)));

        // Selector Min / Max + nested capturing outer loop variable
        Assert.Equal(1, engine.EvaluateExpression<int>("m.Lines.Min(l => l.Position)", ("m", model)));
        Assert.Equal(4, engine.EvaluateExpression<int>("m.Lines.Max(l => l.Position)", ("m", model)));
        Assert.Equal(1, engine.EvaluateExpression<int>("m.LineArray.Min(l => l.Position)", ("m", model)));
        Assert.Equal(4, engine.EvaluateExpression<int>("m.LineSeq.Max(l => l.Position)", ("m", model)));
        Assert.Equal("A-100", engine.EvaluateExpression<string>("m.Lines.Min(l => l.Sku)", ("m", model)));
        Assert.Equal("D-300", engine.EvaluateExpression<string>("m.Lines.Max(l => l.Sku)", ("m", model)));
        Assert.Equal(6, engine.EvaluateExpression<int>("m.IntList.Min(x => m.IntList.Min(y => x + y))", ("m", new SequenceModel { IntList = [3, 5] })));
        Assert.Equal(10, engine.EvaluateExpression<int>("m.IntSeq.Max(x => m.IntSeq.Max(y => x + y))", ("m", new SequenceModel { IntSeq = new HashSet<int> { 3, 5 } })));
        Assert.Equal(5, engine.EvaluateExpression<int>("m.IntList.First(x => m.IntList.Any(y => y == x + 2))", ("m", new SequenceModel { IntList = [1, 5, 7] })));

        // Empty sequence exceptions vs default returns
        var empty = new SequenceModel { IntArray = [], IntList = [], IntSeq = Enumerable.Empty<int>(), NullableIntArray = [], StringList = [] };
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>("m.IntArray.First()", ("m", empty))).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>("m.IntList.First()", ("m", empty))).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>("m.IntSeq.First()", ("m", empty))).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>("m.IntList.First(x => x > 0)", ("m", empty))).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>("m.IntArray.Min()", ("m", empty))).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>("m.IntList.Max()", ("m", empty))).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>("m.IntSeq.Min(x => x)", ("m", empty))).InnerException);
        Assert.Equal(0, engine.EvaluateExpression<int>("m.IntArray.FirstOrDefault()", ("m", empty)));
        Assert.Equal(0, engine.EvaluateExpression<int>("m.IntList.FirstOrDefault()", ("m", empty)));
        Assert.Equal(0, engine.EvaluateExpression<int>("m.IntSeq.FirstOrDefault()", ("m", empty)));
        Assert.Null(engine.EvaluateExpression<int?>("m.NullableIntArray.Min()", ("m", empty)));
        Assert.Null(engine.EvaluateExpression<string>("m.StringList.Max()", ("m", empty)));

        // Null source throws ArgumentNullException("source")
        var nullModel = new SequenceModel();
        foreach (var expr in new[] { "m.IntArray.First()", "m.IntList.FirstOrDefault()", "m.IntArray.Min()", "m.IntList.Max(x => x)", "m.IntSeq.First(x => x > 0)" })
        {
            var argNull = Assert.IsType<ArgumentNullException>(Assert.Throws<RuleException>(() => engine.EvaluateExpression<int>(expr, ("m", nullModel))).InnerException);
            Assert.Equal("source", argNull.ParamName);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Min_Max_floating_point_NaN_semantics_match_linq(bool otherCompiler)
    {
        var engine = CreateEngine(otherCompiler);

        double[][] doubleCases =
        [
            [2.0, double.NaN, 1.0],
            [double.NaN, 2.0, 1.0],
            [1.0, 3.0, double.NaN],
            [double.NaN, double.NaN],
        ];

        foreach (var arr in doubleCases)
        {
            var list = arr.ToList();
            IEnumerable<double> seq = arr.Select(x => x);
            var m = new SequenceModel
            {
                DoubleArray = arr,
                DoubleList = list,
                DoubleSeq = seq,
                NullableDoubleArray = arr.Select(x => (double?)x).Prepend(null).ToArray(),
                NullableDoubleList = arr.Select(x => (double?)x).Append(null).ToList(),
                FloatArray = arr.Select(x => (float)x).ToArray(),
                NullableFloatList = arr.Select(x => (float?)x).Prepend(null).ToList(),
            };

            // Min returns NaN if ANY element is NaN; Max ignores NaN unless ALL non-null elements are NaN.
            Assert.Equal(arr.Min(), engine.EvaluateExpression<double>("m.DoubleArray.Min()", ("m", m)));
            Assert.Equal(arr.Max(), engine.EvaluateExpression<double>("m.DoubleArray.Max()", ("m", m)));
            Assert.Equal(list.Min(), engine.EvaluateExpression<double>("m.DoubleList.Min()", ("m", m)));
            Assert.Equal(list.Max(), engine.EvaluateExpression<double>("m.DoubleList.Max()", ("m", m)));
            Assert.Equal(seq.Min(), engine.EvaluateExpression<double>("m.DoubleSeq.Min()", ("m", m)));
            Assert.Equal(seq.Max(), engine.EvaluateExpression<double>("m.DoubleSeq.Max()", ("m", m)));
            Assert.Equal(list.Min(x => x), engine.EvaluateExpression<double>("m.DoubleList.Min(x => x)", ("m", m)));
            Assert.Equal(list.Max(x => x), engine.EvaluateExpression<double>("m.DoubleList.Max(x => x)", ("m", m)));

            Assert.Equal(m.NullableDoubleArray.Min(), engine.EvaluateExpression<double?>("m.NullableDoubleArray.Min()", ("m", m)));
            Assert.Equal(m.NullableDoubleArray.Max(), engine.EvaluateExpression<double?>("m.NullableDoubleArray.Max()", ("m", m)));
            Assert.Equal(m.NullableDoubleList.Min(), engine.EvaluateExpression<double?>("m.NullableDoubleList.Min()", ("m", m)));
            Assert.Equal(m.NullableDoubleList.Max(), engine.EvaluateExpression<double?>("m.NullableDoubleList.Max()", ("m", m)));

            Assert.Equal(m.FloatArray.Min(), engine.EvaluateExpression<float>("m.FloatArray.Min()", ("m", m)));
            Assert.Equal(m.FloatArray.Max(), engine.EvaluateExpression<float>("m.FloatArray.Max()", ("m", m)));
            Assert.Equal(m.NullableFloatList.Min(), engine.EvaluateExpression<float?>("m.NullableFloatList.Min()", ("m", m)));
            Assert.Equal(m.NullableFloatList.Max(), engine.EvaluateExpression<float?>("m.NullableFloatList.Max()", ("m", m)));
        }
    }

    public sealed class NaNShortCircuitProbe
    {
        public int Calls { get; private set; }
        public double PickDouble(int x) { Calls++; if (x == 2) throw new InvalidOperationException("after NaN"); return x == 1 ? double.NaN : x; }
        public float PickFloat(int x) { Calls++; if (x == 2) throw new InvalidOperationException("after NaN"); return x == 1 ? float.NaN : x; }
        public double? PickNullableDouble(int x) { Calls++; if (x == 2) throw new InvalidOperationException("after NaN"); return x == -1 ? null : x == 1 ? double.NaN : x; }
        public float? PickNullableFloat(int x) { Calls++; if (x == 2) throw new InvalidOperationException("after NaN"); return x == -1 ? null : x == 1 ? float.NaN : x; }
    }

    private static IEnumerable<double> DoublesThenThrow(bool nanFirst)
    {
        if (!nanFirst) yield return 1.0;
        yield return double.NaN;
        throw new InvalidOperationException("enumerated past NaN");
    }

    private static IEnumerable<float> FloatsThenThrow(bool nanFirst)
    {
        if (!nanFirst) yield return 1.0f;
        yield return float.NaN;
        throw new InvalidOperationException("enumerated past NaN");
    }

    private static IEnumerable<double?> NullableDoublesThenThrow(bool nanFirst)
    {
        yield return null;
        if (!nanFirst) yield return 1.0;
        yield return double.NaN;
        throw new InvalidOperationException("enumerated past NaN");
    }

    private static IEnumerable<float?> NullableFloatsThenThrow(bool nanFirst)
    {
        yield return null;
        if (!nanFirst) yield return 1.0f;
        yield return float.NaN;
        throw new InvalidOperationException("enumerated past NaN");
    }

    [Fact]
    public void Min_floating_point_short_circuits_immediately_on_NaN()
    {
        if (Environment.Version.Major == 4) return; // FastCompiler is netstandard2.1+ only; .NET Framework 4.8 Enumerable.Min does not short-circuit on NaN

        var engine = new RuleEngine();

        // 1. Lazy IEnumerable<T> yielding NaN (first or second) then throwing: Min short-circuits without throwing, while Max does not.
        foreach (var nanFirst in new[] { false, true })
        {
            Assert.True(double.IsNaN(engine.EvaluateExpression<double>("xs.Min()", RuleInput.Of("xs", DoublesThenThrow(nanFirst)))));
            Assert.True(double.IsNaN(engine.EvaluateExpression<double>("xs.Min(x => x)", RuleInput.Of("xs", DoublesThenThrow(nanFirst)))));
            Assert.True(float.IsNaN(engine.EvaluateExpression<float>("xs.Min()", RuleInput.Of("xs", FloatsThenThrow(nanFirst)))));
            Assert.True(float.IsNaN(engine.EvaluateExpression<float>("xs.Min(x => x)", RuleInput.Of("xs", FloatsThenThrow(nanFirst)))));
            Assert.True(double.IsNaN(engine.EvaluateExpression<double?>("xs.Min()", RuleInput.Of("xs", NullableDoublesThenThrow(nanFirst))).Value));
            Assert.True(double.IsNaN(engine.EvaluateExpression<double?>("xs.Min(x => x)", RuleInput.Of("xs", NullableDoublesThenThrow(nanFirst))).Value));
            Assert.True(float.IsNaN(engine.EvaluateExpression<float?>("xs.Min()", RuleInput.Of("xs", NullableFloatsThenThrow(nanFirst))).Value));
            Assert.True(float.IsNaN(engine.EvaluateExpression<float?>("xs.Min(x => x)", RuleInput.Of("xs", NullableFloatsThenThrow(nanFirst))).Value));

            // Max must NOT short-circuit on NaN
            Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() =>
                engine.EvaluateExpression<double>("xs.Max()", RuleInput.Of("xs", DoublesThenThrow(nanFirst)))).InnerException);
        }

        // 2. List<T> and T[] with a throwing selector after a NaN element: selector must never run past NaN.
        int[] arr = [0, 1, 2];
        List<int> list = [0, 1, 2];
        int[] nullableArr = [-1, 0, 1, 2];
        List<int> nullableList = [-1, 0, 1, 2];

        var p1 = new NaNShortCircuitProbe();
        Assert.True(double.IsNaN(engine.EvaluateExpression<double>("xs.Min(x => p.PickDouble(x))", ("xs", arr), ("p", p1))));
        Assert.Equal(2, p1.Calls);

        var p2 = new NaNShortCircuitProbe();
        Assert.True(double.IsNaN(engine.EvaluateExpression<double>("xs.Min(x => p.PickDouble(x))", ("xs", list), ("p", p2))));
        Assert.Equal(2, p2.Calls);

        var p3 = new NaNShortCircuitProbe();
        Assert.True(float.IsNaN(engine.EvaluateExpression<float>("xs.Min(x => p.PickFloat(x))", ("xs", arr), ("p", p3))));
        Assert.Equal(2, p3.Calls);

        var p4 = new NaNShortCircuitProbe();
        Assert.True(float.IsNaN(engine.EvaluateExpression<float>("xs.Min(x => p.PickFloat(x))", ("xs", list), ("p", p4))));
        Assert.Equal(2, p4.Calls);

        var p5 = new NaNShortCircuitProbe();
        Assert.True(double.IsNaN(engine.EvaluateExpression<double?>("xs.Min(x => p.PickNullableDouble(x))", ("xs", nullableArr), ("p", p5)).Value));
        Assert.Equal(3, p5.Calls);

        var p6 = new NaNShortCircuitProbe();
        Assert.True(double.IsNaN(engine.EvaluateExpression<double?>("xs.Min(x => p.PickNullableDouble(x))", ("xs", nullableList), ("p", p6)).Value));
        Assert.Equal(3, p6.Calls);

        var p7 = new NaNShortCircuitProbe();
        Assert.True(float.IsNaN(engine.EvaluateExpression<float?>("xs.Min(x => p.PickNullableFloat(x))", ("xs", nullableArr), ("p", p7)).Value));
        Assert.Equal(3, p7.Calls);

        var p8 = new NaNShortCircuitProbe();
        Assert.True(float.IsNaN(engine.EvaluateExpression<float?>("xs.Min(x => p.PickNullableFloat(x))", ("xs", nullableList), ("p", p8)).Value));
        Assert.Equal(3, p8.Calls);
    }

    // --- P1-5: Shape-cached ExpandoAdapter & single-delegate DynamicObjectBinder ---

    [Fact]
    public void ExpandoAdapter_handles_varying_key_order_nested_nulls_mixed_lists_and_shape_mismatches()
    {
        var engine = new RuleEngine();

        // Varying key insertion order: { A, B } vs { B, A } should produce equivalent adapted objects and share compiled plans
        IDictionary<string, object> e1 = new ExpandoObject();
        e1["Amount"] = 10m;
        e1["Code"] = "US";
        e1["Empty"] = null;
        e1["Missing"] = DBNull.Value;

        IDictionary<string, object> e2 = new ExpandoObject();
        e2["Missing"] = DBNull.Value;
        e2["Empty"] = null;
        e2["Code"] = "DE";
        e2["Amount"] = 25m;

        Assert.Equal("US:10", engine.EvaluateExpression<string>("x.Code + \":\" + x.Amount", ("x", e1)));
        Assert.Equal("DE:25", engine.EvaluateExpression<string>("x.Code + \":\" + x.Amount", ("x", e2)));
        Assert.True(engine.EvaluateExpression<bool>("x.Empty == null && x.Missing == null", ("x", e2)));

        // Nested ExpandoObjects + List<ExpandoObject> with mismatched second element (extra key + missing key + ChangeType)
        dynamic c1 = new ExpandoObject();
        c1.Id = 1;
        c1.Score = 10;

        IDictionary<string, object> c2 = new ExpandoObject();
        c2["Score"] = 20L; // ChangeType long -> int
        c2["Id"] = 2;
        c2["ExtraIgnored"] = "ignored";

        IDictionary<string, object> c3 = new ExpandoObject();
        c3["Id"] = 3; // Score omitted -> default(int) = 0

        IDictionary<string, object> root = new ExpandoObject();
        root["Child"] = c1;
        root["Items"] = new List<object> { c1, c2, c3, null };
        root["MixedNums"] = new object[] { 1, 2L, (short)3 };
        root["EmptyList"] = new List<string>();

        Assert.Equal(1, engine.EvaluateExpression<int>("r.Child.Id", ("r", root)));
        Assert.Equal(6, engine.EvaluateExpression<int>("r.Items.Where(i => i != null).Sum(i => i.Id)", ("r", root)));
        Assert.Equal(30, engine.EvaluateExpression<int>("r.Items.Where(i => i != null).Sum(i => i.Score)", ("r", root)));
        Assert.Equal(6, engine.EvaluateExpression<int>("r.MixedNums.Sum(n => n)", ("r", root)));
        Assert.Equal(0, engine.EvaluateExpression<int>("r.EmptyList.Count", ("r", root)));

        // Empty ExpandoObject
        var empty = new ExpandoObject();
        Assert.True(engine.EvaluateExpression<bool>("x != null", ("x", empty)));
    }

    [Fact]
    public void ExpandoAdapter_cache_bounds_and_RowSchema_single_delegate_binder_work_under_concurrency()
    {
        var engine = new RuleEngine();

        // Exercise > 1024 distinct ExpandoObject shapes to verify bounded cache eviction does not fail.
        for (var i = 0; i < 1100; i++)
        {
            IDictionary<string, object> e = new ExpandoObject();
            e[$"K{i}"] = i;
            Assert.Equal(i, engine.EvaluateExpression<int>($"x.K{i}", ("x", e)));
        }

        // Concurrent evaluation of identical ExpandoObject shape + RowSchema binder
        var schema = new RowSchema(
            ("A", typeof(int)),
            ("B", typeof(string)),
            ("C", typeof(decimal?)),
            ("D", typeof(OrderStatus)));
        var table = new DataTable();
        table.Columns.Add("A", typeof(int));
        table.Columns.Add("B", typeof(string));
        table.Columns.Add("C", typeof(decimal));
        table.Columns.Add("D", typeof(string));
        var row = table.NewRow();
        row["A"] = 7;
        row["B"] = "ok";
        row["C"] = 12.5m;
        row["D"] = "Paid";
        table.Rows.Add(row);

        var results = Enumerable.Range(0, 64).AsParallel().Select(i =>
        {
            IDictionary<string, object> exp = new ExpandoObject();
            exp["Value"] = i;
            exp["Tag"] = "t";
            var expVal = engine.EvaluateExpression<int>("e.Value + e.Tag.Length", ("e", exp));
            var rowVal = engine.EvaluateExpression<decimal>("r.A + (r.C ?? 0m)", schema.Input("r", row));
            return (expVal == i + 1) && (rowVal == 19.5m);
        }).ToList();

        Assert.All(results, Assert.True);
    }
}
