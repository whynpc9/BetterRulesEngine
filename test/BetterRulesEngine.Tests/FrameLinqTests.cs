using System.Collections;

namespace BetterRulesEngine.Tests;

/// <summary>Any, All and Count with a condition are replaced when compiling; they must behave as those of LINQ.</summary>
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
}
