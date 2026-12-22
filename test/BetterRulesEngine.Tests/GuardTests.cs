using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

/// <summary>Which local params run before a rule's guard, and which only once it has passed.</summary>
public class GuardTests
{
    public static class Probe
    {
        [ThreadStatic] public static List<string> Calls;
        public static int Note(string name, int value)
        {
            (Calls ??= []).Add(name);
            return value;
        }

        public static string NoteNull(string name)
        {
            Note(name, 0);
            return null;
        }
    }

    private static RuleEngineOptions Options(bool explain = true) =>
        new RuleEngineOptions { ExplainErrors = explain }.AddTypes(Helpers.Types).AddTypes(typeof(Probe));

    private static RuleSet Set(Rule rule, bool explain = true) => new([rule], Options(explain));

    private static RuleResult Run(Rule rule, Order order = null, bool explain = true)
    {
        Probe.Calls = [];
        return Set(rule, explain).Evaluate(("order", order ?? Order.Sample()))[0];
    }

    private static Order Empty()
    {
        var order = Order.Sample();
        order.Lines = [];
        return order;
    }

    [Fact]
    public void A_guard_protects_the_params_it_does_not_use()
    {
        var rule = new Rule("HighAverage", "average > 100m")
        {
            Guard = "order.Lines != null && order.Lines.Count > 0",
            LocalParams = [new("average", "order.Total / order.Lines.Count")],
            Message = "Average {average:F2}",
        };

        Assert.Equal("Average 308.63", Run(rule).Message);
        foreach (var lines in new[] { null, new List<OrderLine>() })
        {
            var order = Order.Sample();
            order.Lines = lines;
            var result = Run(rule, order);
            Assert.Equal((RuleStatus.Skipped, null), (result.Status, result.Exception));
            Assert.Null(result.Inputs["average"]);
            Assert.Same(order, result.Inputs["order"]);
        }
    }

    [Fact]
    public void A_guard_can_use_params()
    {
        var rule = new Rule("Minimum", "order.Total >= minimum * 2")
        {
            LocalParams = [new("minimum", "order.OnHold ? 5000m : 500m")],
            Guard = "minimum > 0 && order.Total >= minimum",
        };
        var held = Order.Sample();
        held.OnHold = true;

        Assert.Equal(RuleStatus.Passed, Run(rule).Status);
        var skipped = Run(rule, held);
        Assert.Equal(RuleStatus.Skipped, skipped.Status);
        Assert.Equal(5000m, skipped.Inputs["minimum"]);
    }

    private static Rule Staged(string guard) => new("R", "a + b + c + d + e == 15")
    {
        Guard = guard,
        LocalParams =
        [
            new("a", "Probe.Note(\"a\", 1)"), new("b", "Probe.Note(\"b\", 2)"), new("c", "Probe.Note(\"c\", b + 1)"),
            new("d", "Probe.Note(\"d\", a + 3)"), new("e", "Probe.Note(\"e\", c + 2)"),
        ],
    };

    [Theory]
    [InlineData("order.Quantity > 0", "", "abcde")]
    [InlineData("e > 0", "bce", "ad")] // e uses c, which uses b
    [InlineData("order.Lines.Any(l => l.Position == d)", "ad", "bce")]
    [InlineData("e > 0 && d > 0", "abcde", "")]
    [InlineData("\"a\" != \"b\"", "", "abcde")]
    public void Each_param_runs_once_and_in_order_within_its_stage(string guard, string before, string after)
    {
        Assert.Equal(RuleStatus.Passed, Run(Staged(guard)).Status);
        Assert.Equal(before + after, string.Concat(Probe.Calls));

        var skipped = Run(Staged($"({guard}) && order.Quantity < 0"));
        Assert.Equal(RuleStatus.Skipped, skipped.Status);
        Assert.Equal(before, string.Concat(Probe.Calls));
        foreach (var name in new[] { "a", "b", "c", "d", "e" }) Assert.Equal(before.Contains(name), skipped.Inputs[name] != null);
    }

    [Fact]
    public void Without_a_guard_all_params_run_in_order()
    {
        Assert.Equal(RuleStatus.Passed, Run(Staged(null)).Status);
        Assert.Equal("abcde", string.Concat(Probe.Calls));
    }

