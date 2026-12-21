namespace BetterRulesEngine.Tests;

public class ObserverTests
{
    private sealed class Log : IRuleObserver
    {
        public List<string> Entries { get; } = [];
        public void OnRuleEvaluated(RuleEvent e) => Add("rule", e);
        public void OnActionExecuted(RuleEvent e) => Add(e.Exception == null ? "action" : "failed action", e);

        private void Add(string kind, RuleEvent e)
        {
            Assert.True(e.Duration > TimeSpan.Zero && e.Duration < TimeSpan.FromMinutes(1));
            Entries.Add($"{kind} {e.WorkflowName}.{e.Result.RuleName} {e.Result.Status}");
        }
    }

    private static readonly Rule[] Rules =
    [
        new Rule("Passes", "x > 1") { Actions = new() { OnSuccess = new() { Name = "OutputExpression", Context = new() { ["Expression"] = "x" } } } },
        new Rule("Skipped", "true") { Guard = "x > 100" },
        new Rule("Broken", "nope > 1"),
        new Rule
        {
            RuleName = "Parent", Operator = "Or",
            Rules = [new Rule("Child", "false") { Actions = new() { OnFailure = new() { Name = "OutputExpression", Context = new() { ["Expression"] = "nope" } } } }],
        },
    ];

    [Fact]
    public async Task Observers_see_rules_and_actions()
    {
        var log = new Log();
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = Rules }], new RuleEngineOptions().AddObserver(log));

        await engine.ExecuteAsync("W", ("x", 5));

        Assert.Equal(
            [
                "rule W.Passes Passed", "rule W.Skipped Skipped", "rule W.Broken Faulted", "rule W.Parent Failed",
                "action W.Passes Passed", "failed action W.Child Failed",
            ], log.Entries);

        log.Entries.Clear();
        await engine.ExecuteRuleAsync("W", "Passes", ("x", 5));
        Assert.Equal(["rule W.Passes Passed", "action W.Passes Passed"], log.Entries);
    }

    [Fact]
    public async Task An_invalid_message_is_not_an_action_failure()
    {
        var log = new Log();
        var rule = new Rule("R", "true") { Message = "{nope}", Actions = Rules[0].Actions };

        var result = await new RuleSet([rule], new RuleEngineOptions().AddObserver(log)).ExecuteAsync(("x", 5));

        Assert.Equal(["rule RuleSet.R Passed", "action RuleSet.R Passed"], log.Entries);
        Assert.NotNull(result["R"].OutputException);
    }

    public sealed class Trigger(CancellationTokenSource source)
    {
        public int Calls { get; private set; }

        public bool Cancel()
        {
            Calls++;
            source.Cancel();
            return true;
        }
    }

    [Theory]
    [InlineData("Evaluate", false)]
    [InlineData("Evaluate", true)]
    [InlineData("Execute", false)]
    [InlineData("Execute", true)]
    [InlineData("ExecuteRule", true)]
    public async Task Cancellation_stops_before_the_next_rule(string method, bool nested)
    {
        using var source = new CancellationTokenSource();
        var trigger = new Trigger(source);
        Rule[] rules = [new Rule("1", "t.Cancel()"), new Rule("2", "t.Cancel()")];
        var set = new RuleSet(nested ? [new Rule { RuleName = "P", Operator = "And", Rules = rules }] : rules);

        await AssertCancelled(set.Engine, "RuleSet", method, "P", trigger, source.Token);

        Assert.True(set.Evaluate(("t", trigger)).AllPassed);
    }

    [Theory]
    [InlineData("Evaluate")]
    [InlineData("Execute")]
    [InlineData("ExecuteRule")]
    public async Task Cancellation_during_global_params_stops_before_the_rule(string method)
    {
        using var source = new CancellationTokenSource();
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", GlobalParams = [new("g", "t.Cancel()")], Rules = [new Rule("R", "t.Cancel()")] }]);

        await AssertCancelled(engine, "W", method, "R", new Trigger(source), source.Token);
    }

    private static async Task AssertCancelled(RuleEngine engine, string workflow, string method, string rule, Trigger trigger, CancellationToken token)
    {
        RuleInput[] inputs = [("t", trigger)];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            if (method == "Evaluate") engine.Evaluate(workflow, inputs, token);
            else if (method == "Execute") await engine.ExecuteAsync(workflow, inputs, token);
            else await engine.ExecuteRuleAsync(workflow, rule, inputs, token);
        });
        Assert.Equal(1, trigger.Calls);
    }
}
