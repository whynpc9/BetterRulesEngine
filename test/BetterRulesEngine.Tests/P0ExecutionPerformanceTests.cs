using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterRulesEngine.Tests;

/// <summary>Regression tests for Batch P0 execution/engine/action/formatter optimizations.</summary>
public class P0ExecutionPerformanceTests
{
    public sealed class ErrorModel
    {
        public string Name { get; set; } = "Alice";
        public bool Active { get; set; } = true;
        public int Count { get; set; } = 42;
        public long Big { get; set; } = 9_000_000_000L;
        public decimal Price { get; set; } = 12.50m;
        public string Missing { get; set; }
        public DateTime Created { get; set; } = new(2025, 1, 2);

        [JsonPropertyName("custom_code")]
        public string Code { get; set; } = "XY-9";

        public static string StaticTag => "STATIC";

        public string Boom => throw new InvalidOperationException("getter boom");
    }

    private sealed class AlwaysTrueLanguage : IExpressionLanguage
    {
        public int ParseCount { get; private set; }
        public Expression Parse(ExpressionSource source)
        {
            ParseCount++;
            return Expression.Constant(true);
        }
    }

    private sealed class CountingAdapter : IInputAdapter
    {
        public int Calls { get; private set; }
        public bool TryAdapt(object value, out object adapted)
        {
            Calls++;
            adapted = null;
            return false;
        }
    }

    private sealed class ShapeA { public int V { get; set; } }
    private sealed class ShapeB { public int V { get; set; } }
    private sealed class ShapeC { public int V { get; set; } }
    private sealed class ShapeD { public int V { get; set; } }
    private sealed class ShapeE { public int V { get; set; } }
    private sealed class ShapeF { public int V { get; set; } }
    private sealed class ShapeG { public int V { get; set; } }
    private sealed class ShapeH { public int V { get; set; } }
    private sealed class ShapeI { public int V { get; set; } }
    private sealed class ShapeJ { public int V { get; set; } }

    // --- P0-2: ParamsProgram & ExpressionScope sharing ---

    [Fact]
    public void Rules_without_local_params_share_scope_and_keep_distinct_languages_isolated()
    {
        var customLang = new AlwaysTrueLanguage();
        var options = new RuleEngineOptions().AddLanguage("AlwaysTrue", customLang);
        var workflow = new Workflow
        {
            WorkflowName = "W",
            Rules =
            [
                new Rule("Default1", "x > 0") { Output = "x * 2", Message = "val={x}" },
                new Rule("Default2", "x > 5") { Output = "x * 2", Message = "val={x}" },
                new Rule("Custom1", "ignored syntax !@#") { RuleExpressionType = "AlwaysTrue" },
                new Rule("Custom2", "also ignored !@#") { RuleExpressionType = "AlwaysTrue" },
                new Rule
                {
                    RuleName = "Nested",
                    Operator = "And",
                    Rules =
                    [
                        new Rule("ChildDefault", "x == 10"),
                        new Rule("ChildCustom", "not valid dynamic linq") { RuleExpressionType = "AlwaysTrue" },
                    ],
                },
            ],
        };

        var engine = new RuleEngine([workflow], options);
        Assert.Empty(engine.Validate("W", ("x", 10)));
        Assert.Equal(3, customLang.ParseCount);

        var res = engine.Evaluate("W", ("x", 10)).ThrowIfErrors();
        Assert.True(res.AllPassed);
        Assert.Equal(20, res["Default1"].Output);
        Assert.Equal("val=10", res["Default1"].Message);
        Assert.Equal(20, res["Default2"].Output);
        Assert.Equal("val=10", res["Default2"].Message);
        Assert.True(res["Custom1"].IsSuccess);
        Assert.True(res["Nested"].IsSuccess);

        var refs = engine.GetRuleReferences("W", ("x", 10));
        Assert.Contains("x", refs.Single(r => r.RuleName == "Default1").Inputs);
    }

