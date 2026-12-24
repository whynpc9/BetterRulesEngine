namespace BetterRulesEngine.Tests;

/// <summary>What one execution may count on: which definitions it uses, and how often it calls a method.</summary>
public class ExecutionTests
{
    private static ActionInfo Action(string name, params (string Key, object Value)[] context) =>
        new() { Name = name, Context = context.ToDictionary(c => c.Key, c => c.Value) };

    private static ActionInfo Chain(string workflow, string rule) => Action("EvaluateRule", ("workflowName", workflow), ("ruleName", rule));

    /// <summary>A pauses, then chains to B, which chains to a rule that is injected into C.</summary>
    private static Workflow[] Definitions(string version) =>
    [
        new()
        {
            WorkflowName = "A",
            Rules =
            [
                new("Pause", "true") { Actions = new() { OnSuccess = Action("Pause") } },
                new("Chain", "true") { LocalParams = [new("path", $"\"A-{version}\"")], Actions = new() { OnSuccess = Chain("B", "R") } },
            ],
        },
        new()
        {
            WorkflowName = "B",
            Rules = [new("R", "true") { LocalParams = [new("path2", $"path + \" B-{version}\"")], Actions = new() { OnSuccess = Chain("C", "Shared") } }],
        },
        new() { WorkflowName = "C", WorkflowsToInject = ["D"] },
        new()
        {
            WorkflowName = "D",
            Rules = [new("Shared", "true") { Actions = new() { OnSuccess = Action("OutputExpression", ("expression", $"path2 + \" D-{version}\"")) } }],
        },
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chained_rules_come_from_the_definitions_the_execution_started_with(bool remove)
    {
        var paused = new SemaphoreSlim(0);
        var resume = new TaskCompletionSource<object>();
        var engine = new RuleEngine(Definitions("v1"), new RuleEngineOptions().AddAsyncAction("Pause", async _ =>
        {
            paused.Release();
            return await resume.Task;
        }));

        var running = engine.ExecuteAsync("A", ("x", 1)).AsTask();
        await paused.WaitAsync();
        if (remove) engine.ClearWorkflows();
        else engine.AddOrUpdateWorkflow(Definitions("v2"));
        resume.SetResult(null);

        Assert.Equal("A-v1 B-v1 D-v1", (await running).ThrowIfErrors()["Chain"].Output);
        if (remove) Assert.Throws<ArgumentException>(() => engine.Evaluate("A", ("x", 1)));
        else Assert.Equal("A-v2 B-v2 D-v2", (await engine.ExecuteAsync("A", ("x", 1))).ThrowIfErrors()["Chain"].Output);
    }

    [Fact]
    public async Task A_child_and_a_single_rule_keep_their_definitions_too()
    {
        RuleEngine engine = null;
        Workflow[] Create(string version) =>
        [
            new()
            {
                WorkflowName = "A",
                Rules =
                [
                    new()
                    {
                        RuleName = "Group", Operator = "And",
                        Rules = [new("Update", "true") { Actions = new() { OnSuccess = Action("Update") } }, new("Child", "true") { Actions = new() { OnSuccess = Chain("B", "R") } }],
                        Actions = new() { OnSuccess = Chain("B", "R") },
                    },
                    new("Single", "true") { Actions = new() { OnSuccess = Chain("B", "Update") } },
                ],
            },
            new()
            {
                WorkflowName = "B",
                Rules =
                [
                    new("R", "true") { Actions = new() { OnSuccess = Action("OutputExpression", ("expression", $"\"{version}\"")) } },
                    new("Update", "true") { LocalParams = [new("updated", "Hook.Run()")], Actions = new() { OnSuccess = Chain("B", "R") } },
                ],
            },
        ];
        var update = () => engine.AddOrUpdateWorkflow(Create("v2"));
        Hook.Action = update;
        var options = new RuleEngineOptions().AddTypes(typeof(Hook)).AddAction("Update", _ =>
        {
            update();
            return null;
        });

        engine = new RuleEngine(Create("v1"), options);
        var group = (await engine.ExecuteAsync("A", ("x", 1)))["Group"];
        Assert.Equal("v1", group.Children[1].Output);
        Assert.Equal("v1", group.Output);

        engine = new RuleEngine(Create("v1"), options);
        Assert.Equal("v1", (await engine.ExecuteRuleAsync("A", "Single", ("x", 1))).Output);
        Assert.Equal("v2", (await engine.ExecuteRuleAsync("B", "R", ("x", 1))).Output);
    }

    [Fact]
    public async Task A_custom_action_that_calls_the_engine_sees_updates()
    {
        var engine = new RuleEngine([new Workflow { WorkflowName = "A", Rules = [new("R", "true") { Actions = new() { OnSuccess = Action("Ask") } }] }],
            new RuleEngineOptions().AddAction("Ask", c =>
            {
                c.Engine.AddOrUpdateWorkflow(new Workflow { WorkflowName = "B", Rules = [new("New", "true")] });
                return c.Engine.Evaluate("B", ("x", 1))[0].RuleName;
            }));
        Assert.Equal("New", (await engine.ExecuteAsync("A", ("x", 1))).ThrowIfErrors()[0].Output);
    }

    public static IEnumerable<object[]> FailingRules => new object[][]
    {
        ["condition", new Workflow { Rules = [new("R", "calls.Fail()")] }],
        ["guard", new Workflow { Rules = [new("R", "true") { Guard = "calls.Fail()" }] }],
        ["local param", new Workflow { Rules = [new("R", "p") { LocalParams = [new("q", "1"), new("p", "calls.Fail()")] }] }],
        ["global param", new Workflow { GlobalParams = [new("g", "calls.Fail()")], Rules = [new("A", "g"), new("B", "g")] }],
        ["message", new Workflow { Rules = [new("R", "true") { Message = "{calls.Fail()}" }] }],
        ["output", new Workflow { Rules = [new("R", "true") { Output = "calls.Fail()" }] }],
        ["action", new Workflow { Rules = [new("R", "true") { Actions = new() { OnSuccess = Action("OutputExpression", ("expression", "calls.Fail()")) } }] }],
        ["cell", new Workflow { DecisionTable = new() { Inputs = ["calls"], Rows = [new(null, ["_.Fail()"], [])] } }],
        ["output cell", new Workflow { DecisionTable = new() { Outputs = ["O"], Rows = [new(null, [], ["calls.Fail()"])] } }],
    };

    [Theory, MemberData(nameof(FailingRules))]
    public async Task A_method_that_fails_runs_again_only_to_explain_the_failure(string place, Workflow workflow)
    {
        workflow.WorkflowName = "W";
        foreach (var explain in new[] { false, true })
        {
            var calls = new Calls();
            var result = await new RuleEngine([workflow], new RuleEngineOptions { ExplainErrors = explain }).ExecuteAsync("W", ("calls", calls));
            Assert.True(calls.Count == (explain ? 2 : 1), $"{place}: {calls.Count} calls with ExplainErrors = {explain}");
            Assert.All(result.Errors, e =>
            {
                Assert.IsType<InvalidOperationException>(e.Exception.InnerException);
                Assert.Equal(explain, ((RuleException)e.Exception).Failure != null);
            });
            Assert.NotEmpty(result.Errors);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void What_is_skipped_is_not_run_to_explain_something_else(bool explain)
    {
        var calls = new Calls();
        var other = new Calls();
        var rules = new RuleSet(
        [
            new("Skipped", "other.Fail()") { Guard = "false" },
            new("Short", "false && other.Fail()"),
            new("Fails", "calls.Fail() && other.Fail()"),
            new("Below", "other.Fail()"),
        ], new RuleEngineOptions { ExplainErrors = explain }, HitPolicy.First);
        Assert.Equal([RuleStatus.Skipped, RuleStatus.Failed, RuleStatus.Faulted], rules.Evaluate(("calls", calls), ("other", other)).Select(r => r.Status));
        Assert.Equal(explain ? 2 : 1, calls.Count);
        Assert.Equal(0, other.Count);
    }

    public class Calls
    {
        public int Count { get; private set; }

        public bool Fail()
        {
            Count++;
            throw new InvalidOperationException("Failed.");
        }
    }

    public static class Hook
    {
        public static Action Action { get; set; }

        public static bool Run()
        {
            Action();
            return true;
        }
    }
}
