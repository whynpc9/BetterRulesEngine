namespace BetterRulesEngine.Tests;

/// <summary>Rules whose definition is invalid and which are kept nevertheless.</summary>
public class InvalidRuleTests
{
    private static RuleEngineOptions Lenient() => new() { InvalidRules = InvalidRuleMode.Fault };

    [Fact]
    public void Invalid_rules_fault_and_the_others_work()
    {
        Rule[] invalid =
        [
            new Rule { RuleName = "Blank" }, new Rule("", "true"), new Rule("Good", "true"),
            new Rule { RuleName = "Xor", Operator = "Xor", Rules = [new Rule("C", "true")] },
            new Rule { RuleName = "NoRules", Operator = "And" },
            new Rule("Python", "true") { RuleExpressionType = "Python", LocalParams = [new ScopedParam("p", "1")] },
            new Rule("Action", "true") { Actions = new() { OnSuccess = new() { Name = "Nope" } } },
            new Rule { RuleName = "Blank", Operator = "Xor" },
        ];
        var rules = new RuleSet(new[] { new Rule("Good", "order.Quantity > 0") }.Concat(invalid).Append(new Rule("Last", "true")), Lenient());

        Assert.Equal(invalid, rules.LoadErrors.Select(e => e.Rule));
        Assert.Equal("Rule name `Good` is used more than once.", Assert.Single(rules.LoadErrors[2].Errors));
        Assert.Equal(3, rules.LoadErrors[^1].Errors.Count);
        Assert.Equal("Rule `<unnamed>` is invalid: RuleName is required.", rules.LoadErrors[1].ToString());

        var results = rules.Evaluate(("order", Order.Sample()));
        Assert.Equal(["Good", "Last"], results.Passed.Select(r => r.RuleName));
        Assert.Equal(invalid, results.Where(r => r.Status == RuleStatus.Faulted).Select(r => r.Rule));
        Assert.Equal("Rule `Blank` is invalid: Expression is required when Operator is not set.", results["Blank"].Exception.Message);
        Assert.True(results["Good"].IsSuccess);
        Assert.All(results, r => Assert.NotNull(r.Inputs));

        var order = RuleInput.OfType("order", typeof(Order));
        Assert.Equal(invalid.Length, rules.Validate(order).Count);
        Assert.Equal(invalid.Length, rules.GetRuleReferences(order).Sum(r => r.Errors.Count));
    }

    [Fact]
    public void Throwing_is_the_default()
    {
        Assert.Throws<WorkflowValidationException>(() => new RuleSet([new Rule("A", "true"), new Rule { RuleName = "B" }]));
        Assert.Empty(new RuleSet([new Rule("A", "nope >")]).LoadErrors); // an invalid expression is no problem of the definition
        Assert.Empty(new RuleSet([], Lenient()).LoadErrors);
    }

    [Fact]
    public void An_invalid_child_faults_only_itself()
    {
        var child = new Rule { RuleName = "Bad" };
        Rule Group(string name, string op) => new() { RuleName = name, Operator = op, Rules = [new Rule("Ok", "true"), child] };
        var rules = new RuleSet([Group("Or", "Or"), Group("And", "And")], Lenient());

        Assert.Equal([child, child], rules.LoadErrors.Select(e => e.Rule));
        var results = rules.Evaluate();
        Assert.Equal([RuleStatus.Passed, RuleStatus.Failed], results.Select(r => r.Status));
        Assert.Equal(RuleStatus.Faulted, results["And"].Children[1].Status);
    }

    [Fact]
    public void Problems_below_an_invalid_group_are_listed_too()
    {
        var child = new Rule { RuleName = "Child" };
        var group = new Rule { RuleName = "Group", Operator = "Xor", Rules = [child] };
        var rules = new RuleSet([group], Lenient());
        Assert.Equal([group, child], rules.LoadErrors.Select(e => e.Rule));
        Assert.Empty(rules.Evaluate()[0].Children);
    }

    [Theory]
    [InlineData(HitPolicy.First, null)]
    [InlineData(HitPolicy.FirstPassed, "Standard")]
    public void An_invalid_rule_stops_First(HitPolicy policy, string hit)
    {
        var rules = new RuleSet([new Rule { RuleName = "Hazmat" }, new Rule("Standard", "true")], Lenient(), policy);
        var results = rules.Evaluate();
        Assert.Equal(hit, results.FirstPassed?.RuleName);
        Assert.Equal("Hazmat", Assert.Single(results.Errors).Result.RuleName);
    }

    [Fact]
    public void ThrowOnError_throws_for_an_invalid_rule()
    {
        var options = Lenient();
        options.ThrowOnError = true;
        var rules = new RuleSet([new Rule { RuleName = "Bad" }], options);
        Assert.Equal("Bad", Assert.Throws<RuleException>(() => rules.Evaluate()).RuleName);
    }

    [Fact]
    public async Task The_failure_action_of_an_invalid_rule_runs_unless_its_language_is_unknown()
    {
        var ran = new List<string>();
        var options = Lenient().AddAction("Log", c => { ran.Add(c.Result.RuleName); return null; });
        Rule Logged(string name, string language) => new()
        {
            RuleName = name, RuleExpressionType = language, Actions = new() { OnFailure = new() { Name = "Log" } },
        };
        await new RuleSet([Logged("A", "LambdaExpression"), Logged("B", "Python")], options).ExecuteAsync();
        Assert.Equal(["A"], ran);
    }

    [Fact]
    public void A_name_repeated_by_injection_makes_only_the_later_rule_invalid()
    {
        var own = new Rule("A", "true");
        var repeated = new Rule("A", "true");
        var injected = new Rule("A", "true");
        var engine = new RuleEngine([
            new Workflow { WorkflowName = "Main", WorkflowsToInject = ["Shared"], Rules = [own, repeated] },
            new Workflow { WorkflowName = "Shared", Rules = [injected] }], Lenient());

        var errors = engine.GetLoadErrors("Main");
        Assert.Equal([repeated, injected], errors.Select(e => e.Rule));
        Assert.Equal(["Rule name `A` is used more than once."], errors[0].Errors);
        Assert.Equal(["Rule name `A` is used more than once after injection."], errors[1].Errors);
        Assert.Equal([RuleStatus.Passed, RuleStatus.Faulted, RuleStatus.Faulted], engine.Evaluate("Main").Select(r => r.Status));

        Assert.Empty(engine.GetLoadErrors("Shared"));
        Assert.True(engine.Evaluate("Shared").AllPassed);
        Assert.Throws<ArgumentException>(() => engine.GetLoadErrors("Missing"));
    }

    [Fact]
    public void Problems_of_workflows_and_decision_tables_still_throw()
    {
        Assert.Throws<WorkflowValidationException>(() => new RuleEngine([new Workflow { Rules = [new Rule("A", "true")] }], Lenient()));
        Assert.Throws<WorkflowValidationException>(() => new RuleEngine([new Workflow { WorkflowName = "W" }], Lenient()));
        Assert.Throws<WorkflowValidationException>(() => new RuleEngine([new Workflow
        {
            WorkflowName = "W", DecisionTable = new DecisionTable { Rows = [new DecisionRow { Name = "R" }, new DecisionRow { Name = "R" }] },
        }], Lenient()));
    }
}
