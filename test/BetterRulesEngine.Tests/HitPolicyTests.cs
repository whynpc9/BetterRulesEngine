namespace BetterRulesEngine.Tests;

/// <summary>Workflows and rule sets that stop at the first hit.</summary>
public class HitPolicyTests
{
    private const string Fault = "10 / (order.Quantity - order.Quantity) > 0";

    private static string[] Names(IEnumerable<RuleResult> results) => results.Select(r => r.RuleName).ToArray();

    private static WorkflowResult Run(HitPolicy policy, params Rule[] rules) =>
        new RuleSet(rules, null, policy).Evaluate(("order", Order.Sample()));

    private static Rule Group(string op, params string[] conditions) =>
        new() { RuleName = "Group", Operator = op, Rules = conditions.Select((c, i) => new Rule("C" + i, c)).ToArray() };

    [Theory]
    [InlineData(HitPolicy.Collect, new[] { "A", "B", "C" })]
    [InlineData(HitPolicy.First, new[] { "A", "B" })]
    [InlineData(HitPolicy.FirstPassed, new[] { "A", "B" })]
    public void Stops_at_the_first_rule_that_passes(HitPolicy policy, string[] evaluated)
    {
        var results = Run(policy, new Rule("A", "false"), new Rule("B", "true") { Output = "\"hub\"" }, new Rule("C", "true"));
        Assert.Equal(evaluated, Names(results));
        Assert.Equal("hub", results.FirstPassed.Output);
    }

    [Fact]
    public void Collect_is_the_default()
    {
        Rule[] rules = [new Rule("A", "true"), new Rule("B", "true")];
        Assert.Equal(2, new RuleSet(rules).Evaluate().Count);
        Assert.Equal(2, new RuleEngine([new Workflow { WorkflowName = "W", Rules = rules }]).Evaluate("W").Count);
    }

    [Fact]
    public void Only_First_stops_at_a_fault()
    {
        Rule[] rules = [new Rule("Broken", Fault), new Rule("Standard", "true"), new Rule("Later", "true")];

        var first = Run(HitPolicy.First, rules);
        Assert.Equal(["Broken"], Names(first));
        Assert.Null(first.FirstPassed);
        Assert.Throws<AggregateException>(first.ThrowIfErrors);

        var firstPassed = Run(HitPolicy.FirstPassed, rules);
        Assert.Equal(["Broken", "Standard"], Names(firstPassed));
        Assert.Equal("Standard", firstPassed.FirstPassed.RuleName);
        Assert.Equal("Broken", Assert.Single(firstPassed.Errors).Result.RuleName);
    }

    [Theory]
    [InlineData("And", new[] { "true", Fault }, true)]
    [InlineData("And", new[] { Fault, "true" }, true)]
    [InlineData("And", new[] { Fault, "false" }, false)] // it fails, whatever the first child would have given
    [InlineData("And", new[] { "true", "false" }, false)]
    [InlineData("Or", new[] { "false", Fault }, true)]
    [InlineData("Or", new[] { Fault, "false" }, true)]
    [InlineData("Or", new[] { "false", "false" }, false)]
    public void First_stops_at_a_group_that_a_fault_leaves_undecided(string op, string[] children, bool stops)
    {
        Rule[] rules = [Group(op, children), new Rule("Standard", "true")];
        Assert.Equal(stops ? 1 : 2, Run(HitPolicy.First, rules).Count);
        Assert.Equal(2, Run(HitPolicy.FirstPassed, rules).Count);
    }

    [Fact]
    public void A_fault_in_a_nested_group_counts_and_skipped_rules_do_not()
    {
        var nested = new Rule { RuleName = "Outer", Operator = "And", Rules = [new Rule("T", "true"), Group("Or", "false", Fault)] };
        Assert.Single(Run(HitPolicy.First, nested, new Rule("Standard", "true")));
        Assert.Equal(2, Run(HitPolicy.First, new Rule("Skipped", Fault) { Guard = "false" }, new Rule("Standard", "true")).Count);
    }

