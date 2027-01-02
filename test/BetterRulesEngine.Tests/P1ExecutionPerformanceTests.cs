using System.Collections;
using System.Reflection;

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
        public LineItem[] ItemArray { get; set; }
        public List<int> Numbers { get; set; }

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

    public sealed class CountingLineItemList : List<LineItem>, IEnumerable<LineItem>
    {
        public int EnumerationCount { get; private set; }

        public CountingLineItemList(IEnumerable<LineItem> items) : base(items) { }

        IEnumerator<LineItem> IEnumerable<LineItem>.GetEnumerator()
        {
            EnumerationCount++;
            return base.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<LineItem>)this).GetEnumerator();
    }

    public sealed class StatefulIntEnumerable : IEnumerable<int>
    {
        private readonly Action _onEnumerate;
        public int EnumerationCount { get; private set; }

        public StatefulIntEnumerable(Action onEnumerate = null) => _onEnumerate = onEnumerate;

        public IEnumerator<int> GetEnumerator()
        {
            EnumerationCount++;
            _onEnumerate?.Invoke();
            yield return EnumerationCount;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    public sealed class StatefulIntList : List<int>, IEnumerable<int>
    {
        private readonly Action _onEnumerate;
        public int EnumerationCount { get; private set; }

        public StatefulIntList(Action onEnumerate = null) => _onEnumerate = onEnumerate;

        IEnumerator<int> IEnumerable<int>.GetEnumerator()
        {
            EnumerationCount++;
            _onEnumerate?.Invoke();
            yield return EnumerationCount;
        }

        IEnumerator IEnumerable.GetEnumerator() => ((IEnumerable<int>)this).GetEnumerator();
    }

    private static object GetFirstWorkflowPlan(RuleSet set)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var workflows = (IDictionary)typeof(RuleEngine).GetField("_workflows", flags)!.GetValue(set.Engine)!;
        var entry = workflows["RuleSet"]!;
        var fastPlans = (Array)entry.GetType().GetField("_fastPlans", flags)!.GetValue(entry)!;
        return fastPlans.GetValue(0)!;
    }

    private static int GetCseRewrittenCount(RuleSet set)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var plan = GetFirstWorkflowPlan(set);
        var subexpr = plan.GetType().GetField("_subexprCse", flags)!.GetValue(plan);
        if (subexpr == null) return 0;
        var rewritten = (IDictionary)subexpr.GetType().GetField("_rewritten", flags)!.GetValue(subexpr);
        return rewritten?.Count ?? 0;
    }

    private static int GetPureSharedConditionCount(RuleSet set)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var plan = GetFirstWorkflowPlan(set);
        var shared = (IDictionary)plan.GetType().GetField("_sharedConditions", flags)!.GetValue(plan);
        if (shared == null) return 0;
        var count = 0;
        foreach (var entry in shared.Values)
        {
            if ((bool)entry!.GetType().GetField("_isPure", flags)!.GetValue(entry)!) count++;
        }

        return count;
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

        // Standard List<LineItem> gets full subexpression CSE rewriting across all 20 rules.
        var listRules = Enumerable.Range(1, 20)
            .Select(i => new Rule("R" + i, $"b.Items.Sum(x => x.Price) >= {i * 10}m"))
            .ToList();
        var listSet = new RuleSet(listRules);

        var res1 = listSet.Evaluate(("b", new Basket { Items = items })).ThrowIfErrors();
        Assert.Equal(15, res1.Passed.Count()); // Sum == 150m -> 10m..150m pass
        Assert.Equal(20, GetCseRewrittenCount(listSet));

        // Second execution gets a fresh frame and recomputes for the new input.
        var res2 = listSet.Evaluate(("b", new Basket { Items = items.Take(1).ToList() })).ThrowIfErrors();
        Assert.Equal(4, res2.Passed.Count()); // Sum == 40m -> 10m..40m pass

        // Sealed array T[] also gets full subexpression CSE rewriting.
        var arrayRules = Enumerable.Range(1, 20)
            .Select(i => new Rule("R" + i, $"b.ItemArray.Sum(x => x.Price) >= {i * 10}m"))
            .ToList();
        var arraySet = new RuleSet(arrayRules);
        var arrRes = arraySet.Evaluate(("b", new Basket { ItemArray = items.ToArray() })).ThrowIfErrors();
        Assert.Equal(15, arrRes.Passed.Count());
        Assert.Equal(20, GetCseRewrittenCount(arraySet));
    }

    [Fact]
    public void Shared_subexpressions_match_across_different_lambda_param_names_and_multiple_slots()
    {
        var items = new List<LineItem>
        {
            new() { Sku = "A", Price = 25m, IsGift = true },
            new() { Sku = "B", Price = 75m, IsGift = false },
        };
        var rules = new RuleSet(
        [
            new Rule("R1", "b.Items.Sum(x => x.Price) > 50m && b.Items.Any(a => a.IsGift)"),
            new Rule("R2", "b.Items.Sum(y => y.Price) == 100m && b.Items.Any(g => g.IsGift)"),
            new Rule("R3", "b.Items.FirstOrDefault(z => z.Sku == \"NOPE\") == null && b.Items.Sum(item => item.Price) < 200m"),
            new Rule("R4", "b.Items.FirstOrDefault(w => w.Sku == \"NOPE\") == null"),
        ]);

        var res = rules.Evaluate(("b", new Basket { Items = items })).ThrowIfErrors();
        Assert.True(res.AllPassed);
        // All 4 rules share 3 distinct promoted subexpressions (Sum, Any, FirstOrDefault returning null).
        Assert.Equal(4, GetCseRewrittenCount(rules));
    }

    [Fact]
    public void Shared_guard_and_nested_child_conditions_evaluate_once_per_execution()
    {
        var items = new List<LineItem> { new() { Sku = "A", Price = 10m } };

        var rules = Enumerable.Range(0, 10).Select(i => new Rule
        {
            RuleName = "G" + i,
            Guard = "b.Items.Any(x => x.Price > 0m)",
            Operator = "And",
            Rules =
            [
                new Rule("GuardChild", "b.Items.Count() > 0"),
                new Rule("Cond", $"b.Priority >= {i}"),
            ],
        }).ToList();

        var set = new RuleSet(rules);
        var res = set.Evaluate(("b", new Basket { Priority = 5, Items = items })).ThrowIfErrors();
        Assert.Equal(6, res.Passed.Count());
        // Both shared Guard Any(...) and shared GuardChild Count() are cached as pure shared conditions.
        Assert.Equal(2, GetPureSharedConditionCount(set));
    }

    [Fact]
    public void HitPolicy_First_short_circuit_and_guard_skip_never_evaluate_unused_cse()
    {
        var items = new List<LineItem> { new() { Sku = "A", Price = 10m } };
        var countingList = new CountingLineItemList(items);

        // HitPolicy.First stops at R0 -> R1 & R2's shared Sum must NEVER run (even if Items were null!).
        var firstSet = new RuleSet(
        [
            new Rule("R0", "b.Priority == 1"),
            new Rule("R1", "b.Items.Sum(x => x.Price) > 5m"),
            new Rule("R2", "b.Items.Sum(x => x.Price) > 20m"),
        ], null, HitPolicy.First);

        var hit0 = Assert.Single(firstSet.Evaluate(("b", new Basket { Priority = 1, Items = null })).ThrowIfErrors());
        Assert.Equal("R0", hit0.RuleName);
        Assert.True(hit0.IsSuccess);

        Assert.Single(firstSet.Evaluate(("b", new Basket { Priority = 1, Items = countingList })).ThrowIfErrors());
        Assert.Equal(0, countingList.EnumerationCount);

        // Guard prevents reaching shared Sum when Items is null.
        var guardedSet = new RuleSet(
        [
            new Rule("G1", "b.Items.Sum(x => x.Price) > 5m") { Guard = "b.Items != null" },
            new Rule("G2", "b.Items.Sum(x => x.Price) > 20m") { Guard = "b.Items != null" },
        ]);

        var skipped = guardedSet.Evaluate(("b", new Basket { Items = null })).ThrowIfErrors();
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

    [Fact]
    public void Stateful_IEnumerable_and_custom_collections_are_not_cached_and_invalidate_cse()
    {
        // Stateful IEnumerable<int> generator across verbatim rules: Rule 1 sees 1 (Pass), Rule 2 sees 2 (Fail).
        var gen1 = new StatefulIntEnumerable();
        var verbatimSet = new RuleSet(
        [
            new Rule("R1", "xs.Sum() == 1"),
            new Rule("R2", "xs.Sum() == 1"),
        ]);
        var res1 = verbatimSet.Evaluate(RuleInput.Of<IEnumerable<int>>("xs", gen1)).ThrowIfErrors();
        Assert.True(res1["R1"].IsSuccess);
        Assert.False(res1["R2"].IsSuccess);
        Assert.Equal(2, gen1.EnumerationCount);

        // Stateful IEnumerable<int> across distinct subexpression rules must not be rewritten or cached.
        var gen2 = new StatefulIntEnumerable();
        var subexprSet = new RuleSet(
        [
            new Rule("R1", "xs.Sum() == 1"),
            new Rule("R2", "xs.Sum() == 2"),
        ]);
        var res2 = subexprSet.Evaluate(RuleInput.Of<IEnumerable<int>>("xs", gen2)).ThrowIfErrors();
        Assert.True(res2["R1"].IsSuccess);
        Assert.True(res2["R2"].IsSuccess);
        Assert.Equal(2, gen2.EnumerationCount);
        Assert.Equal(0, GetCseRewrittenCount(subexprSet));

        // Custom user IEnumerable<T> type (CountingEnumerable<LineItem>) is never deduplicated by CSE.
        var counting = new CountingEnumerable<LineItem>([new LineItem { Price = 25m }]);
        var customSet = new RuleSet(
        [
            new Rule("R1", "b.Lines.Sum(x => x.Price) > 10m"),
            new Rule("R2", "b.Lines.Sum(x => x.Price) > 20m"),
        ]);
        Assert.True(customSet.Evaluate(("b", new Basket { Lines = counting })).ThrowIfErrors().AllPassed);
        Assert.Equal(2, counting.EnumerationCount);
        Assert.Equal(0, GetCseRewrittenCount(customSet));

        // Stateful IEnumerable<int> that mutates another input between two pure rules must invalidate CSE.
        var basket = new Basket { Priority = 0 };
        var mutatingGen = new StatefulIntEnumerable(() => basket.Priority = 1);
        var invalidateSet = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0"),
            new Rule("Enumerate", "xs.Sum() > 0"),
            new Rule("After", "b.Priority == 0"),
        ]);
        var res3 = invalidateSet.Evaluate(("b", basket), RuleInput.Of<IEnumerable<int>>("xs", mutatingGen)).ThrowIfErrors();
        Assert.True(res3["Before"].IsSuccess);
        Assert.True(res3["Enumerate"].IsSuccess);
        Assert.False(res3["After"].IsSuccess);
    }

    [Fact]
    public void List_subclass_with_stateful_GetEnumerator_bypasses_cse_and_invalidates_cse()
    {
        // Verbatim shared condition (GetOrComputeBoolGuarded): List<int> subclass bypasses cache.
        var verbatimSet = new RuleSet(
        [
            new Rule("R1", "xs.Sum() == 1"),
            new Rule("R2", "xs.Sum() == 1"),
        ]);
        var list1 = new StatefulIntList();
        var res1 = verbatimSet.Evaluate(RuleInput.Of<List<int>>("xs", list1)).ThrowIfErrors();
        Assert.True(res1["R1"].IsSuccess);
        Assert.False(res1["R2"].IsSuccess);
        Assert.Equal(2, list1.EnumerationCount);

        // Single-slot subexpression CSE (GetOrComputeSingleGuarded): subclass bypasses cache while standard List<int> uses CSE.
        var singleSubSet = new RuleSet(
        [
            new Rule("R1", "xs.Sum() == 1"),
            new Rule("R2", "xs.Sum() == 2"),
        ]);
        var list2 = new StatefulIntList();
        var res2 = singleSubSet.Evaluate(RuleInput.Of<List<int>>("xs", list2)).ThrowIfErrors();
        Assert.True(res2["R1"].IsSuccess);
        Assert.True(res2["R2"].IsSuccess);
        Assert.Equal(2, list2.EnumerationCount);
        Assert.Equal(2, GetCseRewrittenCount(singleSubSet));

        var stdRes = singleSubSet.Evaluate(RuleInput.Of<List<int>>("xs", [1])).ThrowIfErrors();
        Assert.True(stdRes["R1"].IsSuccess);
        Assert.False(stdRes["R2"].IsSuccess);

        // Multi-slot subexpression CSE (GetOrComputeMultiGuarded): subclass bypasses cache for all slots.
        var multiSubSet = new RuleSet(
        [
            new Rule("R1", "xs.Sum() == 1 && xs.Max() == 2"),
            new Rule("R2", "xs.Sum() == 3 && xs.Max() == 4"),
            new Rule("R3", "xs.Sum() == 5"),
        ]);
        var list3 = new StatefulIntList();
        var res3 = multiSubSet.Evaluate(RuleInput.Of<List<int>>("xs", list3)).ThrowIfErrors();
        Assert.True(res3.AllPassed);
        Assert.Equal(5, list3.EnumerationCount);

        // Single-use List<int> subclass mutating b.Priority between pure rules invalidates CSE via exact-type guard.
        var basket1 = new Basket { Priority = 0 };
        basket1.Numbers = new StatefulIntList(() => basket1.Priority = 1);
        var singleRuleSet = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0"),
            new Rule("Enumerate", "b.Numbers.Sum() > 0"),
            new Rule("After", "b.Priority == 0"),
        ]);
        var res4 = singleRuleSet.Evaluate(("b", basket1)).ThrowIfErrors();
        Assert.True(res4["Before"].IsSuccess);
        Assert.True(res4["Enumerate"].IsSuccess);
        Assert.False(res4["After"].IsSuccess);

        // Unpromoted List<int> subclass short-circuiting a promoted subexpression in the same rule still invalidates CSE.
        var basket2 = new Basket { Priority = 0, Items = [new LineItem { Price = 50m }] };
        basket2.Numbers = new StatefulIntList(() => basket2.Priority = 1);
        var shortCircuitSet = new RuleSet(
        [
            new Rule("Before", "b.Priority == 0"),
            new Rule("ShortCircuit", "b.Numbers.Sum() > 100 && b.Items.Sum(x => x.Price) > 0m"),
            new Rule("Other", "b.Items.Sum(x => x.Price) > 10m"),
            new Rule("After", "b.Priority == 0"),
        ]);
        var res5 = shortCircuitSet.Evaluate(("b", basket2)).ThrowIfErrors();
        Assert.True(res5["Before"].IsSuccess);
        Assert.False(res5["ShortCircuit"].IsSuccess);
        Assert.True(res5["Other"].IsSuccess);
        Assert.False(res5["After"].IsSuccess);

        // Standard List<LineItem> vs CountingLineItemList on the SAME Basket.Items RuleSet:
        // subclass runs uncached across all 5 rules while standard List<LineItem> keeps full CSE rewriting.
        // Uses Count(predicate) (which goes through FrameLinq exact-type dispatch on both net48 and .NET 8+/10+,
        // unlike .NET Framework 4.8's Enumerable.Sum(selector) whose internal Select checks `source is List<T>`).
        var itemsSet = new RuleSet(
            Enumerable.Range(1, 5).Select(i => new Rule("R" + i, $"b.Items.Count(x => x.Price >= 10m) >= {i}")).ToList());
        var countingItems = new CountingLineItemList(
        [
            new LineItem { Price = 10m },
            new LineItem { Price = 20m },
            new LineItem { Price = 30m },
        ]);
        var subRes = itemsSet.Evaluate(("b", new Basket { Items = countingItems })).ThrowIfErrors();
        Assert.Equal(3, subRes.Passed.Count());
        Assert.Equal(5, countingItems.EnumerationCount);
        Assert.Equal(5, GetCseRewrittenCount(itemsSet));

        var stdItemsRes = itemsSet.Evaluate(("b", new Basket { Items = new List<LineItem>(countingItems) })).ThrowIfErrors();
        Assert.Equal(3, stdItemsRes.Passed.Count());
    }

    [Fact]
    public void Exact_type_guard_does_not_fault_on_short_circuited_indexed_unsealed_sources()
    {
        // Shared verbatim condition + single rule with short-circuited List<List<int>> indexer on empty outer list.
        var listSet = new RuleSet(
        [
            new Rule("R1", "lists.Count > 0 && lists[0].Sum() > 0"),
            new Rule("R2", "lists.Count > 0 && lists[0].Sum() > 0"),
            new Rule("R3", "lists.Count > 0 && lists[0].Sum() > 5"),
        ]);
        var emptyListRes = listSet.Evaluate(RuleInput.Of<List<List<int>>>("lists", [])).ThrowIfErrors();
        Assert.All(emptyListRes, r => Assert.Equal(RuleStatus.Failed, r.Status));

        var nonEmptyListRes = listSet.Evaluate(RuleInput.Of<List<List<int>>>("lists", [[3, 4]])).ThrowIfErrors();
        Assert.True(nonEmptyListRes.AllPassed);

        // Short-circuited List<int>[] array indexer on empty array.
        var arraySet = new RuleSet(
        [
            new Rule("A1", "arr.Length > 0 && arr[0].Sum() > 0"),
            new Rule("A2", "arr.Length > 0 && arr[0].Sum() > 0"),
        ]);
        var emptyArrRes = arraySet.Evaluate(RuleInput.Of<List<int>[]>("arr", [])).ThrowIfErrors();
        Assert.All(emptyArrRes, r => Assert.Equal(RuleStatus.Failed, r.Status));
    }
}