    [Fact]
    public void Rules_under_globals_and_parent_locals_and_sequential_local_params_bind_correctly()
    {
        var workflow = new Workflow
        {
            WorkflowName = "W",
            GlobalParams = [new ScopedParam("g1", "x + 1"), new ScopedParam("g2", "g1 * 2")],
            Rules =
            [
                new Rule("UsesGlobals", "g2 == 12") { Output = "g2 + 1" },
                new Rule
                {
                    RuleName = "ParentWithLocals",
                    Operator = "And",
                    LocalParams = [new ScopedParam("x", "g2 + 3"), new ScopedParam("y", "x + 1")],
                    Rules = [new Rule("ChildNoLocals", "y == 16")],
                },
                new Rule("GuardedLocals", "b > 0")
                {
                    Guard = "a > 5",
                    LocalParams =
                    [
                        new ScopedParam("a", "x"),
                        new ScopedParam("b", "10 / (x - 5)"),
                    ],
                },
            ],
        };

        var engine = new RuleEngine([workflow]);
        Assert.Empty(engine.Validate("W", ("x", 5)));

        var res = engine.Evaluate("W", ("x", 5)).ThrowIfErrors();
        Assert.True(res["UsesGlobals"].IsSuccess);
        Assert.Equal(13, res["UsesGlobals"].Output);
        Assert.True(res["ParentWithLocals"].IsSuccess);
        Assert.Equal(RuleStatus.Skipped, res["GuardedLocals"].Status);

        var res2 = engine.Evaluate("W", ("x", 6)).ThrowIfErrors();
        Assert.True(res2["GuardedLocals"].IsSuccess);
    }

    [Fact]
    public void Guard_referencing_invalid_local_param_still_faults_cleanly()
    {
        var rules = new RuleSet(
        [
            new Rule("BadParam", "a > 0")
            {
                Guard = "bad > 0",
                LocalParams = [new ScopedParam("a", "1"), new ScopedParam("bad", "x.NoSuchProp")],
            },
        ]);

        var res = rules.Evaluate(("x", 5))["BadParam"];
        Assert.Equal(RuleStatus.Faulted, res.Status);
        Assert.IsType<RuleExpressionException>(res.Exception.InnerException);
    }

    // --- P0-3: ErrorMessage short-circuit & ErrorMessageFormatter ---

    [Fact]
    public void ErrorMessage_handles_static_text_edge_placeholders_and_fast_formatted_types()
    {
        var model = new ErrorModel();
        var json = JsonDocument.Parse("{\"nested\":\"hello\",\"num\":7,\"nil\":null}").RootElement;
        var dict = new Dictionary<string, object> { ["k"] = "dictVal" };

        var rules = new RuleSet(
        [
            new Rule("Static", "false") { ErrorMessage = "Plain static error without placeholders" },
            new Rule("Unclosed", "false") { ErrorMessage = "Broken $(m.Name without end" },
            new Rule("Multiline", "false") { ErrorMessage = "Line1 $(m.Name\nLine2 $(m.Count)" },
            new Rule("EmptyAndDots", "false") { ErrorMessage = "$() $(m.) $(m..Name) $(nope.X)" },
            new Rule("TopString", "false") { ErrorMessage = "raw=$(s) prop=$(m.Name)" },
            new Rule("Primitives", "false") { ErrorMessage = "b=$(m.Active) f=$(flag) i=$(m.Count) l=$(m.Big) d=$(m.Price)" },
            new Rule("Specials", "false") { ErrorMessage = "code=$(m.custom_code) stat=$(m.StaticTag) yr=$(m.Created.Year) boom=$(m.Boom) nil=$(m.Missing)" },
            new Rule("JsonAndDict", "false") { ErrorMessage = "j=$(j.nested)/$(j.num)/$(j.nil) d=$(d.k)" },
        ]);

        var results = rules.Evaluate(("m", model), ("s", "hi"), ("flag", false), ("j", json), ("d", dict));

        Assert.Equal("Plain static error without placeholders", results["Static"].ErrorMessage);
        Assert.Equal("Broken $(m.Name without end", results["Unclosed"].ErrorMessage);
        Assert.Equal("Line1 $(m.Name\nLine2 42", results["Multiline"].ErrorMessage);
        Assert.Equal("$() $(m.) $(m..Name) $(nope.X)", results["EmptyAndDots"].ErrorMessage);
        Assert.Equal("raw=\"hi\" prop=Alice", results["TopString"].ErrorMessage);
        Assert.Equal("b=true f=false i=42 l=9000000000 d=12.50", results["Primitives"].ErrorMessage);
        Assert.Equal("code=XY-9 stat=STATIC yr=2025 boom=$(m.Boom) nil=$(m.Missing)", results["Specials"].ErrorMessage);
        Assert.Equal("j=hello/7/$(j.nil) d=dictVal", results["JsonAndDict"].ErrorMessage);

        // Inputs dictionary still materializes all slots correctly.
        var inputs = results["Static"].Inputs;
        Assert.Equal(5, inputs.Count);
        Assert.Same(model, inputs["m"]);
        Assert.Equal("hi", inputs["s"]);
    }

