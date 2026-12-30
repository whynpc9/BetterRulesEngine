using System.Collections;
using System.Globalization;

namespace BetterRulesEngine.Tests;

/// <summary>Any, All, Count, Sum and Where with a condition are replaced when compiling; they must behave as those of LINQ.</summary>
public class FrameLinqTests
{
    /// <summary>A list that enumerates something else than it contains.</summary>
    public sealed class Doubled : List<int>, IEnumerable<int>
    {
        IEnumerator<int> IEnumerable<int>.GetEnumerator() => this.ToArray().Select(x => x * 2).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<int>)this).GetEnumerator();
    }

    public sealed class Growing
    {
        public List<int> Items { get; } = [1, 2, 3];

        public bool Grow()
        {
            Items.Add(0);
            return false;
        }
    }

    public static TheoryData<IEnumerable<int>> Sources =>
        [new List<int> { 1, 2, 3 }, new[] { 1, 2, 3 }, new List<int>(), Array.Empty<int>(), new HashSet<int> { 1, 5 }, Enumerable.Range(0, 4), new Doubled { 1, 2 }];

    [Theory]
    [MemberData(nameof(Sources))]
    public void Same_results_as_linq(IEnumerable<int> xs)
    {
        var engine = new RuleEngine();
        T Run<T>(string expression) => engine.EvaluateExpression<T>(expression, RuleInput.Of("xs", xs), ("n", 2));

        Assert.Equal(xs.Any(x => x > 2), Run<bool>("xs.Any(x => x > 2)"));
        Assert.Equal(xs.All(x => x > 0), Run<bool>("xs.All(x => x > 0)"));
        Assert.Equal(xs.Count(x => x > 1), Run<int>("xs.Count(x => x > 1)"));
        Assert.Equal(xs.Any(x => x == 2), Run<bool>("xs.Any(x => x == n)"));
        Assert.Equal(xs.All(x => x <= 2), Run<bool>("xs.All(x => x <= n)"));
        Assert.Equal(xs.Count(x => x <= 2), Run<int>("xs.Count(x => x <= n)"));
        Assert.Equal(xs.Count(x => xs.Any(y => y == x + 1)), Run<int>("xs.Count(x => xs.Any(y => y == x + 1))"));
        Assert.Equal(xs.Count(x => xs.All(y => y * 2 >= x)), Run<int>("xs.Count(x => xs.All(y => y * n >= x))"));
        Assert.Equal(xs.Any(x => xs.Any(y => xs.Any(z => x + y == z))), Run<bool>("xs.Any(x => xs.Any(y => xs.Any(z => x + y == z)))"));
    }

    [Theory]
    [InlineData("Any")]
    [InlineData("All")]
    [InlineData("Count")]
    public void Same_exceptions_as_linq(string method)
    {
        var engine = new RuleEngine();
        var expected = Assert.Throws<ArgumentNullException>(() => ((IEnumerable<int>)null).Any(x => x > 1));

        var error = Assert.IsType<ArgumentNullException>(Assert.Throws<RuleException>(
            () => engine.EvaluateExpression<object>($"xs.{method}(x => x > 1)", RuleInput.Of<List<int>>("xs", null))).InnerException);
        Assert.Equal(expected.Message, error.Message);
    }

    /// <summary>LINQ stopped noticing this in .NET 9. Inputs must not change, but if one does, the loop still has to end.</summary>
    [Theory]
    [InlineData("g.Items.Any(x => g.Grow())", false)]
    [InlineData("g.Items.All(x => !g.Grow())", true)]
    [InlineData("g.Items.Count(x => !g.Grow())", 3)]
    [InlineData("g.Items.Sum(x => g.Grow() ? 0 : x)", 6)]
    public void A_list_that_grows_during_the_loop(string expression, object expected)
    {
        var growing = new Growing();
        object Run() => new RuleEngine().EvaluateExpression<object>(expression, ("g", growing));

        if (Environment.Version.Major == 4) // .NET Framework, where the items are enumerated
        {
            Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(Run).InnerException);
            return;
        }

        Assert.Equal(expected, Run());
        Assert.Equal(6, growing.Items.Count); // only the three it started with were looked at
    }

    [Fact]
    public void Lists_of_a_derived_type()
    {
        IEnumerable<object> texts = new List<string> { "a", null }, array = new[] { "a", null };
        var engine = new RuleEngine();

        Assert.Equal(1, engine.EvaluateExpression<int>("xs.Count(x => x == null)", RuleInput.Of("xs", texts)));
        Assert.True(engine.EvaluateExpression<bool>("xs.Any(x => x == null)", RuleInput.Of("xs", array)));
    }

    public sealed class Amount
    {
        public int Int { get; init; }
        public long Long { get; init; }
        public float Float { get; init; }
        public double Double { get; init; }
        public decimal Decimal { get; init; }
        public int? NullableInt { get; init; }
        public long? NullableLong { get; init; }
        public float? NullableFloat { get; init; }
        public double? NullableDouble { get; init; }
        public decimal? NullableDecimal { get; init; }
        public bool Counts { get; init; }
        public short Short { get; init; }
    }

    private static readonly Amount[] Amounts =
    [
        new() { Int = 1, Long = 1L << 40, Float = 0.1f, Double = 0.1, Decimal = 1.10m, Counts = true, Short = 3 },
        new() { Int = -7, Long = 2, Float = 1e20f, Double = 1e200, Decimal = 2.505m, NullableInt = 4, NullableLong = 5, NullableFloat = 0.3f, NullableDouble = 0.7, NullableDecimal = 1.000m },
        new() { Int = 9, Long = 3, Float = 0.2f, Double = 0.2, Decimal = -0.10m, NullableInt = 6, NullableLong = 7, NullableFloat = 0.6f, NullableDouble = 0.1, NullableDecimal = 2.5m, Counts = true },
    ];

    public static TheoryData<string, bool> AmountSources
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var source in new[] { "array", "list", "iterator", "empty array", "empty list" })
            {
                data.Add(source, false);
                data.Add(source, true);
            }

            return data;
        }
    }

    /// <summary>With another compiler, only the general way to compile is used, as on .NET Framework.</summary>
    private static RuleEngine CreateEngine(bool otherCompiler) =>
        new(otherCompiler ? new RuleEngineOptions { ExpressionCompiler = e => e.Compile() } : new RuleEngineOptions());

    private static IEnumerable<Amount> GetAmounts(string source) => source switch
    {
        "array" => Amounts,
        "list" => Amounts.ToList(),
        "iterator" => Amounts.Select(a => a),
        "empty array" => Array.Empty<Amount>(),
        _ => new List<Amount>(),
    };

    [Theory]
    [MemberData(nameof(AmountSources))]
    public void Same_sums_as_linq(string source, bool otherCompiler)
    {
        var xs = GetAmounts(source);
        var engine = CreateEngine(otherCompiler);
        void Check<T>(Func<Amount, T> value, Func<IEnumerable<T>, T> sum, string name)
        {
            // As text, which shows the type, the scale of a decimal and every digit.
            string Show(object result) =>
                $"{result?.GetType().Name} " + (result is IFormattable number ? number.ToString(result is float or double ? "R" : null, CultureInfo.InvariantCulture) : null);

            Assert.Equal(Show(sum(xs.Select(value))), Show(engine.EvaluateExpression<T>($"xs.Sum(x => x.{name})", RuleInput.Of("xs", xs))));
            Assert.Equal(Show(sum(xs.Where(x => x.Counts).Select(value))),
                Show(engine.EvaluateExpression<T>($"xs.Where(x => x.Counts).Sum(x => x.{name})", RuleInput.Of("xs", xs))));
        }

        Check(x => x.Int, v => v.Sum(), "Int");
        Check(x => x.Long, v => v.Sum(), "Long");
        Check(x => x.Float, v => v.Sum(), "Float");
        Check(x => x.Double, v => v.Sum(), "Double");
        Check(x => x.Decimal, v => v.Sum(), "Decimal");
        Check(x => x.NullableInt, v => v.Sum(), "NullableInt");
        Check(x => x.NullableLong, v => v.Sum(), "NullableLong");
        Check(x => x.NullableFloat, v => v.Sum(), "NullableFloat");
        Check(x => x.NullableDouble, v => v.Sum(), "NullableDouble");
        Check(x => x.NullableDecimal, v => v.Sum(), "NullableDecimal");
        Assert.Equal(xs.Sum(x => x.Short), engine.EvaluateExpression<int>("xs.Sum(x => x.Short)", RuleInput.Of("xs", xs)));
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Sum_and_where_in_and_around_other_lambdas(IEnumerable<int> xs)
    {
        Check_sum_and_where(xs, CreateEngine(otherCompiler: false));
        Check_sum_and_where(xs, CreateEngine(otherCompiler: true));
    }

    private static void Check_sum_and_where(IEnumerable<int> xs, RuleEngine engine)
    {
        T Run<T>(string expression) => engine.EvaluateExpression<T>(expression, RuleInput.Of("xs", xs), ("n", 2));

        Assert.Equal(xs.Sum(x => x * 2), Run<int>("xs.Sum(x => x * n)"));
        Assert.Equal(xs.Sum(x => xs.Sum(y => x * y)), Run<int>("xs.Sum(x => xs.Sum(y => x * y))"));
        Assert.Equal(xs.Sum(x => xs.Count(y => y > x)), Run<int>("xs.Sum(x => xs.Count(y => y > x))"));
        Assert.Equal(xs.Any(x => xs.Sum(y => y * x) > 5), Run<bool>("xs.Any(x => xs.Sum(y => y * x) > 5)"));
        Assert.Equal(1 + xs.Sum(x => x > 1 ? x : 0) * 2, Run<int>("1 + xs.Sum(x => x > 1 ? x : 0) * 2"));
        Assert.Equal(xs.Where(x => x > 1).Any(), Run<bool>("xs.Where(x => x > 1).Any()"));
        Assert.Equal(xs.Where(x => x > 1).Count(), Run<int>("xs.Where(x => x > 1).Count()"));
        Assert.Equal(xs.Where(x => x > 1).Any(y => y < 3), Run<bool>("xs.Where(x => x > 1).Any(y => y < 3)"));
        Assert.Equal(xs.Where(x => x > 1).All(y => y < 3), Run<bool>("xs.Where(x => x > 1).All(y => y < 3)"));
        Assert.Equal(xs.Where(x => x > 1).Count(y => y <= 3), Run<int>("xs.Where(x => x > 1).Count(y => y <= 3)"));
        Assert.Equal(xs.Where(x => x > 1).Where(y => y < 5).Sum(z => z * 2), Run<int>("xs.Where(x => x > 1).Where(y => y < 5).Sum(z => z * n)"));
        Assert.Equal(xs.Where(x => x > 1).Where(y => y < 5).FirstOrDefault(), Run<int>("xs.Where(x => x > 1).Where(y => y < 5).FirstOrDefault()"));
        Assert.Equal(xs.Sum(x => xs.Where(y => y > x).Sum(z => z * x)), Run<int>("xs.Sum(x => xs.Where(y => y > x).Sum(z => z * x))"));
        Assert.Equal(xs.Any(x => xs.Any(y => xs.Where(z => z > x).Sum(z => z * y) > 6)),
            Run<bool>("xs.Any(x => xs.Any(y => xs.Where(z => z > x).Sum(w => w * y) > 6))"));
    }

    /// <summary>The second condition may rely on the first.</summary>
    [Theory]
    [InlineData("order.Lines.Where(l => l.Sku != null).Any(l => l.Sku.StartsWith(\"C\"))", true)]
    [InlineData("order.Lines.Where(l => l.Sku != null).All(l => l.Sku.Length == 5)", true)]
    [InlineData("order.Lines.Where(l => l.Sku != null).Count(l => l.Sku.Length == 5)", 3)]
    [InlineData("order.Lines.Where(l => l.Sku != null).Sum(l => l.Sku.Length)", 15)]
    [InlineData("order.Lines.Where(l => l.Sku != null).Where(l => l.Sku.Length == 5).Count()", 3)]
    public void Items_left_out_by_where_are_not_looked_at(string expression, object expected) =>
        Assert.Equal(expected, new RuleEngine().EvaluateExpression<object>(expression, ("order", Order.Sample())));

    [Fact]
    public void Sum_fails_as_that_of_linq()
    {
        var engine = new RuleEngine();
        Exception Fail(string expression, params RuleInput[] inputs) =>
            Assert.Throws<RuleException>(() => engine.EvaluateExpression<object>(expression, inputs)).InnerException;

        foreach (var xs in new IEnumerable<int>[] { new[] { int.MaxValue, 1 }, new List<int> { int.MaxValue, 1 }, Enumerable.Range(int.MaxValue - 1, 2) })
        {
            Assert.IsType<OverflowException>(Fail("xs.Sum(x => x)", RuleInput.Of("xs", xs)));
            Assert.Equal((long)xs.First() + xs.Last(), engine.EvaluateExpression<long>("xs.Sum(x => long(x))", RuleInput.Of("xs", xs)));
        }

        foreach (var expression in new[] { "xs.Sum(x => x)", "xs.Where(x => x > 1).Sum(x => x)", "xs.Where(x => x > 1).Any()" })
        {
            Assert.Equal("source", Assert.IsType<ArgumentNullException>(Fail(expression, RuleInput.Of<List<int>>("xs", null))).ParamName);
            Assert.Equal("source", Assert.IsType<ArgumentNullException>(Fail(expression, RuleInput.Of<int[]>("xs", null))).ParamName);
        }
    }

    public struct Meter
    {
        private int _reads;
        public int Read() => ++_reads;
    }

    /// <summary>Each lambda has its own copy of a struct, so reading it in one has no effect on the other.</summary>
    [Fact]
    public void Where_is_kept_for_structs_that_can_change()
    {
        var meters = new List<Meter> { new(), new() };
        Assert.Equal(meters.Where(m => m.Read() == 1).Sum(m => m.Read()),
            new RuleEngine().EvaluateExpression<int>("meters.Where(m => m.Read() == 1).Sum(m => m.Read())", ("meters", meters)));
    }

    /// <summary>Lists of one type can be used as those of a base type.</summary>
    [Fact]
    public void Where_on_items_of_a_derived_type()
    {
        IEnumerable<object> items = new List<string> { "a", "bb", null };
        Assert.Equal(2, new RuleEngine().EvaluateExpression<int>("items.Where(i => i != null).Count()", RuleInput.Of("items", items)));
    }
}
