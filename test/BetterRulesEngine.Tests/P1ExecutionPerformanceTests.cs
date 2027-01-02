using System.Collections;

namespace BetterRulesEngine.Tests;

/// <summary>Regression tests for Batch P1 execution/CSE optimizations and P1-1 observer fallback wiring.</summary>
public class P1ExecutionPerformanceTests
{
    public sealed class LineItem
    {
        public string Sku { get; set; } = "";
        public decimal Price { get; set; }
        public int? OptionalQty { get; set; }
        public bool IsGift { get; set; }
    }

    public sealed class CountingEnumerable<T> : IEnumerable<T>
    {
        private readonly IReadOnlyList<T> _items;
        public int EnumerationCount { get; private set; }

        public CountingEnumerable(IReadOnlyList<T> items) => _items = items;

        public IEnumerator<T> GetEnumerator()
        {
            EnumerationCount++;
            return _items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class Basket
    {
        public int Priority { get; set; }
        public CountingEnumerable<LineItem> Lines { get; set; }
        public List<LineItem> Items { get; set; }

        public bool SetPriority(int value)
        {
            Priority = value;
            return true;
        }

        public bool AddItem(decimal price)
        {
            Items.Add(new LineItem { Sku = "NEW", Price = price });
            return true;
        }
    }

    public sealed class SideEffectProbe
    {
        public int Calls { get; private set; }
        public bool Check()
        {
            Calls++;
            return true;
        }

        public decimal Compute(decimal x)
        {
            Calls++;
            return x;
        }
    }

    private sealed class CountingObserver : IRuleObserver
    {
        public int RuleEvents;
        public void OnRuleEvaluated(RuleEvent e) => Interlocked.Increment(ref RuleEvents);
        public void OnActionExecuted(RuleEvent e) { }
    }

    // --- P1-6: Subexpression CSE across flat & nested rules ---

    [Fact]
    public void Shared_pure_linq_aggregate_evaluates_once_per_execution_across_many_rules()
    {
        var items = new List<LineItem>
        {
            new() { Sku = "A", Price = 40m, OptionalQty = 2 },
            new() { Sku = "B", Price = 60m, OptionalQty = 3 },
            new() { Sku = "C", Price = 50m, OptionalQty = null },
        };

        var rules = Enumerable.Range(1, 20)
            .Select(i => new Rule("R" + i, $"b.Lines.Sum(x => x.Price) >= {i * 10}m"))
            .ToList();
        var set = new RuleSet(rules);

        var counting1 = new CountingEnumerable<LineItem>(items);
        var res1 = set.Evaluate(("b", new Basket { Lines = counting1 })).ThrowIfErrors();
        Assert.Equal(15, res1.Passed.Count()); // Sum == 150m -> 10m..150m pass
        Assert.Equal(1, counting1.EnumerationCount);

        // Second execution gets a fresh frame and recomputes once for the new input.
        var counting2 = new CountingEnumerable<LineItem>(items.Take(1).ToList());
        var res2 = set.Evaluate(("b", new Basket { Lines = counting2 })).ThrowIfErrors();
        Assert.Equal(4, res2.Passed.Count()); // Sum == 40m -> 10m..40m pass
        Assert.Equal(1, counting2.EnumerationCount);
    }

    [Fact]
    public void Shared_subexpressions_match_across_different_lambda_param_names_and_multiple_slots()
    {
        var items = new List<LineItem>
        {
            new() { Sku = "A", Price = 25m, IsGift = true },
            new() { Sku = "B", Price = 75m, IsGift = false },
        };
        var counting = new CountingEnumerable<LineItem>(items);
        var rules = new RuleSet(
        [
            new Rule("R1", "b.Lines.Sum(x => x.Price) > 50m && b.Lines.Any(a => a.IsGift)"),
            new Rule("R2", "b.Lines.Sum(y => y.Price) == 100m && b.Lines.Any(g => g.IsGift)"),
            new Rule("R3", "b.Lines.FirstOrDefault(z => z.Sku == \"NOPE\") == null && b.Lines.Sum(item => item.Price) < 200m"),
            new Rule("R4", "b.Lines.FirstOrDefault(w => w.Sku == \"NOPE\") == null"),
        ]);

        var res = rules.Evaluate(("b", new Basket { Lines = counting })).ThrowIfErrors();
        Assert.True(res.AllPassed);
        // 3 distinct promoted subexpressions (Sum, Any, FirstOrDefault returning null): 1 enumeration each = 3 total instead of 7!
        Assert.Equal(3, counting.EnumerationCount);
    }

    [Fact]
    public void Shared_guard_and_nested_child_conditions_evaluate_once_per_execution()
    {
        var items = new List<LineItem> { new() { Sku = "A", Price = 10m } };
        var counting = new CountingEnumerable<LineItem>(items);

        var rules = Enumerable.Range(0, 10).Select(i => new Rule
        {
            RuleName = "G" + i,
            Guard = "b.Lines.Any(x => x.Price > 0m)",
            Operator = "And",
            Rules =
            [
                new Rule("GuardChild", "b.Lines.Count() > 0"),
                new Rule("Cond", $"b.Priority >= {i}"),
            ],
        }).ToList();

        var set = new RuleSet(rules);
        var res = set.Evaluate(("b", new Basket { Priority = 5, Lines = counting })).ThrowIfErrors();
        Assert.Equal(6, res.Passed.Count());
        // 1 for shared Guard Any(...) + 1 for shared GuardChild Count() == 2 total instead of 20!
        Assert.Equal(2, counting.EnumerationCount);
    }

    [Fact]
    public void HitPolicy_First_short_circuit_and_guard_skip_never_evaluate_unused_cse()
    {
        var items = new List<LineItem> { new() { Sku = "A", Price = 10m } };
        var counting = new CountingEnumerable<LineItem>(items);

        // HitPolicy.First stops at R0 -> R1 & R2's shared Sum must NEVER run (even if Lines were null!).
        var firstSet = new RuleSet(
        [
            new Rule("R0", "b.Priority == 1"),
            new Rule("R1", "b.Lines.Sum(x => x.Price) > 5m"),
            new Rule("R2", "b.Lines.Sum(x => x.Price) > 20m"),
        ], null, HitPolicy.First);

        var hit0 = Assert.Single(firstSet.Evaluate(("b", new Basket { Priority = 1, Lines = null })).ThrowIfErrors());
        Assert.Equal("R0", hit0.RuleName);
        Assert.True(hit0.IsSuccess);

        Assert.Single(firstSet.Evaluate(("b", new Basket { Priority = 1, Lines = counting })).ThrowIfErrors());
        Assert.Equal(0, counting.EnumerationCount);

        // Guard prevents reaching shared Sum when Lines is null.
        var guardedSet = new RuleSet(
        [
            new Rule("G1", "b.Lines.Sum(x => x.Price) > 5m") { Guard = "b.Lines != null" },
            new Rule("G2", "b.Lines.Sum(x => x.Price) > 20m") { Guard = "b.Lines != null" },
        ]);

        var skipped = guardedSet.Evaluate(("b", new Basket { Lines = null })).ThrowIfErrors();
        Assert.All(skipped, r => Assert.Equal(RuleStatus.Skipped, r.Status));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Collect_mode_cse_fault_propagates_to_all_rules_and_preserves_ExplainErrors_diagnostics(bool explain)
    {
        var set = new RuleSet(
        [
            new Rule("R1", "b.Items.Sum(x => x.Price) > 10m"),
            new Rule("R2", "b.Items.Sum(x => x.Price) > 20m"),
        ], new RuleEngineOptions { ExplainErrors = explain });

        var res = set.Evaluate(("b", new Basket { Items = null }));
        Assert.Equal(2, res.Count);
        foreach (var r in res)
        {
            Assert.Equal(RuleStatus.Faulted, r.Status);
            var ex = Assert.IsType<RuleException>(r.Exception);
            Assert.Equal(r.Rule.Expression, ex.Expression);
            Assert.DoesNotContain("__cse_frame", ex.Message);
            Assert.IsType<ArgumentNullException>(ex.InnerException);
            if (explain)
            {
                Assert.NotNull(ex.Failure);
                Assert.DoesNotContain("__cse_frame", ex.Failure.Message);
            }
            else
            {
                Assert.Null(ex.Failure);
            }
        }
    }

    [Fact]
    public void Impure_method_calls_are_never_deduplicated_by_whole_or_subexpr_cse()
    {
        var items = new List<LineItem> { new() { Price = 10m }, new() { Price = 20m } };

        // Identical impure condition text across 3 rules -> must run 3 times!
        var probe1 = new SideEffectProbe();
        var wholeImpure = new RuleSet(
        [
            new Rule("R1", "p.Check()"),
            new Rule("R2", "p.Check()"),
            new Rule("R3", "p.Check()"),
        ]);
        Assert.True(wholeImpure.Evaluate(("p", probe1)).ThrowIfErrors().AllPassed);
        Assert.Equal(3, probe1.Calls);

        // LINQ Sum calling impure method inside selector across 3 rules -> must NOT be CSE-cached (runs 3 * 2 = 6 times)!
        var probe2 = new SideEffectProbe();
        var linqImpure = new RuleSet(
        [
            new Rule("R1", "b.Items.Sum(x => p.Compute(x.Price)) > 10m"),
            new Rule("R2", "b.Items.Sum(x => p.Compute(x.Price)) > 20m"),
            new Rule("R3", "b.Items.Sum(x => p.Compute(x.Price)) > 25m"),
        ]);
        Assert.True(linqImpure.Evaluate(("b", new Basket { Items = items }), ("p", probe2)).ThrowIfErrors().AllPassed);
        Assert.Equal(6, probe2.Calls);
    }

    [Fact]
    public async Task Cse_does_not_leak_synthetic_slots_into_inputs_or_references_and_works_with_ExecuteRuleAsync()
    {
        var items = new List<LineItem> { new() { Price = 50m }, new() { Price = 60m } };
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "W",
            Rules =
            [
                new Rule("R1", "b.Items.Sum(x => x.Price) > 100m"),
                new Rule("R2", "b.Items.Sum(x => x.Price) > 200m"),
            ],
        }]);

