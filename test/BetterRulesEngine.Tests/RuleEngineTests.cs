using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Text.Json;

namespace BetterRulesEngine.Tests;

public class RuleEngineTests
{
    private static RuleEngine Engine(params Rule[] rules) =>
        new([new Workflow { WorkflowName = "W", Rules = rules }], ReferenceEngine.Options());

    [Fact]
    public void Tuple_inputs_and_result_navigation()
    {
        var engine = Engine(
            new Rule { RuleName = "Bulk", Expression = "order.Quantity >= limit" },
            new Rule { RuleName = "Large", Expression = "order.Total > 1000000", ErrorMessage = "total is $(order.Total), code $(order.Attributes.k)" });

        var result = engine.Evaluate("W", ("order", Order.Sample()), ("limit", 18));

        Assert.True(result["Bulk"].IsSuccess);
        Assert.Equal("Bulk", result.FirstPassed.RuleName);
        Assert.True(result.AnyPassed && !result.AllPassed);
        Assert.Equal("total is 1234.5, code v", Assert.Single(result.Failed).ErrorMessage);
        Assert.Same(result, result.ThrowIfErrors());
        Assert.Throws<KeyNotFoundException>(() => result["Nope"]);
    }

    /// <summary>CVE-2026-144615: before System.Linq.Dynamic.Core 1.8.0, these ran and changed the caller's data.</summary>
    [Theory]
    [InlineData("tags.Remove(\"a\")")]
#if !NETFRAMEWORK // which does not have these methods
    [InlineData("tags.TryAdd(\"b\", 1)")]
    [InlineData("tags.EnsureCapacity(100) > 0")]
#endif
    public void Expressions_cannot_change_a_dictionary(string expression)
    {
        var tags = new Dictionary<string, int> { ["a"] = 1 };
        var engine = new RuleEngine();

        var error = Assert.Throws<RuleExpressionException>(() => engine.EvaluateExpression<bool>(expression, ("tags", tags)));

        Assert.Contains("not accessible", error.Message);
        Assert.Equal(["a"], tags.Keys);
        Assert.True(engine.EvaluateExpression<bool>("tags.ContainsKey(\"a\") && tags[\"a\"] == 1", ("tags", tags)));
    }

    [Fact]
    public void Deep_nesting_is_an_error_but_long_conditions_are_fine()
    {
        var engine = new RuleEngine();
        var nested = new string('(', 200) + "x > 1" + new string(')', 200);

        Assert.True(engine.EvaluateExpression<bool>(string.Join(" && ", Enumerable.Repeat("x > 1", 1000)), ("x", 5)));
        Assert.Throws<RuleExpressionException>(() => engine.EvaluateExpression<bool>(nested, ("x", 5)));
    }

    [Fact]
    public async Task Errors_are_separate_from_failures_and_collected_at_any_depth()
    {
        var engine = Engine(
            new Rule { RuleName = "P", Operator = "or", Rules = [new Rule { RuleName = "C", Expression = "Helpers.Fail()" }, new Rule { RuleName = "D", Expression = "true" }] },
            new Rule { RuleName = "A", Expression = "true", Actions = new() { OnSuccess = new() { Name = "Template", Context = new() { ["template"] = "{x.Y}" } } } });

        var result = await engine.ExecuteAsync("W");

        Assert.True(result.AllPassed);
        Assert.Equal(["C", "A"], result.Errors.Select(e => e.Result.RuleName));
        Assert.Equal([false, true], result.Errors.Select(e => e.IsOutputError));
        Assert.Contains("boom", Assert.Throws<AggregateException>(() => result.ThrowIfErrors()).Message);
    }

    [Fact]
    public void Rule_set_with_guard_message_and_output()
    {
        var rules = new RuleSet(
        [
            new Rule("Unsent", "order.Lines.Any(i => i.Position > min)")
            {
                Guard = "order.Lines != null", LocalParams = [new ScopedParam("min", "3")],
                Message = "{order.Number}: {order.Lines.Count(i => i.Position > min)} after {min}, {order.Total:F1}", Output = "order.Total * 2",
            },
            new Rule("Any", "order.Quantity > 0"),
            new Rule("No", "order.Quantity < 0") { Message = "{order.Nope}", ErrorMessage = "quantity $(order.Quantity)" },
            new Rule("BadMessage", "true") { Message = "{order.Nope}" },
            new Rule { RuleName = "Group", Operator = "And", Guard = "order.OnHold", Rules = [new Rule("C", "true")], Message = "never", ErrorMessage = "never" },
        ]);

        var result = rules.Evaluate(("order", Order.Sample()));
        Assert.Equal("N1: 1 after 3, 1234.5", result["Unsent"].Message);
        Assert.Equal(2469.0m, result["Unsent"].Output);
        Assert.True(result["Any"].IsSuccess && result["Any"].Message == null);
        Assert.Equal("quantity 40", result["No"].ErrorMessage);
        Assert.Null(result["No"].Message);
        Assert.Equal(RuleStatus.Skipped, result["Group"].Status);
        Assert.Null(result["Group"].ErrorMessage);
        Assert.Empty(result["Group"].Children);
        Assert.Equal(["No"], result.Failed.Select(r => r.RuleName));

        var error = Assert.Single(result.Errors);
        Assert.True(error.IsOutputError && error.Result.RuleName == "BadMessage" && error.Result.IsSuccess);

        var empty = Order.Sample();
        empty.Lines = null;
        Assert.Equal(RuleStatus.Skipped, rules.Evaluate(("order", empty))["Unsent"].Status);
        Assert.Empty(new RuleSet([]).Evaluate(("order", empty)).ThrowIfErrors());
        Assert.Throws<WorkflowValidationException>(() => new RuleSet([new Rule("R", "true") { Output = "1", Actions = new() { OnSuccess = new() { Name = "OutputExpression" } } }]));
    }