    // --- P0-4: Multi-slot _fastPlans & _fastAdHocScopes + single adaptation ---

    [Fact]
    public void Multi_shape_workflows_and_adhoc_expressions_adapt_once_and_exceed_fast_cache_limit()
    {
        var adapter = new CountingAdapter();
        var engine = new RuleEngine(
            [new Workflow { WorkflowName = "W", Rules = [new Rule("R", "a.V > 0")] }],
            new RuleEngineOptions().AddInputAdapter(adapter));

        object[] shapes =
        [
            new ShapeA { V = 1 }, new ShapeB { V = 2 }, new ShapeC { V = 3 }, new ShapeD { V = 4 },
            new ShapeE { V = 5 }, new ShapeF { V = 6 }, new ShapeG { V = 7 }, new ShapeH { V = 8 },
            new ShapeI { V = 9 }, new ShapeJ { V = 10 },
        ];

        var expectedCalls = 0;
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < shapes.Length; i++)
            {
                Assert.True(engine.Evaluate("W", ("a", shapes[i]))["R"].IsSuccess);
                expectedCalls++;
                Assert.Equal(expectedCalls, adapter.Calls);

                Assert.Equal(i + 1, engine.EvaluateExpression<int>("a.V", ("a", shapes[i])));
                expectedCalls++;
                Assert.Equal(expectedCalls, adapter.Calls);
            }
        }

        // Also exercise 0, 2, 3, 4, and 5 inputs across multiple shapes.
        Assert.Equal(7, engine.EvaluateExpression<int>("7"));
        Assert.Equal(3, engine.EvaluateExpression<int>("a + b", ("a", 1), ("b", 2)));
        Assert.Equal(6, engine.EvaluateExpression<int>("a + b + c", ("a", 1), ("b", 2), ("c", 3)));
        Assert.Equal(10, engine.EvaluateExpression<int>("a + b + c + d", ("a", 1), ("b", 2), ("c", 3), ("d", 4)));
        Assert.Equal(15, engine.EvaluateExpression<int>("a + b + c + d + e", ("a", 1), ("b", 2), ("c", 3), ("d", 4), ("e", 5)));
    }

    [Fact]
    public void Multi_shape_concurrent_access_and_cache_eviction_are_thread_safe()
    {
        var engine = new RuleEngine(
            [new Workflow { WorkflowName = "W", Rules = [new Rule("R", "a.V > 0")] }],
            new RuleEngineOptions { MaxCachedExpressions = 6 });

        object[] shapes =
        [
            new ShapeA { V = 1 }, new ShapeB { V = 2 }, new ShapeC { V = 3 }, new ShapeD { V = 4 },
            new ShapeE { V = 5 }, new ShapeF { V = 6 }, new ShapeG { V = 7 }, new ShapeH { V = 8 },
            new ShapeI { V = 9 }, new ShapeJ { V = 10 },
        ];

        Parallel.For(0, 400, i =>
        {
            var s = shapes[i % shapes.Length];
            Assert.True(engine.Evaluate("W", ("a", s)).ThrowIfErrors()["R"].IsSuccess);
            Assert.Equal((i % shapes.Length) + 1, engine.EvaluateExpression<int>("a.V", ("a", s)));
        });
    }

    [Fact]
    public void CheckNames_rejects_duplicates_and_null_for_small_and_large_input_counts()
    {
        var engine = new RuleEngine();

        Assert.Throws<ArgumentException>(() => engine.EvaluateExpression<int>("a", ("a", 1), ("a", 2)));
        Assert.Throws<ArgumentException>(() => engine.EvaluateExpression<int>("a", default(RuleInput)));

        var tenUnique = Enumerable.Range(0, 10).Select(i => new RuleInput("p" + i, i)).ToArray();
        Assert.Equal(9, engine.EvaluateExpression<int>("p9", tenUnique));

        var tenDup = tenUnique.Append(new RuleInput("p3", 99)).ToArray();
        Assert.Throws<ArgumentException>(() => engine.EvaluateExpression<int>("p0", tenDup));
    }

    // --- P0-5: EvaluateRuleAction pre-extraction & ActionArguments caching ---

    [Fact]
    public async Task EvaluateRule_json_with_filter_additionalInputs_and_multiple_shapes_works()
    {
        const string json = """
        [
          {
            "WorkflowName": "Main",
            "Rules": [
              {
                "RuleName": "Entry",
                "Expression": "a.V > 0",
                "Actions": {
                  "OnSuccess": {
                    "Name": "EvaluateRule",
                    "Context": {
                      "workflowName": "Sub",
                      "ruleName": "Calc",
                      "inputFilter": ["a"],
                      "additionalInputs": [
                        { "Name": "bonus", "Expression": "a.V * 10" }
                      ]
                    }
                  }
                }
              },
              {
                "RuleName": "EmptyFilter",
                "Expression": "true",
                "Actions": {
                  "OnSuccess": {
                    "Name": "EvaluateRule",
                    "Context": {
                      "workflowName": "Sub",
                      "ruleName": "OnlyBonus",
                      "inputFilter": [],
                      "additionalInputs": [
                        { "Name": "bonus", "Expression": "a.V + 1" }
                      ]
                    }
                  }
                }
              }
            ]
          },
          {
            "WorkflowName": "Sub",
            "Rules": [
              {
                "RuleName": "Calc",
                "Expression": "a.V > 0 && bonus > 0",
                "Actions": {
                  "OnSuccess": {
                    "Name": "OutputExpression",
                    "Context": { "expression": "a.V + bonus" }
                  }
                }
              },
              {
                "RuleName": "OnlyBonus",
                "Expression": "bonus > 0",
                "Actions": {
                  "OnSuccess": {
                    "Name": "OutputExpression",
                    "Context": { "expression": "bonus" }
                  }
                }
              }
            ]
          }
        ]
        """;

        var engine = RuleEngine.FromJson(json);

        // Run with two different shapes to verify additionalInputs LateExpressions are not shared across shapes.
        var r1 = (await engine.ExecuteAsync("Main", ("a", new ShapeA { V = 3 }), ("extra", "ignored"))).ThrowIfErrors();
        Assert.Equal(33, r1["Entry"].Output);
        Assert.Equal(4, r1["EmptyFilter"].Output);

        var r2 = (await engine.ExecuteAsync("Main", ("a", new ShapeB { V = 5 }), ("extra", "ignored"))).ThrowIfErrors();
        Assert.Equal(55, r2["Entry"].Output);
        Assert.Equal(6, r2["EmptyFilter"].Output);
    }

    [Fact]
    public async Task EvaluateRule_defers_invalid_config_errors_and_respects_custom_override()
    {
        const string badJson = """
        {
          "WorkflowName": "Bad",
          "Rules": [
            {
              "RuleName": "MissingTarget",
              "Expression": "true",
              "Actions": { "OnSuccess": { "Name": "EvaluateRule", "Context": { "workflowName": "Bad" } } }
            },
            {
              "RuleName": "BadFilter",
              "Expression": "true",
              "Actions": { "OnSuccess": { "Name": "EvaluateRule", "Context": { "workflowName": "Bad", "ruleName": "MissingTarget", "inputFilter": 123 } } }
            }
          ]
        }
        """;

        var engine = RuleEngine.FromJson(badJson);
        var res = await engine.ExecuteAsync("Bad");
        Assert.IsType<ArgumentException>(res["MissingTarget"].OutputException.InnerException);
        Assert.IsType<ArgumentException>(res["BadFilter"].OutputException.InnerException);

        // Custom EvaluateRule override must NOT take the built-in fast path.
        var customCalls = 0;
        var customEngine = new RuleEngine(
            [new Workflow
            {
                WorkflowName = "W",
                Rules = [new Rule("R", "true") { Actions = new() { OnSuccess = new() { Name = "EvaluateRule", Context = new() { ["workflowName"] = "W", ["ruleName"] = "R" } } } }],
            }],
            new RuleEngineOptions().AddAction("EvaluateRule", _ => ++customCalls));

        var customRes = (await customEngine.ExecuteAsync("W")).ThrowIfErrors();
        Assert.Equal(1, customRes["R"].Output);
        Assert.Equal(1, customCalls);
    }

    [Fact]
    public async Task ActionArguments_caches_immutable_values_and_does_not_share_mutable_lists()
    {
        const string json = """
        {
          "WorkflowName": "W",
          "Rules": [
            {
              "RuleName": "R",
              "Expression": "true",
              "Actions": {
                "OnSuccess": {
                  "Name": "Inspect",
                  "Context": {
                    "count": 7,
                    "ratio": 1.25,
                    "flag": true,
                    "tags": ["a", "b"]
                  }
                }
              }
            }
          ]
        }
        """;

        var options = new RuleEngineOptions().AddAction("Inspect", ctx =>
        {
            var c1 = ctx.Arguments.Get<int>("count");
            var c2 = ctx.Arguments.Get<int>("COUNT"); // case-insensitive cache hit
            var d = ctx.Arguments.Get<decimal>("ratio");
            var f = ctx.Arguments.Get<bool>("flag");
            var list = ctx.Arguments.Get<List<string>>("tags");
            var initial = list.Count;
            list.Add("mutated"); // Must NOT corrupt subsequent executions!
            return $"{c1}/{c2}/{d.ToString(System.Globalization.CultureInfo.InvariantCulture)}/{f}/{initial}";
        });

        var engine = RuleEngine.FromJson(json, options);
        var r1 = (await engine.ExecuteAsync("W")).ThrowIfErrors()["R"].Output;
        var r2 = (await engine.ExecuteAsync("W")).ThrowIfErrors()["R"].Output;
        Assert.Equal("7/7/1.25/True/2", r1);
        Assert.Equal("7/7/1.25/True/2", r2);
    }

    // --- P0-7: EvaluateUntilHit (rules[0] + ArrayPool) & EvaluateTable ---

    [Fact]
    public void EvaluateUntilHit_handles_first_hit_late_hit_no_hit_cancellation_and_nested_undecided()
    {
        var rules = Enumerable.Range(0, 60).Select(i => new Rule("R" + i, $"x == {i}")).ToList();
        var set = new RuleSet(rules, null, HitPolicy.First);

        // Hit at index 0 (fast path without ArrayPool)
        var hit0 = Assert.Single(set.Evaluate(("x", 0)).ThrowIfErrors());
        Assert.Equal("R0", hit0.RuleName);
        Assert.True(hit0.IsSuccess);

        // Hit at index 1 and index 55 (ArrayPool path)
        var hit1 = set.Evaluate(("x", 1)).ThrowIfErrors();
        Assert.Equal(2, hit1.Count);
        Assert.True(hit1[1].IsSuccess);

        var hit55 = set.Evaluate(("x", 55)).ThrowIfErrors();
        Assert.Equal(56, hit55.Count);
        Assert.True(hit55[55].IsSuccess);

        // No hit across all 60 rules
        var miss = set.Evaluate(("x", -1)).ThrowIfErrors();
        Assert.Equal(60, miss.Count);
        Assert.False(miss.AnyPassed);

        // Cancellation mid-way must not corrupt pooled arrays for subsequent runs.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => set.Evaluate([("x", 55)], cts.Token));
        Assert.Equal(56, set.Evaluate(("x", 55)).ThrowIfErrors().Count);

        // Nested And/Or undecided semantics under HitPolicy.First
        var nested = new RuleSet(
        [
            new Rule
            {
                RuleName = "DecidedAnd",
                Operator = "And",
                Rules = [new Rule("Fails", "false"), new Rule("Faults", "1 / x > 0")],
            },
            new Rule
            {
                RuleName = "UndecidedOr",
                Operator = "Or",
                Rules = [new Rule("Fails", "false"), new Rule("Faults", "1 / x > 0")],
            },
            new Rule("NeverReached", "true"),
        ], null, HitPolicy.First);

        var nestedRes = nested.Evaluate(("x", 0));
        Assert.Equal(["DecidedAnd", "UndecidedOr"], nestedRes.Select(r => r.RuleName));
    }

    [Fact]
    public void EvaluateTable_first_collect_unique_report_hits_and_errors_accurately()
    {
        DecisionTable MakeTable(HitPolicy policy) => new()
        {
            HitPolicy = policy,
            Inputs = ["x"],
            Outputs = ["Out"],
            Rows =
            [
                new DecisionRow("R1", ["== 1"], ["10"]),
                new DecisionRow("R2", ["> 0"], ["20"]),
                new DecisionRow("R3", ["10 / _ > 0"], ["30"]),
            ],
        };

        // First: row 1 matches immediately; row 3 div-by-zero not reached.
        var firstEngine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = MakeTable(HitPolicy.First) }]);
        var h1 = firstEngine.EvaluateTable("T", ("x", 1));
        var singleHit = Assert.Single(h1);
        Assert.Equal(10, singleHit.Get<int>("Out"));
        Assert.Single(h1.Results);

        // First: row 3 faults on x == 0 -> must throw AggregateException.
        Assert.Throws<AggregateException>(() => firstEngine.EvaluateTable("T", ("x", 0)));

        // First: output expression error on matching row -> must throw AggregateException.
        var badOutTable = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["x"],
            Outputs = ["Out"],
            Rows = [new DecisionRow("R1", ["== 0"], ["10 / x"])],
        };
        Assert.Throws<AggregateException>(() => badOutTable.Evaluate(("x", 0)));

        // Collect: returns all hits for x == 1, throws on x == 0.
        var collectEngine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = MakeTable(HitPolicy.Collect) }]);
        var hc = collectEngine.EvaluateTable("T", ("x", 1));
        Assert.Equal(3, hc.Count);
        Assert.Throws<AggregateException>(() => collectEngine.EvaluateTable("T", ("x", 0)));

        // Unique: throws DecisionConflictException when >1 match, AggregateException on fault.
        var uniqueEngine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = MakeTable(HitPolicy.Unique) }]);
        Assert.Throws<DecisionConflictException>(() => uniqueEngine.EvaluateTable("T", ("x", 1)));
        Assert.Throws<AggregateException>(() => uniqueEngine.EvaluateTable("T", ("x", 0)));
    }
}
