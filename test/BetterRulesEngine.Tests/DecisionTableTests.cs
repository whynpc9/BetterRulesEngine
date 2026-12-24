namespace BetterRulesEngine.Tests;

public class DecisionTableTests
{
    private const string Shipping = """
        {
          "WorkflowName": "Shipping",
          "GlobalParams": [{ "Name": "lines", "Expression": "order.Lines.Count()" }],
          "DecisionTable": {
            "HitPolicy": "First",
            "Inputs":  ["order.Total", "order.Number", "lines"],
            "Outputs": ["Carrier", "Cost"],
            "Rows": [
              { "Name": "Large", "When": [">= 1000", "\"DE-1\", \"FR-1\"", ""],          "Then": ["\"Express\"", "0m"] },
              { "Name": "Bulky", "When": ["[100..1000)", "", "> 10"],                     "Then": ["\"Freight\"", "order.Total * 0.05m"] },
              { "Name": "North", "When": ["", "_.StartsWith(\"N\")", "1, 2, > 20"],      "Then": ["\"Post\"", "9.9m"] },
              { "Name": "Other", "When": ["", "", "-"],                                   "Then": ["\"Standard\"", "4.9m"] }
            ]
          }
        }
        """;

    private static Order Make(decimal total, string number, int lines) => new()
    {
        Total = total, Number = number, Lines = Enumerable.Range(0, lines).Select(i => new OrderLine { Position = i }).ToList(),
    };

    [Theory]
    [InlineData(1500, "DE-1", 1, "Large", "Express", 0)]
    [InlineData(500, "US-1", 12, "Bulky", "Freight", 25)]
    [InlineData(50, "NO-1", 2, "North", "Post", 9.9)]
    [InlineData(100, "NO-1", 5, "Other", "Standard", 4.9)]
    [InlineData(1000, "US-1", 11, "Other", "Standard", 4.9)]
    public void First_returns_the_first_matching_row(decimal total, string number, int lines, string row, string carrier, decimal cost)
    {
        var engine = RuleEngine.FromJson(Shipping);
        var result = engine.EvaluateTable("Shipping", ("order", Make(total, number, lines)));

        var hit = Assert.Single(result);
        Assert.Same(hit, result.FirstHit);
        Assert.Equal(row, hit.Row);
        Assert.Equal(carrier, hit.Get<string>("Carrier"));
        Assert.Equal(cost, hit.Get<decimal>("cost"));
        Assert.Equal(hit.RowNumber, result.Results.Count); // rows below the hit are not evaluated
    }

    [Fact]
    public void Collect_returns_every_matching_row_in_order()
    {
        var workflow = Workflow.ParseJson(Shipping)[0];
        workflow.DecisionTable!.HitPolicy = HitPolicy.Collect;
        var engine = new RuleEngine([workflow]);

        var result = engine.EvaluateTable("Shipping", ("order", Make(1500, "NO-1", 2)));

        Assert.Equal(["North", "Other"], result.Select(h => h.Row));
        Assert.Equal([3, 4], result.Select(h => h.RowNumber));
        Assert.Equal(4, result.Results.Count);
        Assert.Equal("North: Carrier = Post, Cost = 9.9", result[0].ToString());
    }

    [Fact]
    public void No_match_gives_an_empty_result()
    {
        var table = new DecisionTable
        {
            Inputs = ["order.Total"], Outputs = ["Cost"],
            Rows = [new DecisionRow("Big", ["> 1000"], ["1m"])],
        };

        var result = table.Evaluate(("order", Make(5, "A", 0)));

        Assert.Empty(result);
        Assert.Null(result.FirstHit);
        Assert.Equal(RuleStatus.Failed, result.Results["Big"].Status);
    }