    [Fact]
    public void Guard_message_and_output_work_in_json()
    {
        var engine = RuleEngine.FromJson("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Guard": "n > 0", "Expression": "n < 9", "Message": "got {n:D3}", "Output": "n + 1" }] }""");
        var result = engine.Evaluate("W", ("n", 7))[0];
        Assert.Equal(("got 007", 8), (result.Message, (int)result.Output));
    }

    [Fact]
    public void Message_and_output_follow_the_types_of_untyped_values_and_changes_to_the_rule()
    {
        var rule = new Rule("R", "true") { Message = "{x.Length}", Output = "x.Length" };
        var rules = new RuleSet([rule]);
        RuleResult Run(object x) => rules.Evaluate(("x", x), ("untyped", null))[0];

        Assert.Equal(("2", 2), (Run("ab").Message, (int)Run("ab").Output));
        Assert.Equal(("3", 3), (Run(new int[3]).Message, (int)Run(new int[3]).Output));
        Assert.NotNull(Run(1).OutputException);

        rule.Message = "now {x}";
        rule.Output = "x + x";
        Assert.Equal(("now ab", "abab"), (Run("ab").Message, (string)Run("ab").Output));
    }

    [Fact]
    public void ThrowOnError_throws()
    {
        var options = ReferenceEngine.Options();
        options.ThrowOnError = true;
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new Rule { RuleName = "R", Expression = "nope" }] }], options);
        Assert.Equal("R", Assert.Throws<RuleException>(() => engine.Evaluate("W")).RuleName);
    }

    [Fact]
    public void Invalid_definitions_are_rejected_with_every_problem_and_change_nothing()
    {
        var engine = Engine(new Rule { RuleName = "Ok", Expression = "true" });
        var error = Assert.Throws<WorkflowValidationException>(() => engine.AddWorkflow(
            new Workflow { WorkflowName = "Fine", Rules = [new Rule { RuleName = "A", Expression = "true" }] },
            new Workflow
            {
                WorkflowName = "Bad",
                Rules =
                [
                    new Rule { RuleName = "A" }, new Rule { RuleName = "A", Expression = "true" },
                    new Rule { RuleName = "B", Operator = "Xor", Rules = [new Rule { Expression = "true" }] },
                    new Rule { RuleName = "C", Operator = "And" }, new Rule { RuleName = "D", Expression = "true", RuleExpressionType = "Python" },
                    new Rule { RuleName = "E", Expression = "true", Actions = new() { OnSuccess = new() { Name = "Nope" } } },
                ],
            }));
        Assert.Equal(7, error.Errors.Count);
        Assert.Equal(["W"], engine.WorkflowNames);
        Assert.Throws<WorkflowValidationException>(() => engine.AddWorkflow(new Workflow { WorkflowName = "W", Rules = [new Rule { RuleName = "A", Expression = "true" }] }));
        Assert.Throws<ArgumentException>(() => engine.Evaluate("Missing"));
        Assert.Throws<ArgumentException>(() => engine.Evaluate("W", ("a", 1), ("a", 2)));
    }

    [Fact]
    public void Disabled_rules_are_not_checked()
    {
        var rules = new RuleSet([
            new Rule("A", "true"), new Rule { RuleName = "A", Enabled = false }, new Rule { Operator = "Xor", Enabled = false },
            new Rule { RuleName = "G", Operator = "And", Rules = [new Rule("C", "true"), new Rule { RuleName = "D", Enabled = false }] }]);
        Assert.Equal(["A", "G"], rules.Evaluate().Passed.Select(r => r.RuleName));
    }

    [Fact]
    public void Updating_an_injected_workflow_takes_effect()
    {
        Workflow Shared(string expression) => new() { WorkflowName = "Shared", Rules = [new Rule { RuleName = "S", Expression = expression }] };
        var engine = new RuleEngine([new Workflow { WorkflowName = "Main", WorkflowsToInject = ["Shared"] }, Shared("true")]);
        Assert.True(engine.Evaluate("Main").AllPassed);
        engine.AddOrUpdateWorkflow(Shared("false"));
        Assert.False(engine.Evaluate("Main").AllPassed);
        engine.RemoveWorkflow("Shared");
        Assert.Throws<WorkflowValidationException>(() => engine.Evaluate("Main"));

        engine.AddWorkflow(new Workflow { WorkflowName = "Shared", WorkflowsToInject = ["Main"] });
        Assert.Contains("injects itself", Assert.Throws<WorkflowValidationException>(() => engine.Evaluate("Main")).Message);
    }

    [Fact]
    public async Task Rules_that_trigger_each_other_report_an_error()
    {
        Rule Chain(string name, string next) => new()
        {
            RuleName = name, Expression = "true",
            Actions = new() { OnSuccess = new() { Name = "EvaluateRule", Context = new() { ["workflowName"] = "W", ["ruleName"] = next } } },
        };
        var result = await Engine(Chain("A", "B"), Chain("B", "A")).ExecuteAsync("W");
        Assert.Contains("trigger each other", result["A"].OutputException.Message);
    }

    [Fact]
    public void Validate_reports_every_invalid_expression_without_values()
    {
        var engine = Engine(
            new Rule { RuleName = "Good", Expression = "order.Quantity > 1", Message = "{order.ShippedAt:yyyy}" },
            new Rule { RuleName = "BadCondition", Expression = "order.Nope > 1" },
            new Rule("BadTemplate", "true") { Message = "{order.Quantity} {order.Oops}" },
            new Rule("BadGuard", "true") { Guard = "order.Zip" }, new Rule("BadOutput", "true") { Output = "order.Zap" },
            new Rule { RuleName = "BadLocal", Expression = "true", LocalParams = [new ScopedParam { Name = "p", Expression = "order." }] });

        var errors = engine.Validate("W", RuleInput.OfType("order", typeof(Order)));
        Assert.Equal(["BadCondition", "BadTemplate", "BadGuard", "BadOutput", "BadLocal"], errors.Select(e => e.RuleName));
        Assert.Equal("order.Oops", errors[1].Expression);
    }

    [Fact]
    public void Declared_types_make_nulls_usable()
    {
        var engine = Engine(new Rule { RuleName = "R", Expression = "order == null || order.OnHold" });
        Assert.True(engine.Evaluate("W", RuleInput.Of<Order>("order", null)).AllPassed);
        Assert.False(engine.Evaluate("W", RuleInput.Of("order", Order.Sample())).AllPassed);
        Assert.Equal(1, engine.EvaluateExpression<int>("xs.Count()", RuleInput.Of<IEnumerable<int>>("xs", new[] { 1 })));
    }

    public sealed class ScopeA { public sealed class Item { public int Sku { get; set; } } }
    public sealed class ScopeB { public sealed class Item { public int Sku { get; set; } } }

    [Fact]
    public void Types_of_the_same_name_do_not_collide()
    {
        var engine = Engine(new Rule { RuleName = "R", Expression = "x.Sku == 1" });
        Assert.True(engine.Evaluate("W", ("x", new ScopeA.Item { Sku = 1 })).AllPassed);
        Assert.True(engine.Evaluate("W", ("x", new ScopeB.Item { Sku = 1 })).AllPassed);
    }

    [Theory]
    [InlineData("{order.ShippedAt:yyyy-MM-dd HH:mm:ss}", "2024-03-09 13:05:07")]
    [InlineData("{\"no:\" + order.Quantity}", "no:40")]
    [InlineData("{order.Quantity > 18 ? \"a\" : \"b\"}", "a")]
    [InlineData("{order.Quantity > 18 ? order.Total : 0m:F2}", "1234.50")]
    [InlineData("{order.Deposit ?? 0m:F2}|{int?(order.Quantity):D4}", "200.00|0040")]
    [InlineData("{\"{x}\"} {} {open", "{x} {} {open")]
    [InlineData("{order.Quantity,5}", null)]
    [InlineData("{\n\"id\": {order.Quantity}}", "{\n\"id\": 40}")]
    public void Template_syntax(string template, string expected)
    {
        var engine = new RuleEngine();
        if (expected == null) Assert.Throws<RuleExpressionException>(() => engine.Format(template, ("order", Order.Sample())));
        else Assert.Equal(expected, engine.Format(template, ("order", Order.Sample())));
    }

    [Fact]
    public void Single_expressions()
    {
        var engine = new RuleEngine();
        Assert.True(engine.EvaluateExpression<bool>("a > b", ("a", 2), ("b", 1)));
        Assert.Equal(3m, engine.EvaluateExpression<decimal?>("a + b", ("a", 2m), ("b", 1m)));
        Assert.Null(engine.CheckExpression<bool>("a > 1", ("a", 1)));
        Assert.NotNull(engine.CheckExpression<bool>("a + 1", ("a", 1)));
        Assert.Throws<RuleExpressionException>(() => engine.EvaluateExpression<bool>("a >", ("a", 1)));
    }

    private sealed class PrefixLanguage : IExpressionLanguage
    {
        public Expression Parse(ExpressionSource source) => source.Text.Split(' ') is ["gt", var name, var number]
            ? Expression.GreaterThan(source.Parameters.Single(p => p.Name == name), Expression.Constant(int.Parse(number)))
            : throw new FormatException("expected: gt name number");
    }

    private sealed class JsonAdapter : IInputAdapter
    {
        public bool TryAdapt(object value, [NotNullWhen(true)] out object adapted)
        {
            adapted = value is JsonElement json ? json.Deserialize<Order>() : null;
            return adapted != null;
        }
    }

    private sealed class CountingAction : IRuleAction
    {
        public void Validate(ActionValidationContext context) { }

        public ValueTask<object> ExecuteAsync(ActionContext context) =>
            new(context.Arguments.Get<int>("by") + context.Evaluate<int>(context.Arguments.Get<string>("what")));
    }

    [Fact]
    public async Task Extension_points()
    {
        var compiled = 0;
        var options = new RuleEngineOptions { ExpressionCompiler = e => { compiled++; return e.Compile(); } }
            .AddLanguage("Prefix", new PrefixLanguage())
            .AddInputAdapter(new JsonAdapter())
            .AddAction("Add", new CountingAction())
            .AddAction("Name", c => c.Result.RuleName)
            .AddAsyncAction("Later", async c => { await Task.Yield(); return c.Result.Inputs["n"]; });
        ActionInfo Action(string name) => new() { Name = name, Context = JsonSerializer.Deserialize<Dictionary<string, object>>("""{ "By": 2, "What": "n * 2" }""") };
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [
            new Rule { RuleName = "Prefix", RuleExpressionType = "Prefix", Expression = "gt n 3", Actions = new() { OnSuccess = Action("Name") } },
            new Rule { RuleName = "Json", Expression = "order.Quantity == 7", Actions = new() { OnSuccess = Action("Add"), OnFailure = Action("Name") } },
            new Rule { RuleName = "Async", Expression = "false", Actions = new() { OnFailure = Action("Later") } }] }], options);

        var result = await engine.ExecuteAsync("W", ("n", 5), ("order", JsonDocument.Parse("""{ "Quantity": 7 }""").RootElement));
        result.ThrowIfErrors();
        Assert.Equal(["Prefix", 12, 5], result.Select(r => r.Output));

        var before = compiled;
        await engine.ExecuteAsync("W", ("n", 6), ("order", JsonDocument.Parse("""{ "Quantity": 7 }""").RootElement));
        Assert.True(before > 0 && before == compiled, "the second run must not compile anything");
    }

    [Fact]
    public async Task Cancellation_stops_actions()
    {
        using var source = new CancellationTokenSource();
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new Rule { RuleName = "R", Expression = "true", Actions = new() { OnSuccess = new() { Name = "Stop" } } }] }],
            new RuleEngineOptions().AddAction("Stop", c => { source.Cancel(); c.CancellationToken.ThrowIfCancellationRequested(); return null; }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await engine.ExecuteAsync("W", [], source.Token));
    }

    [Fact]
    public void Concurrent_cold_start_and_updates()
    {
        for (var round = 0; round < 20; round++)
        {
            Workflow Build() => new()
            {
                WorkflowName = "W", GlobalParams = [new ScopedParam { Name = "g", Expression = "n * 2" }],
                Rules = Enumerable.Range(0, 5).Select(i => new Rule
                {
                    RuleName = "R" + i, Operator = "And", LocalParams = i % 2 == 0 ? null : [new ScopedParam { Name = "l", Expression = "g + 1" }],
                    Rules = [new Rule { RuleName = "C", LocalParams = i % 2 == 0 ? [new ScopedParam { Name = "l", Expression = "g + 1" }] : null, Expression = "l == n * 2 + 1 && xs.Any(x => x == n)" }],
                }),
            };
            var engine = new RuleEngine([Build()]);
            Parallel.For(0, 64, i =>
            {
                if (i % 16 == 0) engine.AddOrUpdateWorkflow(Build());
                var result = engine.Evaluate("W", ("n", i), ("xs", new[] { i }));
                Assert.True(result.ThrowIfErrors().AllPassed);
                Assert.Equal(i * 2, result[0].Inputs["g"]);
            });
        }
    }
}