        var refs = engine.GetRuleReferences("W", ("b", new Basket { Items = items }));
        Assert.All(refs, r => Assert.Equal(["b"], r.Inputs));

        var eval = engine.Evaluate("W", ("b", new Basket { Items = items })).ThrowIfErrors();
        Assert.Equal(["b"], eval["R1"].Inputs.Keys);
        Assert.True(eval["R1"].IsSuccess);
        Assert.False(eval["R2"].IsSuccess);

        // ExecuteRuleAsync also initializes _cseSelfSlot cleanly.
        var single = await engine.ExecuteRuleAsync("W", "R1", ("b", new Basket { Items = items }));
        Assert.True(single.IsSuccess);
        Assert.Null(single.Exception);
    }

    [Fact]
    public void Cse_with_broken_rule_in_same_workflow_preserves_lazy_and_validate_errors()
    {
        var items = new List<LineItem> { new() { Price = 50m } };
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "W",
            HitPolicy = HitPolicy.First,
            Rules =
            [
                new Rule("Good1", "b.Items.Sum(x => x.Price) > 10m"),
                new Rule("Good2", "b.Items.Sum(x => x.Price) > 20m"),
                new Rule("Broken", "b.Items.Sum(x => x.NoSuchProp) > 0m"),
            ],
        }]);

        // HitPolicy.First hits Good1 -> Broken is never evaluated and must NOT throw/fault.
        var hit = Assert.Single(engine.Evaluate("W", ("b", new Basket { Items = items })).ThrowIfErrors());
        Assert.Equal("Good1", hit.RuleName);

        // Validate still reports Broken accurately.
        var err = Assert.Single(engine.Validate("W", ("b", new Basket { Items = items })));
        Assert.Equal("Broken", err.RuleName);
    }

    [Fact]
    public void Cse_is_thread_safe_under_parallel_cold_start_and_evaluation()
    {
        var items = new List<LineItem> { new() { Price = 30m }, new() { Price = 40m } };
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "W",
            Rules = Enumerable.Range(1, 20)
                .Select(i => new Rule("R" + i, $"b.Items.Sum(x => x.Price) >= {i * 10}m") { Guard = "b.Items != null" })
                .ToList(),
        }]);

        Parallel.For(0, 200, i =>
        {
            var basket = i % 5 == 0
                ? new Basket { Items = null }
                : new Basket { Items = items };
            var res = engine.Evaluate("W", ("b", basket)).ThrowIfErrors();
            if (basket.Items == null)
            {
                Assert.All(res, r => Assert.Equal(RuleStatus.Skipped, r.Status));
            }
            else
            {
                Assert.Equal(7, res.Passed.Count());
            }
        });
    }

    // --- P1-1 wiring: DecisionTable with IRuleObserver falls back cleanly ---

    [Fact]
    public void EvaluateTable_with_observer_attached_notifies_observer_via_fallback()
    {
        var observer = new CountingObserver();
        var engine = new RuleEngine(
            [new Workflow
            {
                WorkflowName = "T",
                DecisionTable = new DecisionTable
                {
                    HitPolicy = HitPolicy.First,
                    Inputs = ["x"],
                    Outputs = ["Out"],
                    Rows =
                    [
                        new DecisionRow("R1", ["< 0"], ["1"]),
                        new DecisionRow("R2", [">= 0"], ["2"]),
                        new DecisionRow("R3", [">= 10"], ["3"]),
                    ],
                },
            }],
            new RuleEngineOptions().AddObserver(observer));

        var result = engine.EvaluateTable("T", ("x", 5));
        var hit = Assert.Single(result);
        Assert.Equal(2, hit.Get<int>("Out"));
        Assert.Equal(2, observer.RuleEvents); // R1 (failed) + R2 (matched)
    }

    // --- P1-6 CSE invalidation on intervening mutations ---

    [Fact]
    public void Shared_condition_cse_invalidates_after_mutating_intervening_rule()
    {
        var set = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0"),
            new Rule("Mutate", "b.SetPriority(1)"),
            new Rule("After", "b.Priority == 0"),
        ]);

        var res = set.Evaluate(("b", new Basket { Priority = 0 })).ThrowIfErrors();
        Assert.True(res["Before"].IsSuccess);
        Assert.True(res["Mutate"].IsSuccess);
        Assert.False(res["After"].IsSuccess);
    }

    [Fact]
    public void Subexpression_cse_invalidates_after_mutating_rule_and_intra_rule_mutation()
    {
        var set = new RuleSet(
        [
            new Rule("Before", "b.Items.Sum(x => x.Price) > 100m"),
            new Rule("Mutate", "b.AddItem(150m)"),
            new Rule("After", "b.Items.Sum(x => x.Price) > 100m"),
            new Rule("IntraMutate", "b.AddItem(50m) && b.Items.Sum(x => x.Price) >= 210m"),
            new Rule("Final", "b.Items.Sum(x => x.Price) >= 210m"),
        ]);

        var basket = new Basket { Items = [new LineItem { Price = 10m }] };
        var res = set.Evaluate(("b", basket)).ThrowIfErrors();
        Assert.False(res["Before"].IsSuccess);      // sum = 10m
        Assert.True(res["Mutate"].IsSuccess);       // sum -> 160m
        Assert.True(res["After"].IsSuccess);        // sum = 160m > 100m
        Assert.True(res["IntraMutate"].IsSuccess);  // sum -> 210m >= 210m
        Assert.True(res["Final"].IsSuccess);        // sum = 210m >= 210m
    }

    [Fact]
    public void Mutating_guard_localParam_output_message_and_child_rule_all_invalidate_cse()
    {
        // Mutating Guard invalidates before the rule's own condition AND subsequent rules.
        var guardSet = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0"),
            new Rule("Guarded", "b.Priority == 0") { Guard = "b.SetPriority(1)" },
            new Rule("After", "b.Priority == 0"),
        ]);
        var gRes = guardSet.Evaluate(("b", new Basket { Priority = 0 })).ThrowIfErrors();
        Assert.True(gRes["Before"].IsSuccess);
        Assert.False(gRes["Guarded"].IsSuccess);
        Assert.False(gRes["After"].IsSuccess);

        // Mutating LocalParam invalidates before subsequent rules.
        var localSet = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0"),
            new Rule("Local", "p") { LocalParams = [new ScopedParam("p", "b.SetPriority(1)")] },
            new Rule("After", "b.Priority == 0"),
        ]);
        var lRes = localSet.Evaluate(("b", new Basket { Priority = 0 })).ThrowIfErrors();
        Assert.True(lRes["Before"].IsSuccess);
        Assert.True(lRes["Local"].IsSuccess);
        Assert.False(lRes["After"].IsSuccess);

        // Mutating Rule.Output invalidates before subsequent rules.
        var outputSet = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0") { Output = "b.SetPriority(1)" },
            new Rule("After", "b.Priority == 0"),
        ]);
        var oRes = outputSet.Evaluate(("b", new Basket { Priority = 0 })).ThrowIfErrors();
        Assert.True(oRes["Before"].IsSuccess);
        Assert.False(oRes["After"].IsSuccess);

        // Mutating Rule.Message invalidates before subsequent rules.
        var msgSet = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0") { Message = "set={b.SetPriority(1)}" },
            new Rule("After", "b.Priority == 0"),
        ]);
        var mRes = msgSet.Evaluate(("b", new Basket { Priority = 0 })).ThrowIfErrors();
        Assert.True(mRes["Before"].IsSuccess);
        Assert.False(mRes["After"].IsSuccess);

        // Mutating child rule invalidates before sibling child and next top-level rule.
        var childSet = new RuleSet(
        [
            new Rule
            {
                RuleName = "Group",
                Operator = "And",
                Rules =
                [
                    new Rule("C1", "b.Priority == 0"),
                    new Rule("C2", "b.SetPriority(1)"),
                    new Rule("C3", "b.Priority == 0"),
                ],
            },
            new Rule("After", "b.Priority == 0"),
        ]);
        var cRes = childSet.Evaluate(("b", new Basket { Priority = 0 })).ThrowIfErrors();
        Assert.True(cRes["Group"].Children[0].IsSuccess);
        Assert.True(cRes["Group"].Children[1].IsSuccess);
        Assert.False(cRes["Group"].Children[2].IsSuccess);
        Assert.False(cRes["Group"].IsSuccess);
        Assert.False(cRes["After"].IsSuccess);
    }

    private sealed class MutatingObserver(Action<RuleEvent> onRule) : IRuleObserver
    {
        public void OnRuleEvaluated(RuleEvent evaluated) => onRule(evaluated);
        public void OnActionExecuted(RuleEvent executed) { }
    }

    [Fact]
    public void Observer_mutating_input_between_rules_disables_cse_for_shared_conditions_and_subexpressions()
    {
        // Shared condition CSE must be disabled when an observer mutates b.Priority after Rule 1.
        var condObserver = new MutatingObserver(e =>
        {
            if (e.Result.RuleName == "R1") ((Basket)e.Result.Inputs["b"]).Priority = 1;
        });
        var condSet = new RuleSet(
        [
            new Rule("R1", "b.Priority == 0"),
            new Rule("R2", "b.Priority == 0"),
        ], new RuleEngineOptions().AddObserver(condObserver));

        var condRes = condSet.Evaluate(("b", new Basket { Priority = 0 })).ThrowIfErrors();
        Assert.True(condRes["R1"].IsSuccess);
        Assert.False(condRes["R2"].IsSuccess);

        // Subexpression CSE must also be disabled when an observer mutates b.Items after Rule 1.
        var sumObserver = new MutatingObserver(e =>
        {
            if (e.Result.RuleName == "S1") ((Basket)e.Result.Inputs["b"]).Items.Add(new LineItem { Price = 200m });
        });
        var sumSet = new RuleSet(
        [
            new Rule("S1", "b.Items.Sum(x => x.Price) > 100m"),
            new Rule("S2", "b.Items.Sum(x => x.Price) > 100m"),
            new Rule("S3", "b.Items.Sum(x => x.Price) > 150m"),
        ], new RuleEngineOptions().AddObserver(sumObserver));

        var sumRes = sumSet.Evaluate(("b", new Basket { Items = [new LineItem { Price = 10m }] })).ThrowIfErrors();
        Assert.False(sumRes["S1"].IsSuccess); // sum = 10m
        Assert.True(sumRes["S2"].IsSuccess);  // observer added 200m -> sum = 210m > 100m
        Assert.True(sumRes["S3"].IsSuccess);  // sum = 210m > 150m
    }

    public sealed class StatefulPropertyInput
    {
        public int ValueReads { get; private set; }
        public int Value => ++ValueReads;
        public int Priority { get; set; }

        public bool FlipPriority
        {
            get
            {
                Priority = 1;
                return true;
            }
        }
    }

    [Fact]
    public void Hand_written_property_getters_are_not_cached_and_invalidate_cse()
    {
        // Repeated reads of a side-effecting property getter must NOT be cached by CSE.
        var input1 = new StatefulPropertyInput();
        var repeatedSet = new RuleSet(
        [
            new Rule("R1", "input.Value == 1"),
            new Rule("R2", "input.Value == 1"),
        ]);
        var res1 = repeatedSet.Evaluate(("input", input1)).ThrowIfErrors();
        Assert.True(res1["R1"].IsSuccess);
        Assert.False(res1["R2"].IsSuccess);
        Assert.Equal(2, input1.ValueReads);

        // A mutating custom property getter between two pure auto-property rules must invalidate CSE.
        var input2 = new StatefulPropertyInput { Priority = 0 };
        var mutatingPropSet = new RuleSet(
        [
            new Rule("Before", "input.Priority == 0"),
            new Rule("MutateProp", "input.FlipPriority"),
            new Rule("After", "input.Priority == 0"),
        ]);
        var res2 = mutatingPropSet.Evaluate(("input", input2)).ThrowIfErrors();
        Assert.True(res2["Before"].IsSuccess);
        Assert.True(res2["MutateProp"].IsSuccess);
        Assert.False(res2["After"].IsSuccess);
    }
}
