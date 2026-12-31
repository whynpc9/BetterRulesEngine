using System.Dynamic;

namespace BetterRulesEngine.Tests;

/// <summary>Single expressions compiled to delegates that callers keep.</summary>
public class CompileTests
{
    public class RushOrder : Order
    {
        public int Priority { get; set; }
    }

    private sealed class DoublingAdapter : IInputAdapter
    {
        public bool TryAdapt(object value, out object adapted)
        {
            adapted = value is int number ? number * 2 : null;
            return adapted != null;
        }
    }

    private static class Probe
    {
        public static bool Cancel() => throw new OperationCanceledException("gave up");
    }

    private readonly RuleEngine _engine = new();

    [Fact]
    public void Filters_and_projects_with_LINQ()
    {
        var orders = Enumerable.Range(1, 5).Select(i => new Order { Quantity = i, Total = i * 10m }).ToList();

        var isLarge = _engine.Compile<Order, bool>("order.Quantity > 3", "order");
        var fee = _engine.Compile<Order, decimal>("order.Total * 0.5m", "order");

        Assert.Equal([20m, 25m], orders.Where(isLarge).Select(fee));
    }

    [Fact]
    public void Takes_two_inputs_in_the_order_of_their_names()
    {
        var subtract = _engine.Compile<int, decimal, decimal>("a - b", "a", "b");
        var swapped = _engine.Compile<int, decimal, decimal>("a - b", "b", "a");

        Assert.Equal(3m, subtract(5, 2m));
        Assert.Equal(-3m, swapped(5, 2m));
    }

    [Fact]
    public void Accepts_null_values()
    {
        Assert.True(_engine.Compile<Order, bool>("order == null", "order")(null));
        Assert.Equal([true, false, true], new int?[] { null, 5, 20 }.Select(_engine.Compile<int?, bool>("limit == null || limit > 10", "limit")));
        Assert.Null(_engine.Compile<Order, object>("order.Number", "order")(new Order()));
    }

    [Fact]
    public void Sees_the_declared_type_only()
    {
        Assert.Equal(7, _engine.Compile<Order, int>("order.Quantity", "order")(new RushOrder { Quantity = 7 }));
        Assert.Equal(3, _engine.Compile<RushOrder, int>("order.Priority", "order")(new RushOrder { Priority = 3 }));
        Assert.Throws<RuleExpressionException>(() => _engine.Compile<Order, int>("order.Priority", "order"));
    }

    [Fact]
    public void Does_not_apply_input_adapters()
    {
        var engine = new RuleEngine(new RuleEngineOptions().AddInputAdapter(new DoublingAdapter()));

        Assert.Equal(10, engine.EvaluateExpression<int>("n", ("n", 5)));
        Assert.Equal(5, engine.Compile<int, int>("n", "n")(5));
    }

    [Theory]
    [InlineData("order.Totl > 1", "Total")]
    [InlineData("order.Total >", null)]
    [InlineData("order.Total", null)]
    [InlineData("order.GetType().Assembly != null", null)]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void Reports_an_invalid_expression_when_compiling(string expression, string suggestion)
    {
        var error = Assert.Throws<RuleExpressionException>(() => _engine.Compile<Order, bool>(expression, "order"));
        var expected = Assert.Throws<RuleExpressionException>(() => _engine.EvaluateExpression<bool>(expression, ("order", new Order())));

        Assert.Equal((expected.Message, suggestion), (error.Message, error.Suggestion));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reports_a_failure_as_EvaluateExpression_does(bool explain)
    {
        const string text = "order.Number.Length > limit";
        var engine = new RuleEngine(new RuleEngineOptions { ExplainErrors = explain });
        var compiled = engine.Compile<Order, int, bool>(text, "order", "limit");

        var error = Assert.Throws<RuleException>(() => compiled(new Order(), 1));
        var expected = Assert.Throws<RuleException>(() => engine.EvaluateExpression<bool>(text, ("order", new Order()), ("limit", 1)));

        Assert.IsType<NullReferenceException>(error.InnerException);
        Assert.Equal((expected.Message, text), (error.Message, error.Expression));
        Assert.Equal(explain ? "`order.Number` is null, so `.Length` cannot be read." : null, error.Failure?.Message);
        Assert.True(compiled(new Order { Number = "N1" }, 1));
    }

    [Fact]
    public void Lets_cancellation_through()
    {
        var engine = new RuleEngine(new RuleEngineOptions().AddTypes(typeof(Probe)));

        Assert.Throws<OperationCanceledException>(() => engine.Compile<int, bool>("n > 0 && Probe.Cancel()", "n")(1));
    }

    [Fact]
    public void Rejects_inputs_it_cannot_compile_for()
    {
        Assert.Contains(nameof(RuleEngine.EvaluateExpression),
            Assert.Throws<ArgumentException>(() => _engine.Compile<object, bool>("x == null", "x")).Message);
        Assert.Throws<ArgumentException>(() => _engine.Compile<ExpandoObject, bool>("x == null", "x"));
        Assert.Throws<ArgumentException>(() => _engine.Compile<int, object, bool>("x == null", "n", "x"));
        Assert.Throws<ArgumentException>(() => _engine.Compile<int, bool>("n > 0", " "));
        Assert.Throws<ArgumentException>(() => _engine.Compile<int, int, bool>("n > 0", "n", "n"));
    }

    [Fact]
    public void Compiles_once_and_outlives_the_caches()
    {
        var compiled = 0;
        var engine = new RuleEngine(new RuleEngineOptions
        {
            MaxCachedExpressions = 1,
            ExpressionCompiler = lambda =>
            {
                compiled++;
                return lambda.Compile();
            },
        });

        var isLarge = engine.Compile<Order, bool>("order.Quantity > 18 && order.Number.Length > 0", "order");
        Assert.True(engine.EvaluateExpression<bool>("order.Quantity > 18 && order.Number.Length > 0", ("order", Order.Sample())));
        Assert.Equal(1, compiled);

        engine.EvaluateExpression<bool>("order.Quantity > 1", ("order", Order.Sample()));
        engine.EvaluateExpression<bool>("n > 1", ("n", 1));
        Assert.Equal(3, compiled);

        Assert.True(isLarge(Order.Sample()));
        Assert.NotNull(Assert.Throws<RuleException>(() => isLarge(new Order { Quantity = 20 })).Failure);
        Assert.Equal(3, compiled);
    }

    [Fact]
    public void Can_be_called_from_many_threads()
    {
        var count = _engine.Compile<int, int[], int>("numbers.Count(x => x < n)", "n", "numbers");
        var numbers = Enumerable.Range(0, 100).ToArray();

        Assert.All(Enumerable.Range(0, 10_000).AsParallel().Select(i => (i % 100, count(i % 100, numbers))).ToList(), r => Assert.Equal(r.Item1, r.Item2));
    }
}