    [Fact]
    public void A_broken_row_above_the_match_stops_with_an_error_naming_the_row()
    {
        var table = new DecisionTable
        {
            Inputs = ["order.Number"], Outputs = ["Label"],
            Rows =
            [
                new DecisionRow("Prefix", ["_.StartsWith(\"X\")"], ["1"]),
                new DecisionRow("Any", [""], ["2"]),
            ],
        };
        Assert.Equal(1, table.Evaluate(("order", Make(1, "X-1", 0)))[0].Get<int>("Label"));

        var error = Assert.Throws<AggregateException>(() => table.Evaluate(("order", Make(1, null, 0))));

        var inner = Assert.IsType<DecisionCellException>(Assert.Single(error.InnerExceptions));
        Assert.Equal("Prefix", inner.RuleName);
        Assert.IsType<NullReferenceException>(inner.InnerException);

        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);
        Assert.Equal(RuleStatus.Faulted, Assert.Single(engine.Evaluate("T", ("order", Make(1, null, 0)))).Status); // "Any" was not evaluated
    }

    [Fact]
    public void Cells_are_single_expressions_whose_precedence_is_kept()
    {
        var table = new DecisionTable
        {
            Inputs = ["x"], Outputs = ["Cost", "Tax"],
            Rows = [new DecisionRow(null, [">= premium ? 10 : 20"], ["1 as Tax, 2", ""])],
        };
        var error = Assert.IsType<DecisionCellException>(Assert.Single(table.Validate(RuleInput.OfType("x", typeof(int)), RuleInput.OfType("premium", typeof(bool)))));
        Assert.Equal(("Cost", true), (error.Column, error.IsOutput));

        Assert.True(Matches("x", ">= premium ? 10 : 20", ("x", 10), ("premium", true)));
        Assert.False(Matches("x", "[premium ? 10 : 1..20]", ("x", 5), ("premium", true)));
    }

    [Fact]
    public void Input_columns_are_validated_in_the_language_of_the_rows()
    {
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "T", RuleExpressionType = "Prefix", GlobalParams = [new ScopedParam("big", "gt n 3")],
            DecisionTable = new DecisionTable { Inputs = ["big"], Rows = [new DecisionRow(null, ["true"], [])] },
        }], new RuleEngineOptions().AddLanguage("Prefix", new PrefixLanguage()));

        Assert.Empty(engine.Validate("T", RuleInput.OfType("n", typeof(int))));
        Assert.Single(engine.EvaluateTable("T", ("n", 4)));
    }

    [Fact]
    public void A_broken_row_below_the_match_is_not_evaluated()
    {
        var table = new DecisionTable
        {
            Inputs = ["order.Total"], Outputs = [],
            Rows = [new DecisionRow("Ok", [""], []), new DecisionRow("Broken", ["== order.Nope"], [])],
        };

        Assert.Equal("Ok", Assert.Single(table.Evaluate(("order", Make(1, "A", 0)))).Row);
        Assert.Null(table.Evaluate(("order", Make(1, "A", 0)))[0].Result.Output);
    }

    [Theory]
    [InlineData("", 5, true)]
    [InlineData(" - ", 5, true)]
    [InlineData("> 3", 5, true)]
    [InlineData("<= 4", 5, false)]
    [InlineData("!= 5", 5, false)]
    [InlineData("<> 4", 5, true)]
    [InlineData("= 5", 5, true)]
    [InlineData("5", 5, true)]
    [InlineData("2 + 3", 5, true)]
    [InlineData("[1..5]", 5, true)]
    [InlineData("[1..5)", 5, false)]
    [InlineData("(5..9]", 5, false)]
    [InlineData("(4..9)", 5, true)]
    [InlineData("1, 2, > 4", 5, true)]
    [InlineData("1, [2..4]", 5, false)]
    [InlineData("Math.Max(1, 5)", 5, true)]
    [InlineData("_ % 2 == 1", 5, true)]
    [InlineData("_ > 1 && _ < 3", 5, false)]
    public void Number_cells(string cell, int value, bool matches) => Assert.Equal(matches, Matches("x", cell, ("x", value)));

    [Theory]
    [InlineData("\"a_b\"", "a_b", true)]
    [InlineData("\"x\", \"a_b\"", "a_b", true)]
    [InlineData("\"a,b\"", "a,b", true)]
    [InlineData("_.Contains(\",\")", "a,b", true)]
    [InlineData("_.Contains(\"_\")", "a,b", false)]
    [InlineData("\"q\\\"_\"", "q\"_", true)]
    [InlineData("null", null, true)]
    [InlineData("_ == null || _ == \"\"", "", true)]
    public void Text_cells(string cell, string value, bool matches) =>
        Assert.Equal(matches, Matches("s", cell, RuleInput.Of("s", value)));

    [Fact]
    public void Decimal_ranges_and_free_conditions()
    {
        Assert.True(Matches("order.Total", "[1.5m..2.5m]", ("order", Make(2m, "A", 0))));
        Assert.True(Matches("true", "order.Total > 1 && order.Number == \"A\"", ("order", Make(2m, "A", 0))));
        Assert.False(Matches("true", "order.Total > 3", ("order", Make(2m, "A", 0))));
    }

    [Fact]
    public void Validate_reports_errors_by_row_and_column()
    {
        var table = new DecisionTable
        {
            Inputs = ["order.Total", "order.Numbr", "order.Number"],
            Outputs = ["Carrier", "Cost"],
            Rows =
            [
                new DecisionRow("Large", ["> \"x\"", "1", "_.StartWith(\"D\")"], ["\"Express\"", "order.Totl"]),
                new DecisionRow(null, ["> 1", "", ""], ["\"Post\"", "1m"]),
                new DecisionRow(null, ["", "2", ""], ["\"Post\"", "1m"]),
            ],
        };

        var errors = table.Validate(RuleInput.OfType("order", typeof(Order))).Cast<DecisionCellException>().ToList();

        Assert.Equal(
            [
                (null, "order.Numbr", false, null),
                (1, "order.Total", false, "> \"x\""),
                (1, "order.Number", false, "_.StartWith(\"D\")"),
            ],
            errors.Select(e => ((int?)e.RowNumber, e.Column, e.IsOutput, e.Expression)));
        Assert.Equal("Number", errors[0].Suggestion);
        Assert.StartsWith("Input `order.Numbr`: ", errors[0].Message);
        Assert.StartsWith("Row 1 `Large`, input `order.Number`, cell `_.StartWith(\"D\")`: ", errors[2].Message);
        Assert.All(errors.Skip(1), e => Assert.Equal("Large", e.RuleName));

        // Outputs are checked once the conditions compile. A table is compiled once, so the fix needs a new one.
        table = new DecisionTable
        {
            Inputs = ["order.Total", "order.Number"], Outputs = table.Outputs,
            Rows = [new DecisionRow("Large", ["> 1", "_.StartsWith(\"D\")"], ["\"Express\"", "order.Totl"])],
        };
        var output = Assert.IsType<DecisionCellException>(Assert.Single(table.Validate(RuleInput.OfType("order", typeof(Order)))));
        Assert.Equal((1, "Cost", true, "order.Totl", "Total"), (output.RowNumber, output.Column, output.IsOutput, output.Expression, output.Suggestion));
        Assert.StartsWith("Row 1 `Large`, output `Cost`, cell `order.Totl`: ", output.Message);
    }

    [Fact]
    public void Validate_warms_up_and_an_invalid_cell_found_at_evaluation_names_its_cell()
    {
        var table = new DecisionTable
        {
            Inputs = ["order.Total", "order.Number"], Outputs = [],
            Rows = [new DecisionRow(null, ["> 1", "_.Lenght > 1"], [])],
        };

        var error = Assert.Throws<AggregateException>(() => table.Evaluate(("order", Make(2, "AB", 0))));

        var cell = Assert.IsType<DecisionCellException>(Assert.Single(error.InnerExceptions));
        Assert.Equal((1, "order.Number", "Length"), (cell.RowNumber, cell.Column, cell.Suggestion));
    }

    [Theory]
    [InlineData("""{ "Inputs": ["x"], "Outputs": ["A"], "Rows": [{ "When": [], "Then": ["1"] }] }""", "Row 1 has 0 conditions (When) for 1 inputs.")]
    [InlineData("""{ "Inputs": ["x"], "Outputs": ["A"], "Rows": [{ "Name": "R", "When": ["1"], "Then": [] }] }""", "Row 1 `R` has 0 values (Then) for 1 outputs.")]
    [InlineData("""{ "Inputs": ["x"], "Outputs": ["A b"], "Rows": [{ "When": ["1"], "Then": ["1"] }] }""", "Output `A b` of the decision table is not a valid name; use letters, digits and _.")]
    [InlineData("""{ "Inputs": ["x"], "Outputs": ["A", "a"], "Rows": [{ "When": ["1"], "Then": ["1", "2"] }] }""", "Output `A` of the decision table is used more than once.")]
    [InlineData("""{ "Inputs": [" "], "Rows": [{ "When": ["1"] }] }""", "Input 1 of the decision table is empty.")]
    [InlineData("""{ "Inputs": ["x"], "Rows": [] }""", "The decision table has no rows.")]
    [InlineData("""{ "Inputs": ["x"], "Rows": [{ "When": ["1,,2"] }] }""", "Row 1, input `x`, cell `1,,2`: An item of the list is empty.")]
    [InlineData("""{ "Inputs": ["x"], "Rows": [{ "Name": "A", "When": ["1"] }, { "Name": "A", "When": ["2"] }] }""", "Rule name `A` is used more than once.")]
    [InlineData("""{ "HitPolicy": 7, "Inputs": [], "Rows": [{ }] }""", "HitPolicy `7` is not supported; use First, Collect or Unique.")]
    public void Structural_errors_are_reported_when_the_workflow_is_added(string table, string error)
    {
        var json = $$"""{ "WorkflowName": "W", "DecisionTable": {{table}} }""";
        var ex = Assert.Throws<WorkflowValidationException>(() => RuleEngine.FromJson(json));
        Assert.Contains(error, ex.Errors);
    }

    [Fact]
    public void A_table_cannot_be_combined_with_rules_or_injection()
    {
        var table = new DecisionTable { Rows = [new DecisionRow()] };
        Assert.Contains("Rules and DecisionTable cannot both be set; the table's rows are the rules.", Assert.Throws<WorkflowValidationException>(() =>
            new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table, Rules = [new Rule("R", "true")] }])).Errors);
        Assert.Contains("WorkflowsToInject cannot be used with a DecisionTable.", Assert.Throws<WorkflowValidationException>(() =>
            new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table, WorkflowsToInject = ["X"] }])).Errors);

        var engine = new RuleEngine([
            new Workflow { WorkflowName = "T", DecisionTable = table },
            new Workflow { WorkflowName = "W", WorkflowsToInject = ["T"] },
        ]);
        Assert.Equal("Workflow `T` is a decision table and cannot be injected.",
            Assert.Single(Assert.Throws<WorkflowValidationException>(() => engine.Evaluate("W")).Errors));
        Assert.Throws<ArgumentException>(() => new RuleEngine([new Workflow { WorkflowName = "R", Rules = [new Rule("R", "true")] }]).EvaluateTable("R"));
    }

    [Fact]
    public void Outputs_convert_and_empty_cells_are_null()
    {
        var table = new DecisionTable
        {
            Inputs = [], Outputs = ["Cost", "Note", "Count"],
            Rows = [new DecisionRow(null, [], ["9.9m", "", "3"])],
        };

        var hit = table.Evaluate()[0];

        Assert.Equal("Row 1", hit.Row);
        Assert.Equal(9.9, hit.Get<double>("Cost"));
        Assert.Equal(3m, hit.Get<decimal?>("Count"));
        Assert.Null(hit.Get<string>("Note"));
        Assert.Null(hit.Get<int?>("Note"));
        Assert.Null(hit["note"]);
        Assert.Throws<InvalidCastException>(() => hit.Get<int>("Note"));
        Assert.Throws<InvalidCastException>(() => hit.Get<Order>("Cost"));
        var text = new DecisionTable { Outputs = ["Label"], Rows = [new DecisionRow(null, [], ["\"abc\""])] }.Evaluate()[0];
        Assert.StartsWith("Output `Label` of row `Row 1` is abc, which is not a Int32", Assert.Throws<InvalidCastException>(() => text.Get<int>("Label")).Message);
        Assert.Contains("Outputs: Cost, Note, Count", Assert.Throws<KeyNotFoundException>(() => hit["Price"]).Message);
    }

    [Fact]
    public async Task A_table_workflow_is_an_ordinary_workflow()
    {
        var engine = RuleEngine.FromJson(Shipping);
        var order = Make(50, "NO-1", 2);

        var rows = engine.Evaluate("Shipping", ("order", order));
        Assert.Equal(["Large", "Bulky", "North"], rows.Select(r => r.RuleName));
        Assert.Equal("North", rows.FirstPassed!.RuleName);
        Assert.Equal("North", (await engine.ExecuteAsync("Shipping", ("order", order))).FirstPassed!.RuleName);

        Assert.Empty(engine.Validate("Shipping", RuleInput.OfType("order", typeof(Order))));
        var references = engine.GetRuleReferences("Shipping", RuleInput.OfType("order", typeof(Order)));
        Assert.Equal(["order.Lines", "order.Number"], references.Single(r => r.RuleName == "North").Members.Order());
    }

    [Fact]
    public void Evaluation_is_thread_safe()
    {
        var engine = RuleEngine.FromJson(Shipping);
        var orders = new[] { Make(1500, "DE-1", 1), Make(500, "US-1", 12), Make(50, "NO-1", 2), Make(100, "NO-1", 5) };
        var expected = new[] { "Large", "Bulky", "North", "Other" };

        Parallel.For(0, 2000, i => Assert.Equal(expected[i % 4], engine.EvaluateTable("Shipping", ("order", orders[i % 4]))[0].Row));
    }

    [Fact]
    public void Tables_are_read_from_json_with_any_casing()
    {
        var table = DecisionTable.FromJson("""
            // A comment
            { "hitPolicy": "collect", "inputs": ["x"], "outputs": ["Y"], "rows": [{ "when": ["> 1"], "then": ["x * 2"] }, { "when": [""], "then": ["0"] },] }
            """);

        Assert.Equal(HitPolicy.Collect, table.HitPolicy);
        Assert.Equal([4, 0], table.Evaluate(("x", 2)).Select(h => h.Get<int>("Y")));
    }

    /// <summary>A language other than the rows', for global params.</summary>
    private sealed class PrefixLanguage : IExpressionLanguage
    {
        public System.Linq.Expressions.Expression Parse(ExpressionSource source) => source.Text.Split(' ') is ["gt", var name, var number]
            ? System.Linq.Expressions.Expression.GreaterThan(source.Parameters.Single(p => p.Name == name), System.Linq.Expressions.Expression.Constant(int.Parse(number)))
            : throw new FormatException("expected: gt name number");
    }

    private static bool Matches(string column, string cell, params RuleInput[] inputs) =>
        new DecisionTable { Inputs = [column], Rows = [new DecisionRow(null, [cell], [])] }.Evaluate(inputs).Count == 1;
}