    [Fact]
    public void Params_that_hide_a_name_are_told_apart()
    {
        // The guard means the second x. That uses the first one, which uses the input of the same name.
        var rule = new Rule("R", "x + y == 31")
        {
            Guard = "x > 0",
            LocalParams = [new("x", "Probe.Note(\"x1\", x + 10)"), new("y", "Probe.Note(\"y\", x)"), new("x", "Probe.Note(\"x2\", x + 5)")],
        };
        Probe.Calls = [];
        var result = Set(rule).Evaluate(("x", 0))[0];
        Assert.Equal(["x1", "x2", "y"], Probe.Calls);
        Assert.Equal((15, 10), ((int)result.Inputs["x"], (int)result.Inputs["y"]));

        // The guard needs y, computed from the first x, but not the second x.
        rule.Guard = "y < 0";
        Probe.Calls = [];
        result = Set(rule).Evaluate(("x", 0))[0];
        Assert.Equal(RuleStatus.Skipped, result.Status);
        Assert.Equal(["x1", "y"], Probe.Calls);
        Assert.Null(result.Inputs["x"]); // the second one, not the input it hides
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Names_that_differ_in_case_are_the_same_only_if_the_options_say_so(bool caseSensitive)
    {
        var options = Options();
        options.CaseSensitive = caseSensitive;
        var rule = new Rule("R", "true") { Guard = "LIMIT > 5", LocalParams = [new("limit", "order.Nope")] };

        var result = new RuleSet([rule], options).Evaluate(("order", Order.Sample()), ("LIMIT", 1))[0];

        Assert.Equal(caseSensitive ? RuleStatus.Skipped : RuleStatus.Faulted, result.Status);
    }

    [Fact]
    public void An_invalid_param_the_guard_does_not_use_only_matters_once_the_guard_passes()
    {
        var rule = new Rule("R", "true") { Guard = "size > 100", LocalParams = [new("size", "order.Quantity"), new("bad", "order.Nope"), new("next", "1")] };
        Assert.Equal(RuleStatus.Skipped, Run(rule).Status);
        Assert.Contains("in ScopedParam: bad", Assert.Single(Set(rule).Validate(RuleInput.Of("order", Order.Sample()))).Message);

        rule.Guard = "size > 1";
        var result = Run(rule);
        Assert.Equal(RuleStatus.Faulted, result.Status);
        Assert.Contains("in ScopedParam: bad", result.Exception.Message);
    }

    [Theory]
    [InlineData("bad > 1")]
    [InlineData("next > 1")] // valid, but comes after the invalid one
    [InlineData("order.Lines.Any(l => l.Position > next)")]
    [InlineData("bad == null")]
    [InlineData("limit > 100")] // must not fall back to the input that the param hides
    public void A_guard_that_uses_an_invalid_param_reports_that_param(string guard)
    {
        var rule = new Rule("R", "true") { Guard = guard, LocalParams = [new("bad", "order.Nope"), new("next", "1"), new("limit", "2")] };
        var result = Set(rule).Evaluate(("order", Order.Sample()), ("limit", 1))[0];

        Assert.Equal(RuleStatus.Faulted, result.Status);
        Assert.Contains("in ScopedParam: bad", result.Exception.Message);
        Assert.Equal("order.Nope", Assert.IsType<RuleException>(result.Exception).Expression);
        Assert.Contains("in ScopedParam: bad", Assert.Single(Set(rule).Validate(RuleInput.Of("order", Order.Sample()), ("limit", 1))).Message);
    }

    [Fact]
    public void An_invalid_guard_is_reported_as_such()
    {
        var error = Assert.IsType<RuleException>(Run(new Rule("R", "true") { Guard = "order.Nope", LocalParams = [new("a", "Probe.Note(\"a\", 1)")] }).Exception);
        Assert.Equal("order.Nope", error.Expression);
        Assert.Empty(Probe.Calls);
    }

    [Theory]
    [InlineData("size > 0", true)] // the guard needs the param that fails
    [InlineData("size > 0", false)]
    [InlineData("first > 0", true)] // it fails after the guard
    [InlineData("first > 0", false)]
    [InlineData("order.Quantity > 0", true)]
    public void The_param_that_failed_is_named_in_either_stage(string guard, bool explain)
    {
        var order = Order.Sample();
        order.Number = null;
        var rule = new Rule("R", "true")
        {
            Guard = guard,
            LocalParams = [new("first", "Probe.Note(\"first\", 1)"), new("nothing", "Probe.NoteNull(\"nothing\")"), new("size", "order.Number.Length"), new("last", "Probe.Note(\"last\", 1)")],
        };
        var result = Run(rule, order, explain);

        Assert.Equal(RuleStatus.Faulted, result.Status);
        var error = Assert.IsType<RuleException>(result.Exception);
        Assert.IsType<NullReferenceException>(error.InnerException);
        Assert.StartsWith("Error while executing scoped params for rule `R` - ", error.Message);
        if (explain)
        {
            Assert.Equal("Error while executing scoped params for rule `R` - param `size`: `order.Number` is null, so `.Length` cannot be read.", error.Message);
            Assert.Equal("order.Number.Length", error.Expression);
        }

        Assert.Equal(guard == "size > 0" ? [] : new[] { "first", "nothing" }, Probe.Calls); // each once, also the null one
    }

    [Fact]
    public void A_param_that_was_null_before_the_guard_is_not_run_again_to_explain_one_after_it()
    {
        var order = Order.Sample();
        order.Number = null;
        var rule = new Rule("R", "true") { Guard = "nothing == null", LocalParams = [new("size", "order.Number.Length"), new("nothing", "Probe.NoteNull(\"nothing\")")] };

        Assert.Contains("param `size`: `order.Number` is null", Run(rule, order).Exception.Message);
        Assert.Equal(["nothing"], Probe.Calls);
    }

    [Fact]
    public void A_guard_that_fails_is_explained_and_protects_the_other_params()
    {
        var order = Order.Sample();
        order.Number = null;
        var result = Run(new Rule("R", "true") { Guard = "order.Number.Length > a", LocalParams = [new("a", "Probe.Note(\"a\", 1)"), new("b", "Probe.Note(\"b\", 1)")] }, order);

        Assert.Equal("Error while executing rule : R - `order.Number` is null, so `.Length` cannot be read.", result.Exception.Message);
        Assert.Equal(["a"], Probe.Calls);
    }

    [Theory]
    [InlineData("size > 0")]
    [InlineData("order.Quantity > 0")]
    public void ThrowOnError_throws_the_error_once(string guard)
    {
        var options = Options();
        options.ThrowOnError = true;
        var order = Order.Sample();
        order.Number = null;
        var rules = new RuleSet([new Rule("R", "true") { Guard = guard, LocalParams = [new("size", "order.Number.Length")] }], options);

        var error = Assert.Throws<RuleException>(() => rules.Evaluate(("order", order)));
        Assert.IsType<NullReferenceException>(error.InnerException);
    }

    [Fact]
    public void A_group_and_its_children_stage_their_params_too()
    {
        var group = new Rule
        {
            RuleName = "Group", Operator = "And", Guard = "count > 0",
            LocalParams = [new("average", "Probe.Note(\"average\", order.Quantity / order.Lines.Count)"), new("count", "Probe.Note(\"count\", order.Lines.Count)")],
            Rules =
            [
                new Rule("Average", "average == 10"),
                new Rule("Guarded", "share == 2") { Guard = "average > 5", LocalParams = [new("share", "Probe.Note(\"share\", average / 5)")] },
                new Rule("Other", "true") { Guard = "average > 50", LocalParams = [new("never", "Probe.Note(\"never\", 1 / (average - 10))")] },
            ],
        };

        var result = Run(group);
        Assert.Equal([RuleStatus.Passed, RuleStatus.Passed, RuleStatus.Skipped], result.Children.Select(c => c.Status));
        Assert.Equal(["count", "average", "share"], Probe.Calls);

        result = Run(group, Empty());
        Assert.Equal(RuleStatus.Skipped, result.Status);
        Assert.Empty(result.Children);
        Assert.Equal(["count"], Probe.Calls);
    }

    [Fact]
    public async Task The_failure_action_of_a_skipped_rule_sees_only_the_params_that_ran()
    {
        Rule Skipped(string name, string output) => new(name, "true")
        {
            Guard = "count > 100", LocalParams = [new("count", "order.Lines.Count"), new("total", "order.Total")],
            Actions = new() { OnFailure = new() { Name = "OutputExpression", Context = new() { ["expression"] = output } } },
        };
        var results = await new RuleSet([Skipped("Used", "count * 2"), Skipped("Unused", "total * 2")], Options()).ExecuteAsync(("order", Order.Sample()));

        Assert.All(results, r => Assert.Equal(RuleStatus.Skipped, r.Status));
        Assert.Equal(8, results["Used"].Output);
        Assert.Contains("`total` is null", results["Unused"].OutputException.Message);
    }

    [Fact]
    public void References_include_the_params_of_both_stages()
    {
        var rule = new Rule("R", "a > b") { Guard = "b > 0", LocalParams = [new("a", "order.Total"), new("b", "order.Quantity")] };
        var references = Assert.Single(Set(rule).GetRuleReferences(RuleInput.Of("order", Order.Sample())));
        Assert.Empty(references.Errors);
        Assert.Equal(["order.Quantity", "order.Total"], references.Members.OrderBy(m => m));
    }

    [Fact]
    public void Several_threads_can_run_and_validate_the_same_rule()
    {
        var rules = Set(new Rule("R", "average > 1") { Guard = "count > 0", LocalParams = [new("average", "order.Quantity / count"), new("count", "order.Lines.Count")] });
        // `average` uses `count` before it is defined, so it is the one that is invalid.
        Parallel.For(0, 100, _ => Assert.Contains("in ScopedParam: average", rules.Evaluate(("order", Order.Sample()))[0].Exception.Message));

        rules = Set(new Rule("R", "average > 1") { Guard = "count > 0", LocalParams = [new("count", "order.Lines.Count"), new("average", "order.Quantity / count")] });
        Parallel.For(0, 200, i =>
        {
            if (i % 4 == 0) Assert.Empty(rules.Validate(RuleInput.Of("order", Order.Sample())));
            Assert.Equal(i % 2 == 0 ? RuleStatus.Passed : RuleStatus.Skipped, rules.Evaluate(("order", i % 2 == 0 ? Order.Sample() : Empty()))[0].Status);
        });
    }
}
