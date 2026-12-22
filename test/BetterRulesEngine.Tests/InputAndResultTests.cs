namespace BetterRulesEngine.Tests;

/// <summary>How inputs get their types, and what can still be asked of a result.</summary>
public class InputAndResultTests
{
    public class RushOrder : Order
    {
        public int Priority { get; set; }
    }

    private int _compiled;

    private RuleEngineOptions Counting() => new RuleEngineOptions
    {
        ExpressionCompiler = lambda =>
        {
            Interlocked.Increment(ref _compiled);
            return lambda.Compile();
        },
    }.AddTypes(Helpers.Types);

    [Fact]
    public void Created_input_has_the_runtime_type_or_else_the_static_one()
    {
        Order order = new RushOrder { Priority = 3 };

        var present = RuleInput.Create("order", order);
        var absent = RuleInput.Create<Order>("order", null);

        Assert.Equal(("order", order, null), (present.Name, present.Value, present.DeclaredType));
        Assert.Equal(("order", null, typeof(Order)), (absent.Name, absent.Value, absent.DeclaredType));
        Assert.Throws<ArgumentException>(() => RuleInput.Create(" ", order));
        Assert.Throws<ArgumentException>(() => RuleInput.Create<Order>(" ", null));
    }

    [Fact]
    public void Created_input_may_be_null_or_of_a_derived_type()
    {
        Order rush = new RushOrder { Priority = 3, Total = 20m };
        var rules = new RuleSet([new Rule("Base", "order == null || order.Total > 10"), new Rule("Derived", "order == null || order.Priority > 1")]);
        RuleStatus[] Statuses(RuleInput order) => rules.Evaluate(order).Select(r => r.Status).ToArray();

        Assert.Equal([RuleStatus.Passed, RuleStatus.Passed], Statuses(RuleInput.Create("order", rush)));

        // Only a value shows that the order is a RushOrder.
        Assert.Equal([RuleStatus.Passed, RuleStatus.Faulted], Statuses(RuleInput.Create<Order>("order", null)));
        Assert.Equal([RuleStatus.Failed, RuleStatus.Faulted], Statuses(RuleInput.Create("order", new Order())));
        Assert.Equal([RuleStatus.Passed, RuleStatus.Faulted], Statuses(RuleInput.Of("order", rush)));
        Assert.IsType<RuleExpressionException>(rules.Evaluate(RuleInput.Create<Order>("order", null))["Derived"].Exception.InnerException);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(5, false)]
    [InlineData(20, true)]
    public void Created_input_of_a_nullable_value_type(int? value, bool expected)
    {
        var engine = new RuleEngine();

        Assert.Equal(expected, engine.EvaluateExpression<bool>("limit == null || limit > 10", RuleInput.Create("limit", value)));
        Assert.Equal(value == null ? typeof(int?) : null, RuleInput.Create("limit", value).DeclaredType);
    }

    [Fact]
    public void Result_formats_and_evaluates_over_inputs_globals_and_locals()
    {
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "W",
            GlobalParams = [new ScopedParam("half", "order.Total / 2")],
            Rules =
            [
                new Rule("Over", "order.Total > limit") { LocalParams = [new ScopedParam("limit", "1000m")], Message = "over" },
                new Rule("Under", "order.Total < limit") { LocalParams = [new ScopedParam("limit", "100m")] },
                new Rule { RuleName = "Group", Operator = "And", LocalParams = [new ScopedParam("limit", "7m")], Rules = [new Rule("Child", "limit > 1")] },
            ],
        }]);

        var result = engine.Evaluate("W", ("order", Order.Sample()));

        Assert.Equal("N1: 234.50 over 1000, half 617.3", result["Over"].Format("{order.Number}: {order.Total - limit:F2} over {limit}, half {half:F1}"));
        Assert.Equal(234.5m, result["Over"].Evaluate<decimal>("order.Total - limit"));
        Assert.Equal("over", result["Over"].Message);
        Assert.Equal(RuleStatus.Failed, result["Under"].Status);
        Assert.Equal("limit 100", result["Under"].Format("limit {limit}"));
        Assert.True(result["Under"].Evaluate<bool>("limit == 100"));
        Assert.Equal(8m, Assert.Single(result["Group"].Children).Evaluate<decimal>("limit + 1"));
    }

    [Fact]
    public void Result_compiles_an_expression_once_for_all_executions()
    {
        var rules = new RuleSet([new Rule("R", "n > min") { LocalParams = [new ScopedParam("min", "1")] }], Counting());
        (string, int) Ask(int n)
        {
            var result = rules.Evaluate(("n", n))["R"];
            return (result.Format("{n - min:D2}"), result.Evaluate<int>("n * min"));
        }

        Assert.Equal(("04", 5), Ask(5));
        var compiled = _compiled;

        Assert.Equal(("08", 9), Ask(9));
        Assert.Equal(compiled, _compiled);
    }

    [Fact]
    public void Result_reports_invalid_and_failing_expressions_as_an_action_context_does()
    {
        var result = new RuleSet([new Rule("R", "true")], Counting()).Evaluate(("order", new Order()))["R"];

        Assert.Throws<RuleExpressionException>(() => result.Evaluate<int>("order.Nope"));
        Assert.Throws<RuleExpressionException>(() => result.Format("{order.Nope}"));
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => result.Evaluate<bool>("Helpers.Fail()")).InnerException);
        Assert.IsType<InvalidOperationException>(Assert.Throws<RuleException>(() => result.Format("{Helpers.Fail()}")).InnerException);
        Assert.Null(result.OutputException);
    }

    [Theory]
    [InlineData("Skipped", RuleStatus.Skipped)]
    [InlineData("Faulted", RuleStatus.Faulted)]
    public void Result_of_a_rule_that_was_not_evaluated_does_not_evaluate_more(string name, RuleStatus status)
    {
        var result = new RuleSet([new Rule("Skipped", "true") { Guard = "n > 9" }, new Rule("Faulted", "1 / n > 0")]).Evaluate(("n", 0))[name];

        Assert.Equal(status, result.Status);
        var message = $"Rule `{name}` is {status}, so its params may not have been computed. Only a passed or failed result can evaluate expressions.";
        Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => result.Format("{n}")).Message);
        Assert.Equal(message, Assert.Throws<InvalidOperationException>(() => result.Evaluate<int>("n")).Message);
    }

    [Fact]
    public async Task Failure_action_of_a_faulted_rule_can_still_evaluate()
    {
        var options = new RuleEngineOptions().AddAction("Note", context => context.Format("n is {n}") + context.Evaluate<int>("n + 1"));
        var rules = new RuleSet([new Rule("R", "1 / n > 0") { Actions = new() { OnFailure = new() { Name = "Note" } } }], options);

        var result = (await rules.ExecuteAsync(("n", 0)))["R"];

        Assert.Equal((RuleStatus.Faulted, "n is 01"), (result.Status, result.Output));
    }
}
