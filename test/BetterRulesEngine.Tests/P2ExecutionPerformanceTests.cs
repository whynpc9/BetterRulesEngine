using System.Collections;

namespace BetterRulesEngine.Tests;

/// <summary>Regression tests for Batch P2 engine/registration and hot-loop/lookup optimizations.</summary>
public class P2ExecutionPerformanceTests
{
    public sealed class CounterInput
    {
        public int Value { get; set; }
        public int Checks { get; private set; }

        public bool Check(bool result)
        {
            Checks++;
            return result;
        }
    }

    private sealed class ReadOnlyKvpCollection(IReadOnlyList<KeyValuePair<string, object>> items)
        : IReadOnlyCollection<KeyValuePair<string, object>>
    {
        public int Count => items.Count;
        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => items.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class CountingRuleEnumerable(IReadOnlyList<Rule> rules) : IEnumerable<Rule>
    {
        public int EnumerationCount { get; private set; }

        public IEnumerator<Rule> GetEnumerator()
        {
            EnumerationCount++;
            return rules.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // --- P2-5: WorkflowResult[string], AllPassed, AnyPassed, FirstPassed ---

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    public void WorkflowResult_indexer_and_predicates_work_for_small_and_large_workflows_and_concurrent_lookups(int ruleCount)
    {
        var rules = Enumerable.Range(1, ruleCount)
            .Select(i => new Rule("R" + i, $"x >= {i}"))
            .ToList();
        var set = new RuleSet(rules);

        // All pass
        var allRes = set.Evaluate(("x", ruleCount + 5)).ThrowIfErrors();
        Assert.True(allRes.AllPassed);
        Assert.True(allRes.AnyPassed);
        Assert.Equal("R1", allRes.FirstPassed.RuleName);

        // Concurrent dictionary-backed lookups (exercises ARM64-safe lazy _byName publication when ruleCount > 8)
        Parallel.For(0, 64, i =>
        {
            var idx = (i % ruleCount) + 1;
            var found = allRes["R" + idx];
            Assert.Equal("R" + idx, found.RuleName);
            Assert.True(found.IsSuccess);
        });

        Assert.Throws<KeyNotFoundException>(() => _ = allRes["Missing"]);
        Assert.Throws<KeyNotFoundException>(() => _ = allRes[(string)null]);

        // Partial pass (middle rules pass when reversed)
        var revRules = Enumerable.Range(1, ruleCount)
            .Select(i => new Rule("R" + i, $"x == {i}"))
            .ToList();
        var revSet = new RuleSet(revRules);
        var mid = ruleCount / 2;
        var midRes = revSet.Evaluate(("x", mid)).ThrowIfErrors();
        Assert.False(midRes.AllPassed);
        Assert.True(midRes.AnyPassed);
        Assert.Equal("R" + mid, midRes.FirstPassed.RuleName);

        // None pass
        var noneRes = revSet.Evaluate(("x", -1)).ThrowIfErrors();
        Assert.False(noneRes.AllPassed);
        Assert.False(noneRes.AnyPassed);
        Assert.Null(noneRes.FirstPassed);
    }

    [Fact]
    public void WorkflowResult_indexer_returns_first_matching_rule_when_fault_mode_keeps_duplicates()
    {
        var rules = new List<Rule>
        {
            new("Dup", "x > 0"),
            new("Dup", "x < 0"),
        };
        for (var i = 1; i <= 10; i++) rules.Add(new Rule("R" + i, $"x == {i}"));

        var set = new RuleSet(rules, new RuleEngineOptions { InvalidRules = InvalidRuleMode.Fault });
        var res = set.Evaluate(("x", 5));
        Assert.Equal(12, res.Count);
        Assert.Equal(RuleStatus.Passed, res["Dup"].Status);
        Assert.Equal(RuleStatus.Faulted, res[1].Status);
    }

    // --- P2-5: WorkflowPlan.EvaluateRuleFrame lookup (<=8 and >8 rules, concurrent) ---

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    public async Task ExecuteRuleAsync_lookup_works_for_small_and_large_workflows_and_concurrent_calls(int ruleCount)
    {
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "W",
            Rules = Enumerable.Range(1, ruleCount)
                .Select(i => new Rule("R" + i, $"x == {i}") { Output = $"{i * 10}" })
                .ToList(),
        }]);

        var first = await engine.ExecuteRuleAsync("W", "R1", ("x", 1));
        Assert.True(first.IsSuccess);
        Assert.Equal(10, first.Output);

        var last = await engine.ExecuteRuleAsync("W", "R" + ruleCount, ("x", ruleCount));
        Assert.True(last.IsSuccess);
        Assert.Equal(ruleCount * 10, last.Output);

        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.ExecuteRuleAsync("W", "NoSuchRule", ("x", 1)));