    [Fact]
    public async Task A_fault_below_many_groups_is_found_in_one_pass()
    {
        var rule = new Rule("Broken", Fault);
        for (var i = 0; i < 40; i++) rule = new Rule { RuleName = "G" + i, Operator = "And", Rules = [rule] };
        var run = Task.Run(() => Run(HitPolicy.First, rule, new Rule("Standard", "true")));
        Assert.True(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))) == run, "The time doubles with each level.");
        Assert.Single(await run);
    }

    [Theory]
    [InlineData(NestedRuleExecutionMode.All, 2)]
    [InlineData(NestedRuleExecutionMode.Performance, 1)] // the second child, which decides the group, is not evaluated
    public void Children_that_are_not_evaluated_leave_a_group_undecided(NestedRuleExecutionMode mode, int count)
    {
        var rules = new RuleSet([Group("And", Fault, "false"), new Rule("Standard", "true")],
            new RuleEngineOptions { NestedRuleExecutionMode = mode }, HitPolicy.First);
        Assert.Equal(count, rules.Evaluate(("order", Order.Sample())).Count);
    }

    [Fact]
    public void A_group_whose_children_are_all_disabled_does_not_stop_First()
    {
        var group = new Rule { RuleName = "Group", Operator = "And", Rules = [new Rule("C", "true") { Enabled = false }] };
        Assert.Equal(2, Run(HitPolicy.First, group, new Rule("Standard", "true")).Count);
    }

    [Fact]
    public void A_failed_message_does_not_make_it_go_on()
    {
        var results = Run(HitPolicy.FirstPassed, new Rule("A", "true") { Message = "{order.Nope}" }, new Rule("B", "true"));
        Assert.NotNull(Assert.Single(results).OutputException);
    }

    [Fact]
    public async Task Only_the_actions_of_evaluated_rules_run()
    {
        var ran = new List<string>();
        var options = new RuleEngineOptions().AddAction("Log", c => { ran.Add(c.Result.RuleName); return null; });
        Rule Logged(string name, string condition) => new(name, condition)
        {
            Actions = new() { OnSuccess = new() { Name = "Log" }, OnFailure = new() { Name = "Log" } },
        };
        await new RuleSet([Logged("A", "false"), Logged("B", "true"), Logged("C", "true")], options, HitPolicy.First).ExecuteAsync();
        Assert.Equal(["A", "B"], ran);
    }

    [Fact]
    public void Injected_rules_come_last_and_follow_the_policy_of_the_workflow_that_is_run()
    {
        var engine = RuleEngine.FromJson("""
            [{ "WorkflowName": "Main", "HitPolicy": "First", "WorkflowsToInject": ["Shared"], "Rules": [{ "RuleName": "Own", "Expression": "n > 1" }] },
             { "WorkflowName": "Shared", "Rules": [{ "RuleName": "S1", "Expression": "true" }, { "RuleName": "S2", "Expression": "true" }] },
             { "WorkflowName": "All", "WorkflowsToInject": ["Main"] }]
            """);
        Assert.Equal(["Own"], Names(engine.Evaluate("Main", ("n", 2))));
        Assert.Equal(["Own", "S1"], Names(engine.Evaluate("Main", ("n", 1))));
        Assert.Equal(2, engine.Evaluate("Shared", ("n", 1)).Count);
        Assert.Equal(3, engine.Evaluate("All", ("n", 2)).Count);

        engine.AddWorkflow(new Workflow { WorkflowName = "Other", Rules = [new Rule("R", "true")] }); // makes the plans anew
        Assert.Equal(["Own"], Names(engine.Evaluate("Main", ("n", 2))));
    }

    [Fact]
    public void Unsupported_policies_are_rejected()
    {
        Assert.Contains("HitPolicy `7` is not supported", Assert.Throws<WorkflowValidationException>(() => new RuleSet([new Rule("R", "true")], null, (HitPolicy)7)).Message);
        var table = new DecisionTable { HitPolicy = HitPolicy.FirstPassed, Rows = [new DecisionRow()] };
        Assert.Contains("use First, Collect or Unique", Assert.Throws<WorkflowValidationException>(() => table.Evaluate()).Message);
        table.HitPolicy = HitPolicy.First;
        Assert.Contains("use Collect, First or FirstPassed", Assert.Throws<WorkflowValidationException>(() => new RuleSet([new Rule("R", "true")], null, HitPolicy.Unique)).Message);
        Assert.Contains("HitPolicy must be set on the DecisionTable", Assert.Throws<WorkflowValidationException>(() =>
            new RuleEngine([new Workflow { WorkflowName = "W", HitPolicy = HitPolicy.First, DecisionTable = table }])).Message);
    }
}
