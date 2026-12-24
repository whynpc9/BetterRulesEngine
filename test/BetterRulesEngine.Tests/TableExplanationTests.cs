namespace BetterRulesEngine.Tests;

public class TableExplanationTests
{
    private static RuleEngine Engine(DecisionTable table, RuleEngineOptions options = null, params ScopedParam[] globals) =>
        new([new Workflow { WorkflowName = "T", DecisionTable = table, GlobalParams = globals }], options);

    [Fact]
    public void Unique_returns_the_only_match_and_rejects_several()
    {
        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.Unique, Inputs = ["x"], Outputs = ["O"],
            Rows = [new("Low", ["[0..100]"], ["1"]), new(null, ["[100..200]"], ["2"]), new("High", ["> 200"], ["3"])],
        };
        var engine = Engine(table);
        Assert.Equal(2, engine.EvaluateTable("T", ("x", 150)).FirstHit["O"]);
        Assert.Equal(3, engine.EvaluateTable("T", ("x", 150)).Results.Count);
        Assert.Empty(engine.EvaluateTable("T", ("x", -1)));

        var error = Assert.Throws<DecisionConflictException>(() => engine.EvaluateTable("T", ("x", 100)));
        Assert.Equal("Only one row of decision table `T` may match, but 2 do: Row 1 `Low`, Row 2.", error.Message);
        Assert.Equal([1, 2], error.Hits.Select(h => h.RowNumber));
        Assert.Equal([1, 2], error.Hits.Select(h => h.Get<int>("O")));
        Assert.Throws<DecisionConflictException>(() => table.Evaluate(("x", 100)));
    }

    [Fact]
    public void Unique_reports_a_failed_row_rather_than_the_match()
    {
        var engine = Engine(new() { HitPolicy = HitPolicy.Unique, Inputs = ["x"], Rows = [new(null, ["1"], []), new(null, ["_ / 0 > 1"], [])] });
        Assert.Throws<AggregateException>(() => engine.EvaluateTable("T", ("x", 1)));
    }

    [Fact]
    public void Says_which_cell_decides_and_what_was_not_evaluated()
    {
        var rows = new List<DecisionRow>
        {
            new("Large", [">= 1000", "\"DE\"", "true"], []), new("North", ["", "_.StartsWith(\"N\")", ""], []),
            new("Any", ["-", "", ""], []), new("Late", ["> 5", "", ""], []),
        };
        List<string> inputs = ["total", "country", "ok"];
        RuleInput[] values = [("total", 500m), ("country", "FR"), ("ok", true)];

        Assert.Equal(["NNN: x__", "NNN: =x_", "Matched: ===", "NotEvaluated: ___"], Explain(HitPolicy.First));
        Assert.Equal(["NNN: x__", "NNN: =x_", "Matched: ===", "Matched: ==="], Explain(HitPolicy.Collect));
        Assert.Equal(Explain(HitPolicy.Collect), Explain(HitPolicy.Unique));

        string[] Explain(HitPolicy policy)
        {
            var table = new DecisionTable { HitPolicy = policy, Inputs = inputs, Rows = rows };
            var explained = table.Explain(values);
            Assert.Equal(rows.Select(r => r.Name), explained.Select(r => r.Row));
            Assert.Equal([1, 2, 3, 4], explained.Select(r => r.RowNumber));
            Assert.All(explained, r => Assert.Equal(inputs, r.Cells.Select(c => c.Column)));
            Assert.Equal(rows[1].When, explained[1].Cells.Select(c => c.Cell));
            return explained.Select(r => $"{r.Status}: {string.Concat(r.Cells.Select(c => c.Status switch
            {
                MatchStatus.Matched => "=", MatchStatus.NotMatched => "x", MatchStatus.NotEvaluated => "_", _ => "!",
            }))}".Replace("NotMatched", "NNN")).ToArray();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_failed_cell_is_run_once_and_explained(bool throwOnError)
    {
        var calls = new ExecutionTests.Calls();
        var engine = Engine(new() { Inputs = ["calls", "text"], Rows = [new("A", ["_.Fail()", "_.Length > 1"], []), new("B", ["", ""], [])] },
            new RuleEngineOptions { ThrowOnError = throwOnError });
        var explained = engine.ExplainTable("T", ("calls", calls), RuleInput.Of<string>("text", null));
        Assert.Equal(1, calls.Count);
        Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained.Select(r => r.Status));
        Assert.Equal([MatchStatus.Faulted, MatchStatus.NotEvaluated], explained[0].Cells.Select(c => c.Status));
        Assert.IsType<InvalidOperationException>(explained[0].Cells[0].Error.InnerException);

        engine = Engine(new() { Inputs = ["text"], Rows = [new("A", ["_.Length > 1"], [])] });
        Assert.Equal("Row 1 `A`, input `text`, cell `_.Length > 1`: `text` is null, so `.Length` cannot be read.",
            engine.ExplainTable("T", RuleInput.Of<string>("text", null))[0].Cells[0].Error.Message);
    }

    [Fact]
    public void An_invalid_cell_faults_its_row_even_after_one_that_does_not_match()
    {
        var table = new DecisionTable { Inputs = ["x", "y"], Rows = [new("A", ["> 5", "nope"], []), new("B", ["", ""], [])] };
        var engine = Engine(table);
        RuleInput[] inputs = [("x", 1), ("y", 2)];
        var explained = engine.ExplainTable("T", inputs);
        Assert.Equal([MatchStatus.NotEvaluated, MatchStatus.Faulted], explained[0].Cells.Select(c => c.Status));
        Assert.Equal(MatchStatus.NotEvaluated, explained[1].Status);
        Assert.Equal(engine.Validate("T", inputs).Single().Message, explained[0].Cells[1].Error.Message);
        Assert.Equal(RuleStatus.Faulted, engine.Evaluate("T", inputs).Single().Status);
    }

    [Fact]
    public void Global_params_are_available_and_their_failure_is_thrown()
    {
        var table = new DecisionTable { Inputs = ["x"], Rows = [new(null, ["> limit"], [])] };
        Assert.Equal(MatchStatus.Matched, Engine(table, null, new ScopedParam("limit", "x - 1")).ExplainTable("T", ("x", 1))[0].Status);
        var error = Assert.Throws<RuleException>(() => Engine(table, null, new ScopedParam("limit", "x / 0")).ExplainTable("T", ("x", 1)));
        Assert.IsType<DivideByZeroException>(error.InnerException);
        Assert.Throws<ArgumentException>(() => new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new("R", "true")] }]).ExplainTable("W"));
    }

    /// <summary>Compared with what the engine decides, for every row and a range of values.</summary>
    [Theory]
    [InlineData(HitPolicy.First)]
    [InlineData(HitPolicy.Collect)]
    public void Agrees_with_the_evaluation(HitPolicy policy)
    {
        var engine = Engine(new()
        {
            HitPolicy = policy, Inputs = ["x", "s", "true"],
            Rows =
            [
                new(null, ["[1..3), 7", "", ""], []), new(null, ["", "\"a\", null", "x > 4"], []), new(null, ["10 / _ > 2", "_ != \"b\"", ""], []),
                new(null, ["", "_.Length == 1", "x < 6"], []), new(null, ["-", "-", "-"], []),
            ],
        });
        foreach (var x in Enumerable.Range(-1, 10))
        {
            foreach (var s in new[] { null, "a", "b", "long" })
            {
                RuleInput[] inputs = [("x", x), RuleInput.Of("s", s)];
                var expected = engine.Evaluate("T", inputs).Select(r => r.Status switch
                {
                    RuleStatus.Passed => MatchStatus.Matched, RuleStatus.Failed => MatchStatus.NotMatched, _ => MatchStatus.Faulted,
                }).ToList();
                while (expected.Count < 5) expected.Add(MatchStatus.NotEvaluated);
                Assert.Equal(expected, engine.ExplainTable("T", inputs).Select(r => r.Status));
            }
        }
    }
}