        // Concurrent single-rule executions exercise thread-safe lazy _rulesByName publication for >8 rules.
        var tasks = Enumerable.Range(0, 32).Select(async i =>
        {
            var idx = (i % ruleCount) + 1;
            var res = await engine.ExecuteRuleAsync("W", "R" + idx, ("x", idx));
            Assert.True(res.IsSuccess);
            Assert.Equal(idx * 10, res.Output);
        });
        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task ExecuteRuleAsync_returns_first_matching_rule_when_fault_mode_keeps_duplicates()
    {
        var rules = new List<Rule>
        {
            new("Dup", "x > 0") { Output = "\"first\"" },
            new("Dup", "x < 0") { Output = "\"second\"" },
        };
        for (var i = 1; i <= 10; i++) rules.Add(new Rule("R" + i, $"x == {i}"));

        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = rules }],
            new RuleEngineOptions { InvalidRules = InvalidRuleMode.Fault });

        var res = await engine.ExecuteRuleAsync("W", "Dup", ("x", 1));
        Assert.True(res.IsSuccess);
        Assert.Equal("first", res.Output);
    }

    // --- P2-5: RuleInput.Positional & RuleInput.From ---

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(20)]
    public void RuleInput_Positional_produces_expected_names_and_values(int count)
    {
        var values = Enumerable.Range(1, count).Cast<object>().ToArray();
        var inputs = RuleInput.Positional(values);
        Assert.Equal(count, inputs.Length);
        for (var i = 0; i < count; i++)
        {
            Assert.Equal("input" + (i + 1), inputs[i].Name);
            Assert.Equal(i + 1, inputs[i].Value);
            Assert.Null(inputs[i].DeclaredType);
        }
    }

    [Fact]
    public void RuleInput_Positional_and_From_validate_null_and_handle_all_collection_shapes()
    {
        Assert.Throws<ArgumentNullException>(() => RuleInput.Positional(null));
        Assert.Throws<ArgumentNullException>(() => RuleInput.From(null));

        // Dictionary (concrete fast path)
        Assert.Empty(RuleInput.From(new Dictionary<string, object>()));
        var dict = new Dictionary<string, object> { ["a"] = 1, ["b"] = "two" };
        var fromDict = RuleInput.From(dict);
        Assert.Equal(2, fromDict.Length);
        Assert.Equal("a", fromDict[0].Name);
        Assert.Equal(1, fromDict[0].Value);
        Assert.Equal("b", fromDict[1].Name);
        Assert.Equal("two", fromDict[1].Value);

        // Array (ICollection fast path)
        var arr = new[] { new KeyValuePair<string, object>("k1", 10), new KeyValuePair<string, object>("k2", 20) };
        var fromArr = RuleInput.From(arr);
        Assert.Equal(2, fromArr.Length);
        Assert.Equal("k1", fromArr[0].Name);
        Assert.Equal(20, fromArr[1].Value);
        Assert.Empty(RuleInput.From(Array.Empty<KeyValuePair<string, object>>()));

        // IReadOnlyCollection (not ICollection) fast path
        var ro = new ReadOnlyKvpCollection(arr);
        var fromRo = RuleInput.From(ro);
        Assert.Equal(2, fromRo.Length);
        Assert.Equal("k2", fromRo[1].Name);
        Assert.Empty(RuleInput.From(new ReadOnlyKvpCollection([])));

        // Lazy IEnumerable fallback
        static IEnumerable<KeyValuePair<string, object>> YieldPairs(bool empty)
        {
            if (empty) yield break;
            yield return new KeyValuePair<string, object>("x", 42);
            yield return new KeyValuePair<string, object>("y", 99);
        }

        Assert.Empty(RuleInput.From(YieldPairs(true)));
        var fromLazy = RuleInput.From(YieldPairs(false));
        Assert.Equal(2, fromLazy.Length);
        Assert.Equal("x", fromLazy[0].Name);
        Assert.Equal(42, fromLazy[0].Value);
        Assert.Equal("y", fromLazy[1].Name);
        Assert.Equal(99, fromLazy[1].Value);
    }

    // --- P2-4: Registration, duplicate detection, single-pass enumeration, default options ---

    [Fact]
    public void Duplicate_rule_names_report_once_in_first_occurrence_order_for_small_and_large_workflows()
    {
        // <= 4 rules
        var smallEx = Assert.Throws<WorkflowValidationException>(() => new RuleSet(
        [
            new Rule("A", "x > 0"),
            new Rule("B", "x > 1"),
            new Rule("B", "x > 2"),
            new Rule("A", "x > 3"),
        ]));
        Assert.Equal(2, smallEx.Errors.Count);
        Assert.Contains("`A`", smallEx.Errors[0]);
        Assert.Contains("`B`", smallEx.Errors[1]);

        // > 4 rules (with 3x duplicate of A and 2x duplicate of B)
        var largeEx = Assert.Throws<WorkflowValidationException>(() => new RuleSet(
        [
            new Rule("A", "x > 0"),
            new Rule("B", "x > 1"),
            new Rule("C", "x > 2"),
            new Rule("B", "x > 3"),
            new Rule("A", "x > 4"),
            new Rule("A", "x > 5"),
        ]));
        Assert.Equal(2, largeEx.Errors.Count);
        Assert.Contains("`A`", largeEx.Errors[0]);
        Assert.Contains("`B`", largeEx.Errors[1]);
    }

    [Fact]
    public void Duplicate_injected_rule_names_and_workflow_names_are_validated_cleanly()
    {
        var engine = new RuleEngine();
        engine.AddWorkflow(
            new Workflow { WorkflowName = "Base", Rules = [new Rule("Shared", "x > 0"), new Rule("U1", "x > 1"), new Rule("U2", "x > 2")] },
            new Workflow { WorkflowName = "Child", WorkflowsToInject = ["Base"], Rules = [new Rule("U3", "x > 3"), new Rule("Shared", "x > 4")] });

        var ex = Assert.Throws<WorkflowValidationException>(() => engine.Evaluate("Child", ("x", 5)));
        Assert.Contains("`Shared`", Assert.Single(ex.Errors));

        // Duplicate workflow name rejected by AddWorkflow, allowed by AddOrUpdateWorkflow
        Assert.Throws<WorkflowValidationException>(() =>
            engine.AddWorkflow(new Workflow { WorkflowName = "Base", Rules = [new Rule("Only", "x > 0")] }));
        engine.AddOrUpdateWorkflow(new Workflow { WorkflowName = "Base", Rules = [new Rule("Only", "x > 0")] });
        Assert.True(engine.Evaluate("Child", ("x", 5)).ThrowIfErrors().AllPassed);
    }

    [Fact]
    public void Workflow_and_nested_Rule_sequences_are_enumerated_once_during_registration()
    {
        var childSeq = new CountingRuleEnumerable([new Rule("C1", "x > 0"), new Rule("C2", "x < 10")]);
        var topSeq = new CountingRuleEnumerable(
        [
            new Rule { RuleName = "Group", Operator = "andAlso", Rules = childSeq },
            new Rule { RuleName = "OrGroup", Operator = "orElse", Rules = [new Rule("O1", "x == 5"), new Rule("O2", "x == 6")] },
        ]);

        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = topSeq }]);
        Assert.Equal(1, topSeq.EnumerationCount);
        Assert.Equal(1, childSeq.EnumerationCount);

        var res = engine.Evaluate("W", ("x", 5)).ThrowIfErrors();
        Assert.True(res.AllPassed);
    }

    [Fact]
    public async Task Default_options_RuleEngine_instances_are_isolated_from_customized_engines()
    {
        var defaultEngine1 = new RuleEngine();
        var defaultEngine2 = new RuleEngine();
        defaultEngine1.AddWorkflow(new Workflow
        {
            WorkflowName = "W",
            Rules = [new Rule("R1", "x > 0") { Actions = new RuleActions { OnSuccess = new ActionInfo { Name = "OutputExpression", Context = new Dictionary<string, object> { ["expression"] = "x * 2" } } } }],
        });
        defaultEngine2.AddWorkflow(new Workflow
        {
            WorkflowName = "W",
            Rules = [new Rule("R1", "x > 0") { Output = "x * 3" }],
        });

        var customOpts = new RuleEngineOptions().AddDataRowAdapter();
        var customEngine = new RuleEngine(customOpts);
        customEngine.AddWorkflow(new Workflow { WorkflowName = "W", Rules = [new Rule("R1", "x > 0")] });

        var exec1 = (await defaultEngine1.ExecuteAsync("W", ("x", 5))).ThrowIfErrors();
        Assert.Equal(10, exec1["R1"].Output);
        Assert.Equal(15, defaultEngine2.Evaluate("W", ("x", 5)).ThrowIfErrors()["R1"].Output);
        Assert.True(customEngine.Evaluate("W", ("x", 5)).ThrowIfErrors().AllPassed);
    }

    // --- P2-4: Parallel Validate lazy error allocation & deterministic ordering ---

    [Fact]
    public void Parallel_Validate_preserves_deterministic_error_order_and_succeeds_for_valid_workflows()
    {
        var validSet = new RuleSet(Enumerable.Range(0, 24).Select(i => new Rule("R" + i, $"x >= {i}")).ToList());
        Assert.Empty(validSet.Validate(("x", 0)));

        var invalidRules = Enumerable.Range(0, 24)
            .Select(i => new Rule("R" + i, i is 0 or 7 or 15 or 23 ? "x.NoSuchMember > 0" : $"x >= {i}"))
            .ToList();
        var invalidSet = new RuleSet(invalidRules);
        var errors = invalidSet.Validate(("x", 0));
        Assert.Equal(["R0", "R7", "R15", "R23"], errors.Select(e => e.RuleName).ToArray());
    }

    // --- P2-5: EvaluateChildren Performance mode & Rule.Output hot-loop ---

    [Fact]
    public void EvaluateChildren_performance_mode_short_circuits_cleanly_at_any_position()
    {
        static Rule MakeGroup(string op, int childCount) => new()
        {
            RuleName = "G",
            Operator = op,
            Rules = Enumerable.Range(0, childCount)
                .Select(i => new Rule("C" + i, $"c.Check(c.Value != {i})"))
                .ToList(),
        };

        var perfOpts = new RuleEngineOptions { NestedRuleExecutionMode = NestedRuleExecutionMode.Performance };
        var allOpts = new RuleEngineOptions { NestedRuleExecutionMode = NestedRuleExecutionMode.All };

        // And: short-circuit at child 0 (fast 1-element path)
        var andPerf = new RuleSet([MakeGroup("And", 6)], perfOpts);
        var c0 = new CounterInput { Value = 0 };
        var r0 = andPerf.Evaluate(("c", c0)).ThrowIfErrors()["G"];
        Assert.False(r0.IsSuccess);
        Assert.Single(r0.Children);
        Assert.Equal(1, c0.Checks);

        // And: short-circuit at child 2 (ArrayPool mid-way path)
        var c2 = new CounterInput { Value = 2 };
        var r2 = andPerf.Evaluate(("c", c2)).ThrowIfErrors()["G"];
        Assert.False(r2.IsSuccess);
        Assert.Equal(3, r2.Children.Count);
        Assert.Equal(3, c2.Checks);

        // And: all 6 pass
        var cAll = new CounterInput { Value = 99 };
        var rAll = andPerf.Evaluate(("c", cAll)).ThrowIfErrors()["G"];
        Assert.True(rAll.IsSuccess);
        Assert.Equal(6, rAll.Children.Count);
        Assert.Equal(6, cAll.Checks);

        // Or: short-circuit at child 0 (c.Value != 0 is true)
        var orPerf = new RuleSet([MakeGroup("Or", 6)], perfOpts);
        var o0 = new CounterInput { Value = 5 };
        var or0 = orPerf.Evaluate(("c", o0)).ThrowIfErrors()["G"];
        Assert.True(or0.IsSuccess);
        Assert.Single(or0.Children);
        Assert.Equal(1, o0.Checks);

        // Or: short-circuit at child 1 (child 0 fails when Value == 0, child 1 passes)
        var o1 = new CounterInput { Value = 0 };
        var or1 = orPerf.Evaluate(("c", o1)).ThrowIfErrors()["G"];
        Assert.True(or1.IsSuccess);
        Assert.Equal(2, or1.Children.Count);
        Assert.Equal(2, o1.Checks);

        // NestedRuleExecutionMode.All evaluates all 6 even when child 0 fails
        var andAll = new RuleSet([MakeGroup("And", 6)], allOpts);
        var ca = new CounterInput { Value = 0 };
        var ra = andAll.Evaluate(("c", ca)).ThrowIfErrors()["G"];
        Assert.False(ra.IsSuccess);
        Assert.Equal(6, ra.Children.Count);
        Assert.Equal(6, ca.Checks);
    }

    [Fact]
    public void Rule_Output_hot_path_handles_reuse_mutation_and_whitespace()
    {
        var rule = new Rule("R1", "x > 0") { Output = "x * 2" };
        var set = new RuleSet([rule]);

        Assert.Equal(10, set.Evaluate(("x", 5)).ThrowIfErrors()["R1"].Output);
        Assert.Equal(20, set.Evaluate(("x", 10)).ThrowIfErrors()["R1"].Output);

        rule.Output = "x * 3";
        Assert.Equal(15, set.Evaluate(("x", 5)).ThrowIfErrors()["R1"].Output);

        rule.Output = "   ";
        Assert.Null(set.Evaluate(("x", 5)).ThrowIfErrors()["R1"].Output);

        rule.Output = null;
        Assert.Null(set.Evaluate(("x", 5)).ThrowIfErrors()["R1"].Output);
    }
}
