namespace BetterRulesEngine.Tests;

public class P1TablePerformanceTests
{
    private static Order MakeOrder(decimal total, int qty, string number = "A", int lines = 2, bool onHold = false, decimal? deposit = null) =>
        new()
        {
            Total = total,
            Quantity = qty,
            Number = number,
            OnHold = onHold,
            Deposit = deposit,
            Lines = lines < 0 ? null : Enumerable.Range(0, lines).Select(i => new OrderLine { Position = i }).ToList(),
        };

    [Fact]
    public void Large_table_1000_rows_first_collect_unique_and_lazy_results()
    {
        const int rowCount = 1000;
        var rows = Enumerable.Range(0, rowCount)
            .Select(i => new DecisionRow($"R{i}", [$"[{i}..{i + 1})", "> 5", "< 5"], [$"\"L{i}\"", $"{i}m", ""]))
            .ToList();

        var firstTable = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Total", "order.Quantity", "order.Lines.Count"],
            Outputs = ["Label", "Cost", "Note"],
            Rows = rows,
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = firstTable }]);

        // Row 1 hit
        var r0 = engine.EvaluateTable("T", ("order", MakeOrder(0m, 10, lines: 2)));
        var hit0 = Assert.Single(r0);
        Assert.Equal((1, "R0", "L0", 0m), (hit0.RowNumber, hit0.Row, hit0.Get<string>("Label"), hit0.Get<decimal>("Cost")));
        Assert.Equal(0, hit0.Get<int>("Cost"));
        Assert.Equal(0d, hit0.Get<double>("Cost"));
        Assert.Null(hit0.Get<string>("Note"));
        Assert.Null(hit0.Get<int?>("Note"));
        Assert.Equal("R0: Label = L0, Cost = 0, Note = ", hit0.ToString());
        Assert.Single(r0.Results);
        Assert.Same(hit0.Result, r0.Results[0]);
        Assert.True(hit0.Result.IsSuccess);
        Assert.NotNull(hit0.Result.Output);

        // Last row hit (row 1000)
        var rLast = engine.EvaluateTable("T", ("order", MakeOrder(999.5m, 10, lines: 2)));
        var hitLast = Assert.Single(rLast);
        Assert.Equal((1000, "R999", "L999", 999m), (hitLast.RowNumber, hitLast.Row, hitLast["label"], hitLast.Get<decimal>("cost")));
        Assert.Equal(999, hitLast.Get<int>("Cost"));
        Assert.Equal(999L, hitLast.Get<long>("Cost"));
        Assert.Equal(999f, hitLast.Get<float>("Cost"));
        Assert.Equal(3, hitLast.Values.Count);
        Assert.Equal("L999", hitLast.Values["LABEL"]);
        Assert.Equal(1000, rLast.Results.Count);
        Assert.Same(hitLast.Result, rLast.Results[999]);
        Assert.Equal(RuleStatus.Failed, rLast.Results[0].Status);
        Assert.Equal(RuleStatus.Failed, rLast.Results[998].Status);
        Assert.Throws<KeyNotFoundException>(() => hitLast["Missing"]);

        // No match (below lower bound, at upper bound, failing col 1, failing col 2)
        foreach (var miss in new[]
        {
            MakeOrder(-0.01m, 10, lines: 2),
            MakeOrder(1000m, 10, lines: 2),
            MakeOrder(500.5m, 5, lines: 2),
            MakeOrder(500.5m, 10, lines: 5),
        })
        {
            var empty = engine.EvaluateTable("T", ("order", miss));
            Assert.Empty(empty);
            Assert.Null(empty.FirstHit);
            Assert.Equal(1000, empty.Results.Count);
            Assert.All(empty.Results, res => Assert.Equal(RuleStatus.Failed, res.Status));
        }

        // Unique policy on 1000 rows: single hit succeeds, conflict throws with all hits.
        var uniqueRows = rows.Select(r => new DecisionRow(r.Name, r.When, r.Then)).ToList();
        uniqueRows.Add(new DecisionRow("Overlap", ["[500..501)", "> 5", "< 5"], ["\"Dup\"", "9999m", ""]));
        var uniqueTable = new DecisionTable
        {
            HitPolicy = HitPolicy.Unique,
            Inputs = ["order.Total", "order.Quantity", "order.Lines.Count"],
            Outputs = ["Label", "Cost", "Note"],
            Rows = uniqueRows,
        };
        var uEngine = new RuleEngine([new Workflow { WorkflowName = "U", DecisionTable = uniqueTable }]);
        var uSingle = uEngine.EvaluateTable("U", ("order", MakeOrder(10.5m, 10, lines: 2)));
        Assert.Equal(11, Assert.Single(uSingle).RowNumber);
        Assert.Equal(1001, uSingle.Results.Count);

        var conflict = Assert.Throws<DecisionConflictException>(() => uEngine.EvaluateTable("U", ("order", MakeOrder(500.5m, 10, lines: 2))));
        Assert.Equal([501, 1001], conflict.Hits.Select(h => h.RowNumber));
        Assert.Equal(["L500", "Dup"], conflict.Hits.Select(h => h.Get<string>("Label")));

        // Collect policy returns both hits in table order.
        uniqueTable.HitPolicy = HitPolicy.Collect;
        var cEngine = new RuleEngine([new Workflow { WorkflowName = "C", DecisionTable = uniqueTable }]);
        var collected = cEngine.EvaluateTable("C", ("order", MakeOrder(500.5m, 10, lines: 2)));
        Assert.Equal([501, 1001], collected.Select(h => h.RowNumber));
        Assert.Equal(1001, collected.Results.Count);
        Assert.Same(collected[0].Result, collected.Results[500]);
        Assert.Same(collected[1].Result, collected.Results[1000]);
    }

    [Fact]
    public void String_bool_and_nullable_indexes_work_for_both_small_and_wide_tables()
    {
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>();
            for (var i = 0; i < padRows; i++)
            {
                rows.Add(new DecisionRow($"Pad{i}", [$"\"P{i}\"", "true", $"{i + 1000}"], [$"\"P{i}\""]));
            }

            rows.Add(new DecisionRow("EU", ["\"DE\", \"FR\"", "false", ">= 100"], ["\"EU\""]));
            rows.Add(new DecisionRow("NullNum", ["null", "", "!= null"], ["\"NullNum\""]));
            rows.Add(new DecisionRow("NotUS", ["!= \"US\"", "true", "null"], ["\"NotUS\""]));
            rows.Add(new DecisionRow("Fallback", ["", "", ""], ["\"Other\""]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["order.Number", "order.OnHold", "order.Deposit"],
                Outputs = ["Tag"],
                Rows = rows,
            };
            var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);

            Assert.Equal("EU", engine.EvaluateTable("T", ("order", MakeOrder(0, 0, "FR", onHold: false, deposit: 150m))).FirstHit!.Get<string>("Tag"));
            Assert.Equal("NullNum", engine.EvaluateTable("T", ("order", MakeOrder(0, 0, null, onHold: true, deposit: 5m))).FirstHit!.Get<string>("Tag"));
            Assert.Equal("NotUS", engine.EvaluateTable("T", ("order", MakeOrder(0, 0, "JP", onHold: true, deposit: null))).FirstHit!.Get<string>("Tag"));
            // US with OnHold=true and Deposit=null must NOT match NotUS (because != "US" is false), falls to Fallback.
            Assert.Equal("Fallback", engine.EvaluateTable("T", ("order", MakeOrder(0, 0, "US", onHold: true, deposit: null))).FirstHit!.Row);
            // Null number with OnHold=true and Deposit=null: NullNum needs deposit != null (false), NotUS checks null != "US" (true!) -> NotUS.
            Assert.Equal("NotUS", engine.EvaluateTable("T", ("order", MakeOrder(0, 0, null, onHold: true, deposit: null))).FirstHit!.Get<string>("Tag"));
        }
    }

    [Fact]
    public void Fault_barriers_above_and_below_match_and_complex_column_ordering_are_preserved()
    {
        // 1. Broken row BELOW a match on HitPolicy.First must NOT throw (both <=64 and >64 rows).
        foreach (var extra in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("Hit", [">= 100", "> 0"], ["10m"]),
            };
            for (var i = 0; i < extra; i++) rows.Add(new DecisionRow($"Mid{i}", [$"{i}", "> 0"], [$"{i}m"]));
            rows.Add(new DecisionRow("Broken", ["== order.Nope", "> 0"], ["99m"]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["order.Total", "order.Quantity"],
                Outputs = ["Cost"],
                Rows = rows,
            };
            var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);

            // Matches Row 1 -> never reaches Broken.
            Assert.Equal(10m, engine.EvaluateTable("T", ("order", MakeOrder(200m, 5))).FirstHit!.Get<decimal>("Cost"));

            // Misses Row 1 and Mid* -> reaches Broken -> throws DecisionCellException!
            var err = Assert.Throws<AggregateException>(() => engine.EvaluateTable("T", ("order", MakeOrder(-1m, 5))));
            Assert.IsType<DecisionCellException>(Assert.Single(err.InnerExceptions));
        }

        // 2. Broken cell in Col 1 of Row 1 MUST fault even when indexed Col 0 of Row 1 is false.
        var brokenCol1 = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Total", "order.Quantity"],
            Outputs = ["Cost"],
            Rows =
            [
                new("BadRow", [">= 1000", "== order.Nope"], ["1m"]),
                new("CatchAll", ["", ""], ["2m"]),
            ],
        };
        var exBad = Assert.Throws<AggregateException>(() => brokenCol1.Evaluate(("order", MakeOrder(1m, 1))));
        Assert.IsType<DecisionCellException>(Assert.Single(exBad.InnerExceptions));

        // 3. Complex cell in Col 0 followed by indexed cell in Col 1:
        //    - When Col 0 throws (null), Col 1 must NOT skip Row 1.
        //    - When Col 0 passes, Col 1 MUST STILL be evaluated (must not match if Col 1 is false!).
        var complexThenIndexed = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Number", "order.Quantity"],
            Outputs = ["Tag"],
            Rows =
            [
                new("ComplexRow", ["_.StartsWith(\"N\")", "> 10"], ["\"A\""]),
                new("Other", ["", ""], ["\"B\""]),
            ],
        };
        var ctiEngine = new RuleEngine([new Workflow { WorkflowName = "CTI", DecisionTable = complexThenIndexed }]);
        Assert.Equal("A", ctiEngine.EvaluateTable("CTI", ("order", MakeOrder(0, 20, "N1"))).FirstHit!.Get<string>("Tag"));
        Assert.Equal("B", ctiEngine.EvaluateTable("CTI", ("order", MakeOrder(0, 5, "N1"))).FirstHit!.Get<string>("Tag"));
        var nullErr = Assert.Throws<AggregateException>(() => ctiEngine.EvaluateTable("CTI", ("order", MakeOrder(0, 5, null))));
        Assert.IsType<NullReferenceException>(Assert.IsType<DecisionCellException>(Assert.Single(nullErr.InnerExceptions)).InnerException);

        // 4. Indexed Col 0 followed by throwing complex Col 1: when Col 0 is false, short-circuits and does NOT throw.
        var indexedThenComplex = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Quantity", "order.Number"],
            Outputs = ["Tag"],
            Rows =
            [
                new("Guarded", ["> 10", "_.StartsWith(\"N\")"], ["\"A\""]),
                new("Other", ["", ""], ["\"B\""]),
            ],
        };
        Assert.Equal("B", indexedThenComplex.Evaluate(("order", MakeOrder(0, 5, null))).FirstHit!.Get<string>("Tag"));
        Assert.Throws<AggregateException>(() => indexedThenComplex.Evaluate(("order", MakeOrder(0, 20, null))));

        // 5. Unique policy with matching Row 1 and throwing row later must report the fault.
        var uniqueRows = Enumerable.Range(0, 80)
            .Select(i => new DecisionRow($"R{i}", [$"{i}"], [$"{i}"]))
            .ToList();
        uniqueRows.Add(new DecisionRow("Fault", ["10 / _ > 1"], ["0"]));
        var uniqueFault = new DecisionTable { HitPolicy = HitPolicy.Unique, Inputs = ["x"], Outputs = ["O"], Rows = uniqueRows };
        Assert.Throws<AggregateException>(() => uniqueFault.Evaluate(("x", 0)));
    }

    [Fact]
    public void Throwing_column_after_wildcard_match_does_not_throw()
    {
        // Row 1 matches on order.Total >= 1000 and has wildcard on order.Lines.Count.
        // When order.Lines is null, Row 1 must match without throwing NullReferenceException!
        var rows = new List<DecisionRow>
        {
            new("VIP", [">= 1000", ""], ["\"VIP\""]),
        };
        for (var i = 0; i < 70; i++)
        {
            rows.Add(new DecisionRow($"Tier{i}", [$"{i}", "> 0"], [$"\"T{i}\""]));
        }

        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Total", "order.Lines.Count"],
            Outputs = ["Tier"],
            Rows = rows,
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);

        Assert.Equal("VIP", engine.EvaluateTable("T", ("order", MakeOrder(1500m, 1, lines: -1))).FirstHit!.Get<string>("Tier"));
        // When order.Total = 5 (misses VIP and matches Tier5 on Col 0), Col 1 throws NullReferenceException.
        var err = Assert.Throws<AggregateException>(() => engine.EvaluateTable("T", ("order", MakeOrder(5m, 1, lines: -1))));
        Assert.IsType<NullReferenceException>(Assert.IsType<DecisionCellException>(Assert.Single(err.InnerExceptions)).InnerException);
    }

    [Fact]
    public void Dynamic_outputs_empty_outputs_and_output_faults_behave_identically()
    {
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Total", "order.Quantity"],
            Outputs = ["Label", "Fee"],
            Rows =
            [
                new("Empty", ["< 0", ""], ["", ""]),
                new("Dynamic", ["[0..100)", "> 0"], ["\"Dyn\"", "order.Total * 0.1m"]),
                new("DivZero", ["[100..200)", ""], ["\"Bad\"", "100 / order.Quantity"]),
                new("BadCompile", [">= 200", ""], ["\"Bad\"", "order.Nope"]),
            ],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);

        // Empty outputs -> null values and Result.Output == null.
        var emptyHit = engine.EvaluateTable("T", ("order", MakeOrder(-5m, 1))).FirstHit!;
        Assert.Null(emptyHit["Label"]);
        Assert.Null(emptyHit["Fee"]);
        Assert.Null(emptyHit.Result.Output);

        // Dynamic output -> computed accurately and Result.Output populated on demand.
        var dynHit = engine.EvaluateTable("T", ("order", MakeOrder(50m, 2))).FirstHit!;
        Assert.Equal("Dyn", dynHit.Get<string>("Label"));
        Assert.Equal(5.0m, dynHit.Get<decimal>("Fee"));
        Assert.NotNull(dynHit.Result.Output);

        // Runtime output error -> throws DecisionCellException.
        var divErr = Assert.Throws<AggregateException>(() => engine.EvaluateTable("T", ("order", MakeOrder(150m, 0))));
        var divCell = Assert.IsType<DecisionCellException>(Assert.Single(divErr.InnerExceptions));
        Assert.True(divCell.IsOutput);
        Assert.Equal("Fee", divCell.Column);

        // Compile output error on reached row -> throws RuleException wrapping RuleExpressionException.
        var cmpErr = Assert.Throws<AggregateException>(() => engine.EvaluateTable("T", ("order", MakeOrder(250m, 1))));
        var cmpRuleErr = Assert.IsType<RuleException>(Assert.Single(cmpErr.InnerExceptions));
        Assert.Equal("BadCompile", cmpRuleErr.RuleName);
        Assert.IsType<RuleExpressionException>(cmpRuleErr.InnerException);
    }

    [Fact]
    public void Double_and_float_NaN_and_cancellation_and_concurrency_are_handled_correctly()
    {
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.Collect,
            Inputs = ["d"],
            Outputs = ["Tag"],
            Rows =
            [
                new("LT", ["< 0"], ["\"LT\""]),
                new("GE", [">= 0"], ["\"GE\""]),
                new("NE", ["!= 0"], ["\"NE\""]),
                new("Wild", [""], ["\"Wild\""]),
            ],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);

        var nanHits = engine.EvaluateTable("T", ("d", double.NaN));
        Assert.Equal(["NE", "Wild"], nanHits.Select(h => h.Row));

        var floatTable = new DecisionTable
        {
            HitPolicy = HitPolicy.Collect,
            Inputs = ["f"],
            Outputs = ["Tag"],
            Rows = Enumerable.Range(0, 70)
                .Select(i => new DecisionRow($"R{i}", [$"[{i}..{i + 1})"], [$"\"{i}\""]))
                .Concat([new DecisionRow("NE", ["!= 5f"], ["\"NE\""]), new DecisionRow("Wild", [""], ["\"Wild\""])])
                .ToList(),
        };
        var fEngine = new RuleEngine([new Workflow { WorkflowName = "F", DecisionTable = floatTable }]);
        var fNan = fEngine.EvaluateTable("F", ("f", float.NaN));
        Assert.Equal(["NE", "Wild"], fNan.Select(h => h.Row));

        // Pre-canceled CancellationToken throws OperationCanceledException.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => engine.EvaluateTable("T", [("d", 1.0)], cts.Token));

        // Concurrent evaluation + lazy Results/Result materialization.
        var bigTable = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["x"],
            Outputs = ["Y"],
            Rows = Enumerable.Range(0, 200).Select(i => new DecisionRow(null, [$"[{i}..{i + 1})"], [$"{i}m"])).ToList(),
        };
        var bigEngine = new RuleEngine([new Workflow { WorkflowName = "B", DecisionTable = bigTable }]);
        Parallel.For(0, 2000, i =>
        {
            var idx = i % 200;
            var res = bigEngine.EvaluateTable("B", ("x", idx + 0.5m));
            var hit = res.FirstHit!;
            Assert.Equal(idx + 1, hit.RowNumber);
            Assert.Equal(idx, hit.Get<int>("Y"));
            if (i % 17 == 0)
            {
                Assert.Equal(idx + 1, res.Results.Count);
                Assert.Same(hit.Result, res.Results[idx]);
            }
        });
    }

    [Fact]
    public void TableAnalyzer_interval_and_fast_unreachable_match_brute_force_on_random_tables()
    {
        var random = new Random(42);
        string[] decimals = ["", "< 0", "[0..2)", "[1..3]", ">= 2", "0, 2", "!= 1", "null", "[3..1]"];
        string[] texts = ["", "\"a\"", "\"b\", null", "!= \"a\"", "null"];
        string[] flags = ["", "true", "false", "null"];
        var values = (from x in new decimal?[] { null, -1m, 0m, 0.5m, 1m, 1.5m, 2m, 2.5m, 3m, 4m }
                      from s in new[] { null, "a", "b", "c" }
                      from f in new bool?[] { null, true, false }
                      select new RuleInput[] { RuleInput.Of("x", x), RuleInput.Of("s", s), RuleInput.Of("f", f) }).ToList();
        var domains = new Dictionary<string, string>
        {
            ["x"] = "[-1..4], null",
            ["s"] = "\"a\", \"b\", \"c\", null",
        };

        foreach (var policy in new[] { HitPolicy.First, HitPolicy.Unique, HitPolicy.Collect })
        {
            for (var run = 0; run < 60; run++)
            {
                var rows = Enumerable.Range(0, random.Next(1, 8))
                    .Select(_ => new[] { decimals[random.Next(decimals.Length)], texts[random.Next(texts.Length)], flags[random.Next(flags.Length)] })
                    .ToArray();
                var collectTable = new DecisionTable
                {
                    HitPolicy = HitPolicy.Collect,
                    Inputs = ["x", "s", "f"],
                    Rows = rows.Select(r => new DecisionRow(null, r, [])).ToList(),
                };
                var evalEngine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = collectTable }]);
                var matches = values.Select(v => evalEngine.Evaluate("T", v).ThrowIfErrors().Select(r => r.IsSuccess).ToArray()).ToList();

                var analyzedTable = new DecisionTable
                {
                    HitPolicy = policy,
                    Inputs = ["x", "s", "f"],
                    Rows = rows.Select(r => new DecisionRow(null, r, [])).ToList(),
                };
                var analysis = analyzedTable.Analyze(domains, values[0]);
                Assert.True(analysis.IsConclusive);

                var missed = values.Where((_, i) => !matches[i].Contains(true)).ToList();
                Assert.Equal(missed.Count > 0, analysis.Findings.Any(f => f.Kind == TableFindingKind.Gap));

                bool Reaches(int r) => matches.Any(m => m[r] && (policy != HitPolicy.First || !m.Take(r).Contains(true)));
                var expectedUnreachable = Enumerable.Range(0, rows.Length).Where(r => !Reaches(r)).Select(r => r + 1).ToList();
                var actualUnreachable = analysis.Findings.Where(f => f.Kind == TableFindingKind.Unreachable).Select(f => f.RowNumbers[0]).ToList();
                Assert.Equal(expectedUnreachable, actualUnreachable);

                var expectedOverlaps = (from b in Enumerable.Range(0, rows.Length)
                                        from a in Enumerable.Range(0, b)
                                        where policy != HitPolicy.Collect && !expectedUnreachable.Contains(a + 1) && !expectedUnreachable.Contains(b + 1)
                                              && matches.Any(m => m[a] && m[b])
                                        where policy != HitPolicy.First || matches.Any(m => m[a] && !m[b])
                                        select (a + 1, b + 1)).ToList();
                var actualOverlaps = analysis.Findings.Where(f => f.Kind == TableFindingKind.Overlap)
                    .Select(f => (f.RowNumbers[0], f.RowNumbers[1])).ToList();
                Assert.Equal(expectedOverlaps, actualOverlaps);
            }
        }
    }

    [Fact]
    public void TableAnalyzer_multi_row_coverage_and_deterministic_gap_order()
    {
        // Multi-row coverage under First (row 3 covered only by union of rows 1 and 2 across 2 columns).
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["x", "s"],
            Rows =
            [
                new("R1", ["< 5", "\"A\""], []),
                new("R2", [">= 5", "\"A\""], []),
                new("Covered", ["[2..8]", "\"A\""], []),
                new("Rest", ["", ""], []),
            ],
        };
        var analysis = table.Analyze(RuleInput.OfType("x", typeof(int)), RuleInput.OfType("s", typeof(string)));
        Assert.True(analysis.IsConclusive);
        var finding = Assert.Single(analysis.Findings);
        Assert.Equal(TableFindingKind.Unreachable, finding.Kind);
        Assert.Equal([3], finding.RowNumbers);
        Assert.Contains("rows above it already match everything it does", finding.Message);

        // Deterministic gap ordering preserved in table column order.
        var gapRows = Enumerable.Range(0, 100).Select(i => new DecisionRow(null, [$"{i}", "> 5"], [])).ToList();
        var gapTable = new DecisionTable { HitPolicy = HitPolicy.First, Inputs = ["x", "n"], Rows = gapRows };
        var gapAnalysis = gapTable.Analyze(
            new Dictionary<string, string> { ["x"] = "[-1..99]" },
            RuleInput.OfType("x", typeof(int)),
            RuleInput.OfType("n", typeof(int)));
        Assert.Equal(
            ["Gap: No row matches when `x` is -1.", "Gap: No row matches when `n` is 4."],
            gapAnalysis.Findings.Select(f => f.ToString()));
    }

    public sealed class SideEffectProbe
    {
        public int Calls;
        public int NextValue() => ++Calls;
        public int FailOnce() => ++Calls == 1 ? throw new InvalidOperationException("global boom") : 10;
        public int CountCall() => ++Calls;
    }

    [Fact]
    public void DecisionHit_Result_does_not_reevaluate_outputs_after_input_mutation_or_side_effects()
    {
        var order = MakeOrder(100m, 2);
        var probe = new SideEffectProbe();
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Total"],
            Outputs = ["Fee", "Seq", "Empty"],
            Rows = [new("Match", [">= 50"], ["order.Total * 0.1m", "probe.NextValue()", ""])],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);

        var result = engine.EvaluateTable("T", ("order", order), ("probe", probe));
        var hit = Assert.Single(result);
        Assert.Equal(1, probe.Calls);
        Assert.Equal(10.0m, hit.Get<decimal>("Fee"));
        Assert.Equal(1, hit.Get<int>("Seq"));
        Assert.Null(hit["Empty"]);

        // Mutate input after EvaluateTable, then materialize Result and Results.
        order.Total = 9999m;
        var ruleResult = hit.Result;
        Assert.Equal(1, probe.Calls); // Must NOT re-execute output expression!
        Assert.NotNull(ruleResult.Output);
        var outType = ruleResult.Output.GetType();
        Assert.Equal(10.0m, outType.GetProperty("Fee")!.GetValue(ruleResult.Output));
        Assert.Equal(1, outType.GetProperty("Seq")!.GetValue(ruleResult.Output));
        Assert.Null(outType.GetProperty("Empty")); // Empty cell omitted just like Dynamic LINQ new(...)

        var allResults = result.Results;
        Assert.Single(allResults);
        Assert.Same(ruleResult, allResults[0]);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public void GlobalParams_run_only_once_when_failing_or_falling_back()
    {
        // Case A: failing-once GlobalParam must fail on EvaluateTable and NOT be masked by a second RunGlobals call.
        var failProbe = new SideEffectProbe();
        var failingWf = new Workflow
        {
            WorkflowName = "G1",
            GlobalParams = [new ScopedParam("g", "probe.FailOnce()")],
            DecisionTable = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["g"],
                Outputs = ["Out"],
                Rows = [new("R1", [">= 0"], ["1"])],
            },
        };
        var engine1 = new RuleEngine([failingWf], new RuleEngineOptions { ExplainErrors = false });
        var agg = Assert.Throws<AggregateException>(() => engine1.EvaluateTable("G1", ("probe", failProbe)));
        var inner = Assert.IsType<RuleException>(Assert.Single(agg.InnerExceptions));
        Assert.Equal("global boom", inner.InnerException!.Message);
        Assert.Equal(1, failProbe.Calls);

        // Case B: succeeding side-effecting GlobalParam + later column throw triggering fallback -> RunGlobals still runs ONCE!
        var countProbe = new SideEffectProbe();
        var fallbackWf = new Workflow
        {
            WorkflowName = "G2",
            GlobalParams = [new ScopedParam("g", "probe.CountCall()")],
            DecisionTable = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["g", "order.Lines.Count"],
                Outputs = ["Out"],
                Rows =
                [
                    new("VIP", [">= 1", ""], ["\"VIP\""]),
                    new("Other", ["", "> 0"], ["\"Other\""]),
                ],
            },
        };
        var engine2 = new RuleEngine([fallbackWf], new RuleEngineOptions { ExplainErrors = false });
        // order.Lines is null -> col 1 throws during indexed lookup -> falls back to EvaluateTableFallback -> matches VIP without re-running GlobalParams!
        var res = engine2.EvaluateTable("G2", ("probe", countProbe), ("order", MakeOrder(10m, 1, lines: -1)));
        Assert.Equal("VIP", Assert.Single(res).Get<string>("Out"));
        Assert.Equal(1, countProbe.Calls);
    }

    [Fact]
    public void Float_column_handles_int_MinValue_literal_without_overflow()
    {
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["f"],
            Outputs = ["Tag"],
            Rows =
            [
                new("Min", ["<= -2147483648"], ["\"Min\""]),
                new("Rest", ["> -2147483648"], ["\"Rest\""]),
            ],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "F", DecisionTable = table }]);
        Assert.Equal("Min", engine.EvaluateTable("F", ("f", -3e9f)).FirstHit!.Get<string>("Tag"));
        Assert.Equal("Rest", engine.EvaluateTable("F", ("f", 0f)).FirstHit!.Get<string>("Tag"));

        var analysis = engine.AnalyzeTable("F", RuleInput.OfType("f", typeof(float)));
        Assert.True(analysis.IsConclusive);
        Assert.Empty(analysis.Findings);

        var nullableTable = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["f"],
            Outputs = ["Tag"],
            Rows =
            [
                new("Null", ["null"], ["\"Null\""]),
                new("Min", ["<= -2147483648"], ["\"Min\""]),
                new("Rest", ["> -2147483648"], ["\"Rest\""]),
            ],
        };
        var nEngine = new RuleEngine([new Workflow { WorkflowName = "FN", DecisionTable = nullableTable }]);
        Assert.Equal("Null", nEngine.EvaluateTable("FN", RuleInput.Of<float?>("f", null)).FirstHit!.Get<string>("Tag"));
        Assert.Equal("Min", nEngine.EvaluateTable("FN", RuleInput.Of<float?>("f", -3e9f)).FirstHit!.Get<string>("Tag"));
        Assert.Equal("Rest", nEngine.EvaluateTable("FN", RuleInput.Of<float?>("f", 1f)).FirstHit!.Get<string>("Tag"));

        var nAnalysis = nEngine.AnalyzeTable("FN", RuleInput.OfType("f", typeof(float?)));
        Assert.True(nAnalysis.IsConclusive);
        Assert.Empty(nAnalysis.Findings);
    }

    public static class StaticCounter
    {
        private static int _next;
        public static int Next => Interlocked.Increment(ref _next);
    }

    public sealed class MutablePriority
    {
        public int Priority { get; set; }
        public int SetPriority(int value) { Priority = value; return value; }
        public bool SetPriorityAndMatch(int value) { Priority = value; return true; }
    }

    [Fact]
    public void Non_constant_static_outputs_are_not_folded_across_evaluations()
    {
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["x"],
            Outputs = ["Id", "Seq"],
            Rows = [new("R1", [">= 0"], ["Guid.NewGuid()", "StaticCounter.Next"])],
        };
        var options = new RuleEngineOptions().AddTypes(typeof(Guid), typeof(StaticCounter));
        var engine = new RuleEngine([new Workflow { WorkflowName = "NC", DecisionTable = table }], options);

        var h1 = Assert.Single(engine.EvaluateTable("NC", ("x", 1)));
        var h2 = Assert.Single(engine.EvaluateTable("NC", ("x", 1)));

        var id1 = h1.Get<Guid>("Id");
        var id2 = h2.Get<Guid>("Id");
        Assert.NotEqual(id1, id2);

        var seq1 = h1.Get<int>("Seq");
        var seq2 = h2.Get<int>("Seq");
        Assert.NotEqual(seq1, seq2);

        // Materializing Result must still return the originally evaluated values without re-evaluating.
        Assert.Equal(id1, h1.Result.Output!.GetType().GetProperty("Id")!.GetValue(h1.Result.Output));
        Assert.Equal(seq1, h1.Result.Output.GetType().GetProperty("Seq")!.GetValue(h1.Result.Output));
    }

    [Fact]
    public void Mutating_outputs_or_conditions_preserve_sequential_evaluation_in_narrow_and_wide_tables()
    {
        // Collect & Unique with wildcard row 1 whose output mutates b.Priority to 1, followed by row 2 testing b.Priority == 1.
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("Mutate", [""], ["b.SetPriority(1)"]),
            };
            for (var i = 0; i < padRows; i++)
            {
                rows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}"], ["0"]));
            }

            rows.Add(new DecisionRow("SeeMutated", ["1"], ["2"]));

            var collectTable = new DecisionTable
            {
                HitPolicy = HitPolicy.Collect,
                Inputs = ["b.Priority"],
                Outputs = ["Out"],
                Rows = rows,
            };
            var collectEngine = new RuleEngine([new Workflow { WorkflowName = "C", DecisionTable = collectTable }]);
            var b1 = new MutablePriority { Priority = 0 };
            var hits = collectEngine.EvaluateTable("C", ("b", b1));
            Assert.Equal(["Mutate", "SeeMutated"], hits.Select(h => h.Row));
            Assert.Equal([1, 2], hits.Select(h => h.Get<int>("Out")));

            var uniqueTable = new DecisionTable
            {
                HitPolicy = HitPolicy.Unique,
                Inputs = ["b.Priority"],
                Outputs = ["Out"],
                Rows = rows.Select(r => new DecisionRow(r.Name, r.When, r.Then)).ToList(),
            };
            var uniqueEngine = new RuleEngine([new Workflow { WorkflowName = "U", DecisionTable = uniqueTable }]);
            var b2 = new MutablePriority { Priority = 0 };
            var conflict = Assert.Throws<DecisionConflictException>(() => uniqueEngine.EvaluateTable("U", ("b", b2)));
            Assert.Equal(["Mutate", "SeeMutated"], conflict.Hits.Select(h => h.Row));
        }

        // Mutating complex cell condition in row 1 affects indexed column read in row 2 (both <=64 and >64 rows).
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("MutateCond", ["", "_.SetPriorityAndMatch(1)"], ["1"]),
            };
            for (var i = 0; i < padRows; i++)
            {
                rows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", ""], ["0"]));
            }

            rows.Add(new DecisionRow("SeeMutated", ["1", ""], ["2"]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.Collect,
                Inputs = ["b.Priority", "b"],
                Outputs = ["Out"],
                Rows = rows,
            };
            var engine = new RuleEngine([new Workflow { WorkflowName = "MC", DecisionTable = table }]);
            var b = new MutablePriority { Priority = 0 };
            var hits = engine.EvaluateTable("MC", ("b", b));
            Assert.Equal(["MutateCond", "SeeMutated"], hits.Select(h => h.Row));
        }
    }

    public sealed class CountingGetterInput
    {
        public int X { get; set; }
        public int ValueReads { get; private set; }
        public int Value => ++ValueReads;
    }

    [Fact]
    public void Throwing_constant_output_in_unreachable_row_does_not_fail_plan_creation()
    {
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["x"],
            Outputs = ["Out"],
            Rows =
            [
                new("Safe", [">= 0"], ["42"]),
                new("DivZeroConst", ["< 0"], ["1 / 0"]),
                new("BadDateConst", ["< -10"], ["DateTime(0, 0, 0)"]),
            ],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "TC", DecisionTable = table }]);

        // Row 1 matches -> must succeed without touching row 2/3's throwing constant outputs.
        var ok = Assert.Single(engine.EvaluateTable("TC", ("x", 5)));
        Assert.Equal(42, ok.Get<int>("Out"));

        // When row 2 IS reached, throws AggregateException wrapping DivideByZeroException.
        var err = Assert.Throws<AggregateException>(() => engine.EvaluateTable("TC", ("x", -1)));
        var inner = Assert.IsAssignableFrom<RuleException>(Assert.Single(err.InnerExceptions));
        Assert.IsType<DivideByZeroException>(inner.InnerException);
    }

    [Fact]
    public void Collect_and_Unique_do_not_replay_earlier_matched_row_outputs_when_later_row_faults()
    {
        foreach (var policy in new[] { HitPolicy.Collect, HitPolicy.Unique })
        {
            foreach (var padRows in new[] { 0, 80 })
            {
                // Case A: row 1 matches with getter-counted output, later row has compile-broken output.
                var compileRows = new List<DecisionRow>
                {
                    new("First", [">= 0"], ["input.Value"]),
                };
                for (var i = 0; i < padRows; i++) compileRows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}"], ["0"]));
                compileRows.Add(new DecisionRow("BadOut", [">= 0"], ["input.NoSuchProp"]));

                var compileTable = new DecisionTable
                {
                    HitPolicy = policy,
                    Inputs = ["input.X"],
                    Outputs = ["Out"],
                    Rows = compileRows,
                };
                var compileEngine = new RuleEngine([new Workflow { WorkflowName = "C", DecisionTable = compileTable }]);
                var inputA = new CountingGetterInput { X = 0 };
                var errA = Assert.Throws<AggregateException>(() => compileEngine.EvaluateTable("C", ("input", inputA)));
                Assert.Single(errA.InnerExceptions);
                Assert.Equal(1, inputA.ValueReads);

                // Case B: row 1 matches with getter-counted output, later row throws DivideByZeroException at runtime.
                var runtimeRows = new List<DecisionRow>
                {
                    new("First", [">= 0"], ["input.Value"]),
                };
                for (var i = 0; i < padRows; i++) runtimeRows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}"], ["0"]));
                runtimeRows.Add(new DecisionRow("RuntimeFault", [">= 0"], ["10 / input.X"]));

                var runtimeTable = new DecisionTable
                {
                    HitPolicy = policy,
                    Inputs = ["input.X"],
                    Outputs = ["Out"],
                    Rows = runtimeRows,
                };
                var runtimeEngine = new RuleEngine([new Workflow { WorkflowName = "R", DecisionTable = runtimeTable }]);
                var inputB = new CountingGetterInput { X = 0 };
                var errB = Assert.Throws<AggregateException>(() => runtimeEngine.EvaluateTable("R", ("input", inputB)));
                var cellErr = Assert.IsAssignableFrom<RuleException>(Assert.Single(errB.InnerExceptions));
                Assert.IsType<DivideByZeroException>(cellErr.InnerException);
                Assert.Equal(1, inputB.ValueReads);
            }
        }
    }

    [Fact]
    public void Constant_nullable_bool_and_or_outputs_preserve_three_valued_logic()
    {
        bool?[] vals = [null, false, true];
        string Lit(bool? v) => v == null ? "bool?(null)" : v.Value ? "bool?(true)" : "bool?(false)";

        var rows = new List<DecisionRow>();
        var expected = new List<bool?>();
        var idx = 0;
        foreach (var a in vals)
        {
            foreach (var b in vals)
            {
                rows.Add(new DecisionRow($"And_{idx}", [$"{idx}"], [$"{Lit(a)} & {Lit(b)}"]));
                expected.Add(a & b);
                idx++;

                rows.Add(new DecisionRow($"Or_{idx}", [$"{idx}"], [$"{Lit(a)} | {Lit(b)}"]));
                expected.Add(a | b);
                idx++;
            }
        }

        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["i"],
            Outputs = ["Out"],
            Rows = rows,
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "B3", DecisionTable = table }]);

        for (var i = 0; i < expected.Count; i++)
        {
            var hit = Assert.Single(engine.EvaluateTable("B3", ("i", i)));
            Assert.Equal(expected[i], hit.Get<bool?>("Out"));
            Assert.Equal(expected[i], hit.Result.Output!.GetType().GetProperty("Out")!.GetValue(hit.Result.Output));
        }
    }

    public sealed class TransientColumnProbe
    {
        public int Calls;
        public int Filter { get; set; }
        public int Value => ++Calls == 1 ? throw new InvalidOperationException("transient column boom") : 5;
    }

    [Fact]
    public void Transient_throwing_column_getter_matches_sequential_evaluate_in_narrow_or_wide_tables()
    {
        // 1. Direct failure on col 0 (both <=64 and >64 rows): exact parity with Evaluate
        //    (ExplainErrors = false -> Calls == 1; ExplainErrors = true -> FindFailedCell traces once -> Calls == 2).
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("Hit", ["5"], ["\"Matched\""]),
            };
            for (var i = 0; i < padRows; i++) rows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}"], [$"\"P{i}\""]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["probe.Value"],
                Outputs = ["Tag"],
                Rows = rows,
            };

            foreach (var explain in new[] { false, true })
            {
                var engine = new RuleEngine([new Workflow { WorkflowName = "T1", DecisionTable = table }],
                    new RuleEngineOptions { ExplainErrors = explain });
                var tableProbe = new TransientColumnProbe();
                var agg = Assert.Throws<AggregateException>(() => engine.EvaluateTable("T1", ("probe", tableProbe)));
                var inner = Assert.IsType<RuleException>(Assert.Single(agg.InnerExceptions));
                Assert.Equal("transient column boom", inner.InnerException!.Message);
                Assert.Equal(explain ? 2 : 1, tableProbe.Calls);

                if (padRows == 0)
                {
                    var evalProbe = new TransientColumnProbe();
                    var evalFault = Assert.Single(engine.Evaluate("T1", ("probe", evalProbe)), r => r.Status == RuleStatus.Faulted);
                    Assert.Equal(evalProbe.Calls, tableProbe.Calls);
                    Assert.Equal(evalFault.Exception!.GetType(), inner.GetType());
                }
            }
        }

        // 2. Earlier column c0 filters out row 0, matches row 1 -> row 1 faults matching Evaluate!
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("Skipped", ["10", "5"], ["\"R0\""]),
                new("FailsHere", ["5", "5"], ["\"R1\""]),
            };
            for (var i = 0; i < padRows; i++) rows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "5"], [$"\"P{i}\""]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["probe.Filter", "probe.Value"],
                Outputs = ["Tag"],
                Rows = rows,
            };

            // ExplainErrors = false: Filter == 5 skips row 0, faults row 1 with Calls == 1.
            var quietEngine = new RuleEngine([new Workflow { WorkflowName = "T2", DecisionTable = table }],
                new RuleEngineOptions { ExplainErrors = false });
            var probe1 = new TransientColumnProbe { Filter = 5 };
            var agg = Assert.Throws<AggregateException>(() => quietEngine.EvaluateTable("T2", ("probe", probe1)));
            var inner = Assert.IsAssignableFrom<RuleException>(Assert.Single(agg.InnerExceptions));
            Assert.Equal("FailsHere", inner.RuleName);
            Assert.Equal("transient column boom", inner.InnerException!.Message);
            Assert.Equal(1, probe1.Calls);

            // ExplainErrors = true: matches sequential Evaluate (Calls == 2, non-repeating trace -> RuleException).
            var explainEngine = new RuleEngine([new Workflow { WorkflowName = "T2", DecisionTable = table }]);
            var evalProbe = new TransientColumnProbe { Filter = 5 };
            var evalFault = Assert.Single(explainEngine.Evaluate("T2", ("probe", evalProbe)), r => r.Status == RuleStatus.Faulted);
            var tableProbe = new TransientColumnProbe { Filter = 5 };
            var aggExplain = Assert.Throws<AggregateException>(() => explainEngine.EvaluateTable("T2", ("probe", tableProbe)));
            var innerExplain = Assert.IsAssignableFrom<RuleException>(Assert.Single(aggExplain.InnerExceptions));
            Assert.Equal("FailsHere", innerExplain.RuleName);
            Assert.Equal(evalProbe.Calls, tableProbe.Calls);
            Assert.Equal(evalFault.Exception!.GetType(), innerExplain.GetType());

            // Filter == 999 (matches no row on col 0): col 1 (probe.Value) is NEVER called (Calls == 0)!
            var probe2 = new TransientColumnProbe { Filter = 999 };
            Assert.Empty(explainEngine.EvaluateTable("T2", ("probe", probe2)));
            Assert.Equal(0, probe2.Calls);
        }

        // 3. All surviving candidate rows are wildcards on col 1 -> col 1 (probe.Value) is NEVER even invoked!
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("Wild1", ["1", ""], ["\"W1\""]),
                new("Wild2", ["1", ""], ["\"W2\""]),
            };
            for (var i = 0; i < padRows; i++) rows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "5"], [$"\"P{i}\""]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.Collect,
                Inputs = ["probe.Filter", "probe.Value"],
                Outputs = ["Tag"],
                Rows = rows,
            };
            var engine = new RuleEngine([new Workflow { WorkflowName = "T3", DecisionTable = table }]);
            var probe = new TransientColumnProbe { Filter = 1 };
            var hits = engine.EvaluateTable("T3", ("probe", probe));
            Assert.Equal(["Wild1", "Wild2"], hits.Select(h => h.Row));
            Assert.Equal(["W1", "W2"], hits.Select(h => h.Get<string>("Tag")));
            Assert.Equal(0, probe.Calls);
        }
    }

    [Fact]
    public void Nullable_to_non_nullable_cast_on_column_is_not_stripped_during_analysis_or_evaluation()
    {
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["x"],
            Outputs = ["Tag"],
            Rows =
            [
                new("Eq", ["int(_) == 1"], ["\"One\""]),
                new("Ne", ["int(_) != 1"], ["\"Other\""]),
            ],
        };
        var engine = new RuleEngine([new Workflow { WorkflowName = "NCast", DecisionTable = table }]);

        // int(_) throws InvalidOperationException on null -> AnalyzeTable must be inconclusive (not silently cover null).
        var analysis = engine.AnalyzeTable("NCast", RuleInput.OfType("x", typeof(int?)));
        Assert.False(analysis.IsConclusive);
        Assert.Contains(analysis.Findings, f => f.Kind == TableFindingKind.Inconclusive);

        // Non-null values still match normally.
        Assert.Equal("One", engine.EvaluateTable("NCast", RuleInput.Of<int?>("x", 1)).FirstHit!.Get<string>("Tag"));
        Assert.Equal("Other", engine.EvaluateTable("NCast", RuleInput.Of<int?>("x", 2)).FirstHit!.Get<string>("Tag"));

        // Null input must fault with InvalidOperationException (matching Evaluate), not match Ne!
        var evalResult = engine.Evaluate("NCast", RuleInput.Of<int?>("x", null));
        Assert.Equal(RuleStatus.Faulted, Assert.Single(evalResult).Status);

        var agg = Assert.Throws<AggregateException>(() => engine.EvaluateTable("NCast", RuleInput.Of<int?>("x", null)));
        var inner = Assert.IsAssignableFrom<RuleException>(Assert.Single(agg.InnerExceptions));
        Assert.IsType<InvalidOperationException>(inner.InnerException);
    }

    public sealed class PureFaultInput
    {
        public int Filter { get; set; }
        public int Divisor { get; set; }
        public int Extra { get; set; }
        public int Complex { get; set; } = 7;
    }

    public sealed class StatefulSequenceInput
    {
        public StatefulSequenceInput() => Items = Generate();

        public int Priority { get; set; }
        public IEnumerable<int> Items { get; set; }

        private IEnumerable<int> Generate()
        {
            Priority++;
            yield return Priority;
        }
    }

    [Fact]
    public void Column_fault_on_wildcard_row_preserves_indexed_and_sequential_semantics()
    {
        // 1. Pure auto-property columns with throwing indexed column (10 / input.Divisor) across narrow <=64 and wide >64:
        //    Tests HandleColumnFault64 / HandleColumnFaultWide wildcard path without re-evaluating earlier columns.
        foreach (var padRows in new[] { 0, 80 })
        {
            // 1a. Two-column table: Row 0 wildcard on throwing col 1 hits cleanly.
            var rows2 = new List<DecisionRow>
            {
                new("Wild", ["5", ""], ["\"WildHit\""]),
                new("Need", ["5", "5"], ["\"NeedHit\""]),
            };
            for (var i = 0; i < padRows; i++) rows2.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "5"], [$"\"P{i}\""]));

            var table2 = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["input.Filter", "10 / input.Divisor"],
                Outputs = ["Tag"],
                Rows = rows2,
            };
            var engine2 = new RuleEngine([new Workflow { WorkflowName = "W2", DecisionTable = table2 }]);
            var input2 = new PureFaultInput { Filter = 5, Divisor = 0 };
            var hit2 = Assert.Single(engine2.EvaluateTable("W2", ("input", input2)));
            Assert.Equal("Wild", hit2.Row);
            Assert.Equal("WildHit", hit2.Get<string>("Tag"));

            // 1b. Three-column table with trailing indexed column: Row 0 misses on col 2 (caching col 2), Row 1 hits on col 2.
            var rows3 = new List<DecisionRow>
            {
                new("WildMiss", ["5", "", "99"], ["\"Miss\""]),
                new("WildHit", ["5", "", "10"], ["\"ExtraHit\""]),
                new("Need", ["5", "5", "10"], ["\"NeedHit\""]),
            };
            for (var i = 0; i < padRows; i++) rows3.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "5", "10"], [$"\"P{i}\""]));

            var table3 = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["input.Filter", "10 / input.Divisor", "input.Extra"],
                Outputs = ["Tag"],
                Rows = rows3,
            };
            var engine3 = new RuleEngine([new Workflow { WorkflowName = "W3", DecisionTable = table3 }]);
            var input3 = new PureFaultInput { Filter = 5, Divisor = 0, Extra = 10 };
            var hit3 = Assert.Single(engine3.EvaluateTable("W3", ("input", input3)));
            Assert.Equal("WildHit", hit3.Row);
            Assert.Equal("ExtraHit", hit3.Get<string>("Tag"));

            // 1c. Four-column table with complex verifier column before failed col + trailing column after failed col.
            var rows4 = new List<DecisionRow>
            {
                new("WildComplex", ["5", "_ > 0 && _ < 10", "", "10"], ["\"ComplexHit\""]),
                new("Need", ["5", "", "5", "10"], ["\"NeedHit\""]),
            };
            for (var i = 0; i < padRows; i++) rows4.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "", "5", "10"], [$"\"P{i}\""]));

            var table4 = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["input.Filter", "input.Complex", "10 / input.Divisor", "input.Extra"],
                Outputs = ["Tag"],
                Rows = rows4,
            };
            var engine4 = new RuleEngine([new Workflow { WorkflowName = "W4", DecisionTable = table4 }]);
            var input4 = new PureFaultInput { Filter = 5, Complex = 7, Divisor = 0, Extra = 10 };
            var hit4 = Assert.Single(engine4.EvaluateTable("W4", ("input", input4)));
            Assert.Equal("WildComplex", hit4.Row);
            Assert.Equal("ComplexHit", hit4.Get<string>("Tag"));

            // 1d. Non-wildcard row reached on throwing indexed col 1 faults with DecisionCellException(DivideByZeroException).
            var rowsFault = new List<DecisionRow>
            {
                new("Skipped", ["10", "5"], ["\"R0\""]),
                new("FailsHere", ["5", "5"], ["\"R1\""]),
            };
            for (var i = 0; i < padRows; i++) rowsFault.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "5"], [$"\"P{i}\""]));

            var tableFault = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["input.Filter", "10 / input.Divisor"],
                Outputs = ["Tag"],
                Rows = rowsFault,
            };
            var engineFault = new RuleEngine([new Workflow { WorkflowName = "WF", DecisionTable = tableFault }]);
            var agg = Assert.Throws<AggregateException>(() => engineFault.EvaluateTable("WF", ("input", new PureFaultInput { Filter = 5, Divisor = 0 })));
            var cellErr = Assert.IsType<DecisionCellException>(Assert.Single(agg.InnerExceptions));
            Assert.Equal("FailsHere", cellErr.RuleName);
            Assert.Equal(2, cellErr.RowNumber);
            Assert.IsType<DivideByZeroException>(cellErr.InnerException);
        }
    }

    [Fact]
    public void Hand_written_stateful_property_getter_and_stateful_enumerable_match_sequential_evaluation()
    {
        // 1. Hand-written stateful getter `Value => ++ValueReads` on Collect table (narrow <=64 and wide >64):
        //    Sequential Evaluate reads Value on every row, matching BOTH Row 1 (1) and Row 2 (2)!
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("FirstRead", ["1"], ["\"One\""]),
                new("SecondRead", ["2"], ["\"Two\""]),
            };
            for (var i = 0; i < padRows; i++) rows.Add(new DecisionRow($"Pad{i}", [$"{i + 1000}"], [$"\"P{i}\""]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.Collect,
                Inputs = ["input.Value"],
                Outputs = ["Tag"],
                Rows = rows,
            };
            var engine = new RuleEngine([new Workflow { WorkflowName = "SG", DecisionTable = table }]);

            var evalInput = new CountingGetterInput();
            var expectedRows = engine.Evaluate("SG", ("input", evalInput)).Where(r => r.IsSuccess).Select(r => r.RuleName).ToArray();
            Assert.Equal(["FirstRead", "SecondRead"], expectedRows);

            var tableInput = new CountingGetterInput();
            var hits = engine.EvaluateTable("SG", ("input", tableInput));
            Assert.Equal(expectedRows, hits.Select(h => h.Row).ToArray());
            Assert.Equal(["One", "Two"], hits.Select(h => h.Get<string>("Tag")).ToArray());
            Assert.Equal(evalInput.ValueReads, tableInput.ValueReads);
        }

        // 2. Stateful IEnumerable<int> source in a Collect table cell mutates Priority between rows -> must match Evaluate!
        foreach (var padRows in new[] { 0, 80 })
        {
            var rows = new List<DecisionRow>
            {
                new("Enumerate", ["", "_.Sum() == 1"], ["\"E\""]),
            };
            for (var i = 0; i < padRows; i++) rows.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", ""], [$"\"P{i}\""]));
            rows.Add(new DecisionRow("SeeMutated", ["1", ""], ["\"M\""]));

            var table = new DecisionTable
            {
                HitPolicy = HitPolicy.Collect,
                Inputs = ["input.Priority", "input.Items"],
                Outputs = ["Tag"],
                Rows = rows,
            };
            var engine = new RuleEngine([new Workflow { WorkflowName = "SE", DecisionTable = table }]);
            var input = new StatefulSequenceInput { Priority = 0 };
            var hits = engine.EvaluateTable("SE", ("input", input));
            Assert.Equal(["Enumerate", "SeeMutated"], hits.Select(h => h.Row).ToArray());
        }
    }

    [Fact]
    public void Indexed_column_fault_explains_null_dereference_matching_evaluate()
    {
        foreach (var padRows in new[] { 0, 80 })
        {
            // 1. Direct indexed column fault on order.Number.Length (col 0) with order.Number == null.
            var rows1 = new List<DecisionRow>
            {
                new("Long", ["> 3"], ["\"Long\""]),
            };
            for (var i = 0; i < padRows; i++) rows1.Add(new DecisionRow($"Pad{i}", [$"{i + 100}"], [$"\"P{i}\""]));

            var table1 = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["order.Number.Length"],
                Outputs = ["Tag"],
                Rows = rows1,
            };
            var engine1 = new RuleEngine([new Workflow { WorkflowName = "N1", DecisionTable = table1 }]);
            var broken = MakeOrder(10m, 5, number: null);

            var evalFault1 = Assert.IsType<DecisionCellException>(engine1.Evaluate("N1", ("order", broken))[0].Exception);
            var agg1 = Assert.Throws<AggregateException>(() => engine1.EvaluateTable("N1", ("order", broken)));
            var cell1 = Assert.IsType<DecisionCellException>(Assert.Single(agg1.InnerExceptions));

            Assert.NotNull(cell1.Failure);
            Assert.Equal(evalFault1.Message, cell1.Message);
            Assert.Equal(evalFault1.Failure!.Message, cell1.Failure!.Message);
            Assert.Equal(evalFault1.Failure.Part, cell1.Failure.Part);
            Assert.Equal("Row 1 `Long`, input `order.Number.Length`, cell `> 3`: `order.Number` is null, so `.Length` cannot be read.", cell1.Message);
            Assert.IsType<NullReferenceException>(cell1.InnerException);

            // 2. Trailing indexed column fault (col 0 = order.Quantity filters Row 0 out, col 1 = order.Number.Length faults Row 1).
            var rows2 = new List<DecisionRow>
            {
                new("Skipped", ["10", "> 3"], ["\"R0\""]),
                new("Target", ["5", "> 3"], ["\"R1\""]),
            };
            for (var i = 0; i < padRows; i++) rows2.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "> 3"], [$"\"P{i}\""]));

            var table2 = new DecisionTable
            {
                HitPolicy = HitPolicy.First,
                Inputs = ["order.Quantity", "order.Number.Length"],
                Outputs = ["Tag"],
                Rows = rows2,
            };
            var engine2 = new RuleEngine([new Workflow { WorkflowName = "N2", DecisionTable = table2 }]);
            var evalFault2 = Assert.IsType<DecisionCellException>(engine2.Evaluate("N2", ("order", broken))[1].Exception);
            var agg2 = Assert.Throws<AggregateException>(() => engine2.EvaluateTable("N2", ("order", broken)));
            var cell2 = Assert.IsType<DecisionCellException>(Assert.Single(agg2.InnerExceptions));

            Assert.NotNull(cell2.Failure);
            Assert.Equal(evalFault2.Message, cell2.Message);
            Assert.Equal(evalFault2.Failure!.Message, cell2.Failure!.Message);
            Assert.Equal("Row 2 `Target`, input `order.Number.Length`, cell `> 3`: `order.Number` is null, so `.Length` cannot be read.", cell2.Message);

            // 3. Collect with multiple faulting rows shares cached trace and explains every row identically to Evaluate.
            var rows3 = new List<DecisionRow>
            {
                new("A", ["5", "> 3"], ["\"A\""]),
                new("B", ["5", "< 10"], ["\"B\""]),
            };
            for (var i = 0; i < padRows; i++) rows3.Add(new DecisionRow($"Pad{i}", [$"{i + 100}", "> 3"], [$"\"P{i}\""]));

            var table3 = new DecisionTable
            {
                HitPolicy = HitPolicy.Collect,
                Inputs = ["order.Quantity", "order.Number.Length"],
                Outputs = ["Tag"],
                Rows = rows3,
            };
            var engine3 = new RuleEngine([new Workflow { WorkflowName = "N3", DecisionTable = table3 }]);
            var agg3 = Assert.Throws<AggregateException>(() => engine3.EvaluateTable("N3", ("order", broken)));
            Assert.Equal(2, agg3.InnerExceptions.Count);
            var cA = Assert.IsType<DecisionCellException>(agg3.InnerExceptions[0]);
            var cB = Assert.IsType<DecisionCellException>(agg3.InnerExceptions[1]);
            Assert.Equal("Row 1 `A`, input `order.Number.Length`, cell `> 3`: `order.Number` is null, so `.Length` cannot be read.", cA.Message);
            Assert.Equal("Row 2 `B`, input `order.Number.Length`, cell `< 10`: `order.Number` is null, so `.Length` cannot be read.", cB.Message);
            Assert.NotNull(cA.Failure);
            Assert.NotNull(cB.Failure);
        }
    }
}
