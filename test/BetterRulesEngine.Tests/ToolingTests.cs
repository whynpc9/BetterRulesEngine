using System.Reflection;
using System.Text.Json;
using NJsonSchema;

namespace BetterRulesEngine.Tests;

/// <summary>What rule editors build on: error details, references and the JSON schema.</summary>
public class ToolingTests
{
    private static readonly RuleInput OrderInput = RuleInput.OfType("order", typeof(Order));

    [Theory]
    [InlineData("order.Totl > 1", 6, "Total")]
    [InlineData("order.Toatl > 1", 6, "Total")]
    [InlineData("ordr.Total > 1", 0, "order")]
    [InlineData("1 == 1 && ordr.Total > 1", 10, "order")]
    [InlineData("ordr != null", 0, "order")]
    [InlineData("order.Lines.Any(l => l.Skuu == null)", 23, "Sku")]
    [InlineData("order.Lines.Any(Skuu == null)", 16, "Sku")]
    [InlineData("order.Lines.Ani(l => true)", 12, "Any")]
    [InlineData("order.Number.StartWith(\"a\")", 13, "StartsWith")]
    [InlineData("order.Deposit.Valeu > 1", 14, "Value")]
    [InlineData("Helpers.Fial()", 8, "Fail")]
    [InlineData("Mth.Abs(1) > 0", 0, "Math")]
    [InlineData("order.Colour > 1", 6, null)]
    [InlineData("order.Total >", 13, null)]
    [InlineData("order.Total == \"x\"", null, null)]
    public void Errors_have_a_position_and_a_suggestion(string expression, int? position, string suggestion)
    {
        var error = new RuleEngine(ReferenceEngine.Options()).CheckExpression<bool>(expression, OrderInput);

        Assert.Equal((position, suggestion), (error.Position, error.Suggestion));
        if (suggestion != null) Assert.EndsWith($"(at position {position}). Did you mean `{suggestion}`?", error.Message);
    }

    public class Parts : List<Line>;

    [Fact]
    public void Members_reached_only_through_an_indexer_are_suggested()
    {
        var error = new RuleEngine().CheckExpression<bool>("parts[0].Skuu == null", RuleInput.OfType("parts", typeof(Parts)));
        Assert.Equal("Sku", error.Suggestion);
    }

    public class Catalog
    {
        public Line[] Array { get; set; }
        public List<Line> List { get; set; }
        public IEnumerable<Line> Sequence { get; set; }
        public Dictionary<string, string> Tags { get; set; }
        public Dictionary<int, Line> ById { get; set; }
        public DateTime? Date { get; set; }
        public string Name { get; set; }
        public int Size { get; set; }
    }

    public class Line
    {
        public string Sku { get; set; }
        public List<string> Tags { get; set; }
        public List<Line> Parts { get; set; }
    }

    private const string Json = "`json` is a JsonElement, whose fields are not members. Use `json.GetProperty(\"total\")` and then";

    [Theory]
    [InlineData("c.List.Sku == \"A\"", 7, "`c.List` is a list. Use `c.List[0].Sku` for its first item, or `c.List.Any(x => x.Sku == ...)` to look for one that matches.")]
    [InlineData("c.Array.sku == \"A\"", 8, "`c.Array` is a list. Use `c.Array[0].Sku` for")]
    [InlineData("c.Sequence.Skuu == \"A\"", 11, "`c.Sequence` is a list. Use `c.Sequence.First().Sku` for")]
    [InlineData("c.List.Sku.StartsWith(\"A\")", 7, "`c.List` is a list. Use `c.List[0].Sku` for")]
    [InlineData("c.List.Any(x => x.Parts.Sku == \"A\")", 24, "`x.Parts` is a list. Use `x.Parts[0].Sku` for its first item, or `x.Parts.Any(i => i.Sku == ...)` to")]
    [InlineData("c.List.Any(l => l.Parts.Where(p => p.Sku == null).Sku == null)", 50, "`l.Parts.Where(p => p.Sku == null)` is a list.")]
    [InlineData("c.Date.Year > 1", 7, "`c.Date` may be null. Check `c.Date != null`, then use `c.Date.Value.Year`.")]
    [InlineData("c.Date.AddDays(1) > c.Date", 7, "`c.Date` may be null. Check `c.Date != null`, then use `c.Date.Value.AddDays(...)`.")]
    [InlineData("c.Name.length() > 1", 7, "`Length` is not a method, so leave out the parentheses: `c.Name.Length`.")]
    [InlineData("c[\"Name\"] == \"A\"", 1, "Use `c.Name`.")]
    [InlineData("c.List.Any(l => l[\"Sku\"] == \"A\")", 17, "Use `l.Sku`.")]
    [InlineData("c[Name] == \"A\"", 1, "Use `c.Name`.")]
    [InlineData("c.Size[0] > 1", 6, "`[ ]` is for lists and dictionaries, and `c.Size` is of type Int32.")]
    [InlineData("c.List[\"0\"].Sku == \"A\"", 6, "The index is a number, so leave out the quotes: `c.List[0]`.")]
    [InlineData("c.Array[\"0\"].Sku == \"A\"", 7, "The index is a number, so leave out the quotes: `c.Array[0]`.")]
    [InlineData("c.List[\"A\"].Sku == \"A\"", 6, "The index must be a whole number, as in `c.List[0]`. To find an item by its content, use `c.List.First(x => ...)`.")]
    [InlineData("c.List[0, 1].Sku == \"A\"", 6, "`c.List` takes a single index, as in `c.List[0]`.")]
    [InlineData("c.Sequence[2].Sku == \"A\"", 10, "The items of `c.Sequence` have no index. Use `c.Sequence.Skip(2).First()`.")]
    [InlineData("c.Tags[region] == \"EU\"", 7, "A key that is text needs quotes: `c.Tags[\"region\"]`.")]
    [InlineData("c.Tags['region'] == \"EU\"", 7, "Text needs double quotes: `\"region\"`.")]
    [InlineData("c.Tags[0] == \"EU\"", 6, "The keys of `c.Tags` are text: `c.Tags[\"0\"]`.")]
    [InlineData("c.ById[\"1\"].Sku == \"A\"", 6, "The keys of `c.ById` are numbers, so leave out the quotes: `c.ById[1]`.")]
    [InlineData("c.List.0.Sku == \"A\"", 7, "Use `c.List[0]`.")]
    [InlineData("c.Tags.0 == \"A\"", 7, "Use `c.Tags[\"0\"]`.")]
    [InlineData("c.List.[0].Sku == \"A\"", 6, "There must be no `.` before `[`.")]
    [InlineData("c.List?[0].Sku == \"A\"", 6, "`?[` is not supported. Put `np(...)` around the whole path instead.")]
    [InlineData("c.List[].Sku == \"A\"", 6, "The index is missing between `[` and `]`.")]
    [InlineData("c.List[0.Sku == \"A\"", 6, "This `[` has no matching `]`.")]
    [InlineData("c.List[0]Sku == \"A\"", 9, "There must be a `.` between `]` and a name.")]
    [InlineData("c..Name == \"A\"", 1, "There is a `.` too many.")]
    [InlineData("c.Name. == \"A\"", 6, "There must be a name after this `.`.")]
    [InlineData("row[\"Total\"] > 1", 0, "The type of `row[\"Total\"]` is not known in advance. Convert it first: `int(row[\"Total\"])`.")]
    [InlineData("row[\"a > b\"] != null && 1.5 < row.Total", 30, "The type of `row.Total` is not known in advance. Convert it first: `double(row.Total)`.")]
    [InlineData("c.List.Any(l => l.Tags.Count < row[\"Total\"])", 31, "The type of `row[\"Total\"]` is not known in advance. Convert it first: `int(row[\"Total\"])`.")]
    [InlineData("row[\"A\"] == row[\"B\"] && row[\"C\"] == true", 24, "The type of `row[\"C\"]` is not known in advance. Convert it first: `bool(row[\"C\"])`.")]
    [InlineData("row[\"Paid\"]", 0, "The type of `row[\"Paid\"]` is not known in advance. Convert it first: `bool(row[\"Paid\"])`.")]
    [InlineData("json.total > 1", 5, Json)]
    [InlineData("json[\"total\"] > 1", 4, Json)]
    [InlineData("c.Size == \"[] .. .0\"", null, null)] // what is in quotes is not code
    [InlineData("c.Size > > 1", 9, null)]
    public void Wrong_access_is_explained(string expression, int? position, string hint)
    {
        RuleInput[] inputs = [RuleInput.OfType("c", typeof(Catalog)), RuleInput.OfType("row", typeof(Dictionary<string, object>)), RuleInput.OfType("json", typeof(JsonElement))];

        var error = new RuleEngine().CheckExpression<bool>(expression, inputs);

        Assert.Equal(position, error.Position);
        Assert.Null(error.Suggestion);
        if (hint == null) Assert.Null(error.Hint);
        else Assert.StartsWith(hint, error.Hint);
        if (hint != null) Assert.EndsWith(" " + error.Hint, error.Message);
    }

    [Theory]
    [InlineData("c.List.Length > 1", "Count")]
    [InlineData("c.List.Any(l => l.Tags.Length > 1)", "Count")]
    [InlineData("c.Array.Count > 1", "Length")]
    [InlineData("c.Sequence.size > 1", "Count()")]
    [InlineData("json.GetPropertyy(\"a\") == null", "GetProperty")]
    public void A_wrong_name_is_a_suggestion_rather_than_a_hint(string expression, string suggestion)
    {
        var error = new RuleEngine().CheckExpression<bool>(expression, RuleInput.OfType("c", typeof(Catalog)), RuleInput.OfType("json", typeof(JsonElement)));
        Assert.Equal((suggestion, null), (error.Suggestion, error.Hint));
    }

    /// <summary>Hints are of no use if what they say does not work.</summary>
    [Theory]
    [InlineData("c.List[0].Sku == \"A\" && c.List.Any(x => x.Sku == \"A\") && c.Array[0].Sku == \"A\"")]
    [InlineData("c.Sequence.First().Sku == \"A\" && c.Sequence.Skip(0).First().Sku == \"A\" && c.List.First(x => x.Sku == \"A\") != null")]
    [InlineData("c.Date.Value.Year == 2024 && c.Name.Length == 1 && c.Tags[\"0\"] == \"EU\" && c.ById[1].Sku == \"A\" && np(c.List[0].Sku) == \"A\"")]
    [InlineData("int(row[\"Int32\"]) == 1 && long(row[\"Int64\"]) == 1 && decimal(row[\"Decimal\"]) == 1 && double(row[\"Double\"]) == 1 && float(row[\"Single\"]) == 1")]
    [InlineData("bool(row[\"Boolean\"]) && string(row[\"String\"]) == \"A\" && DateTime(row[\"DateTime\"]) == c.Date && TimeSpan(row[\"TimeSpan\"]) == TimeSpan(row[\"TimeSpan\"])")]
    [InlineData("Guid(row[\"Guid\"]) == Guid(row[\"Guid\"]) && DateTimeOffset(row[\"DateTimeOffset\"]) == DateTimeOffset(row[\"DateTimeOffset\"])")]
    [InlineData("json.GetProperty(\"total\").GetDecimal() == 5")]
    public void What_hints_say_works(string expression)
    {
        var line = new Line { Sku = "A" };
        var date = new DateTime(2024, 3, 9);
        var catalog = new Catalog { Array = [line], List = [line], Sequence = [line], Tags = new() { ["0"] = "EU" }, ById = new() { [1] = line }, Date = date, Name = "A" };
        var row = new object[] { 1, 1L, 1m, 1d, 1f, true, new string('A', 1), date, TimeSpan.Zero, Guid.Empty, new DateTimeOffset(date) }.ToDictionary(v => v.GetType().Name);
        Assert.True(new RuleEngine().EvaluateExpression<bool>(expression, ("c", catalog), ("row", row), ("json", JsonDocument.Parse("{\"total\":5}").RootElement)));
    }

    [Fact]
    public void A_hint_avoids_the_names_of_inputs()
    {
        var error = new RuleEngine().CheckExpression<bool>("c.List.Sku == null", RuleInput.OfType("c", typeof(Catalog)), RuleInput.OfType("X", typeof(int)));
        Assert.Contains("c.List.Any(i => i.Sku == ...)", error.Hint);
    }

    [Fact]
    public void A_table_cell_has_the_hint_too()
    {
        var table = new DecisionTable { Inputs = ["c.List"], Outputs = ["A"], Rows = [new DecisionRow(null, ["_.Sku == \"A\""], ["c[\"Name\"]"])] };
        var errors = table.Validate(RuleInput.OfType("c", typeof(Catalog))).Cast<DecisionCellException>().ToList();
        Assert.StartsWith("`c.List` is a list. Use `c.List[0].Sku`", errors[0].Hint);
        Assert.EndsWith(errors[0].Hint, errors[0].Message);
    }

    [Fact]
    public void Large_invalid_expressions_are_analyzed_in_reasonable_time()
    {
        var nested = string.Concat(Enumerable.Range(0, 30).Select(i => (i == 0 ? "c.List" : $"l{i - 1}.Parts") + $".Any(l{i} => ")) + "l29.Parts.Sku == null" + new string(')', 30);
        var flat = string.Join(" && ", Enumerable.Repeat("row[\"A\"] != null", 500)) + " && row[\"B\"] > 1";
        RuleInput[] inputs = [RuleInput.OfType("c", typeof(Catalog)), RuleInput.OfType("row", typeof(Dictionary<string, object>))];
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.StartsWith("`l29.Parts` is a list.", new RuleEngine().CheckExpression<bool>(nested, inputs).Hint);
        Assert.Contains("int(row[\"B\"])", new RuleEngine().CheckExpression<bool>(flat, inputs).Hint);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
    }

    [Theory]
    [InlineData("ordr != null", 0, "order")]
    [InlineData("order != null && limt > 1", 17, "limit")]
    public void Input_names_are_suggested_with_several_inputs(string expression, int position, string suggestion)
    {
        var error = new RuleEngine().CheckExpression<bool>(expression, OrderInput, RuleInput.OfType("limit", typeof(int)));

        Assert.Equal((position, suggestion), (error.Position, error.Suggestion));
    }

    [Fact]
    public void Error_details_survive_in_params_and_on_repeated_evaluation()
    {
        var rules = new RuleSet([new Rule("R", "x > 1") { LocalParams = [new("x", "order.Totl * 2")] }], ReferenceEngine.Options());

        for (var i = 0; i < 2; i++)
        {
            var exception = Assert.IsType<RuleException>(rules.Evaluate(("order", Order.Sample()))["R"].Exception);
            var cause = Assert.IsType<RuleExpressionException>(exception.InnerException);
            Assert.Equal((6, "Total"), (cause.Position, cause.Suggestion));
        }
    }

    [Theory]
    [InlineData("limit < 5", "limit", "")]
    [InlineData("order.Total > limit && order.ShippedAt.Value.Year > 2000", "limit,order", "order.ShippedAt,order.ShippedAt.Year,order.Total")]
    [InlineData("order.Lines.Any(l => !l.IsGift && !order.Shipments.Any(s => s.OrderLineId == l.LineId))", "order",
        "order.Lines,order.Lines.IsGift,order.Lines.LineId,order.Shipments,order.Shipments.OrderLineId")]
    [InlineData("order.Lines.Where(IsGift).OrderBy(Position).First().Sku == null", "order", "order.Lines,order.Lines.IsGift,order.Lines.Position,order.Lines.Sku")]
    [InlineData("order.Lines[0].Sku.Length > 1", "order", "order.Lines,order.Lines.Sku,order.Lines.Sku.Length")]
    [InlineData("order.Lines.Select(l => l.Sku).Any(s => s.Length > 1)", "order", "order.Lines,order.Lines.Sku,order.Lines.Sku.Length")]
    [InlineData("order.Lines.GroupBy(l => l.Sku).Any(g => g.Any(l => l.Position > 1))", "order", "order.Lines,order.Lines.Position,order.Lines.Sku")]
    [InlineData("orders.Any(o => o.Total > 1)", "orders", "orders.Total")]
    [InlineData("order.Attributes[\"k\"].Length > 1", "order", "order.Attributes,order.Attributes.Length")]
    [InlineData("order.Lines.GroupBy(l => l.Sku).Any(g => g.Key.Length > 1)", "order", "order.Lines,order.Lines.Sku,order.Lines.Sku.Length")]
    [InlineData("(limit > 1 ? order.Lines : orders.First().Lines).Any(l => l.IsGift)", "limit,order,orders",
        "order.Lines,order.Lines.IsGift,orders.Lines,orders.Lines.IsGift")]
    [InlineData("(order ?? orders.First()).Total > 1", "order,orders", "order.Total,orders.Total")]
    public void Lists_what_an_expression_reads(string expression, string inputs, string members)
    {
        var references = new RuleEngine().GetExpressionReferences(expression,
            OrderInput, RuleInput.OfType("orders", typeof(List<Order>)), RuleInput.OfType("limit", typeof(int)));

        Assert.Equal(inputs, string.Join(",", references.Inputs));
        Assert.Equal(members, string.Join(",", references.Members));
    }

    [Fact]
    public void Lists_what_rules_read_through_params_children_and_actions()
    {
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "W",
            GlobalParams = [new("first", "order.Lines.First()"), new("unused", "order.OnHold")],
            Rules =
            [
                new Rule("Params", "sku != null") { LocalParams = [new("sku", "first.Sku")] },
                new Rule
                {
                    RuleName = "Parts", Operator = "And", Guard = "order.Total > 1", Message = "{order.Number}",
                    Rules = [new Rule("Child", "limit > 1")],
                    Actions = new() { OnFailure = new() { Name = "OutputExpression", Context = new() { ["Expression"] = "order.Quantity" } } },
                },
                new Rule("Chained", "true")
                {
                    Actions = new()
                    {
                        OnSuccess = new()
                        {
                            Name = "EvaluateRule",
                            Context = new() { ["additionalInputs"] = new[] { new ScopedParam("d", "order.Deposit") } },
                        },
                    },
                },
                new Rule("Broken", "order.Totl > 1") { Guard = "order.Total > 1" },
            ],
        }]);

        var rules = engine.GetRuleReferences("W", OrderInput, RuleInput.OfType("limit", typeof(int)));

        Assert.Equal(
            [
                "Params: order / order.Lines, order.Lines.Sku / 0",
                "Parts: limit, order / order.Number, order.Quantity, order.Total / 0",
                "Chained: order / order.Deposit / 0",
                "Broken: order / order.Total / 1",
            ],
            rules.Select(r => $"{r.RuleName}: {string.Join(", ", r.Inputs)} / {string.Join(", ", r.Members)} / {r.Errors.Count}"));
    }

    [Fact]
    public void References_include_error_messages_and_untyped_values()
    {
        var rules = new RuleSet(
        [
            new Rule("Message", "false") { ErrorMessage = "Total $(order.Total), first $(first.Sku), $(nope.X), $(order.Nope)", LocalParams = [new("first", "order.Lines[0]")] },
            new Rule("Untyped", "true") { LocalParams = [new("x", "order.Untyped")], Output = "x.Substring(1)" },
        ]);

        var references = rules.GetRuleReferences(OrderInput);

        Assert.All(references, r => Assert.Empty(r.Errors));
        Assert.Equal(["order.Lines", "order.Lines.Sku", "order.Total"], references[0].Members);
        Assert.Equal(["order.Untyped"], references[1].Members);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[null]")]
    public void A_malformed_action_is_an_error_of_its_rule_only(string additionalInputs)
    {
        var engine = RuleEngine.FromJson($$"""
            { "WorkflowName": "W", "Rules": [
              { "RuleName": "A", "Expression": "true", "Actions": { "OnSuccess": { "Name": "EvaluateRule", "Context": { "additionalInputs": {{additionalInputs}} } } } },
              { "RuleName": "B", "Expression": "order.Totl > 1" }] }
            """);

        Assert.Equal(["A", "B"], engine.Validate("W", OrderInput).Select(e => e.RuleName));
        Assert.Equal([1, 1], engine.GetRuleReferences("W", OrderInput).Select(r => r.Errors.Count));
    }

    [Fact]
    public void Schema_covers_every_property_of_the_model()
    {
        var schema = Schema();
        foreach (var type in new[] { typeof(Workflow), typeof(Rule), typeof(ScopedParam), typeof(RuleActions), typeof(ActionInfo), typeof(DecisionTable), typeof(DecisionRow) })
        {
            var expected = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name).Order();
            Assert.Equal(expected, schema.Definitions[type.Name].Properties.Keys.Order());
        }
    }

    [Theory]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Expression": "true", "Guard": "true", "Message": "m", "Output": "1" }] }""", true)]
    [InlineData("""[{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "RuleExpressionType": 0, "ErrorType": "Error", "Expression": "true" }] }]""", true)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Operator": "orElse", "Rules": [{ "RuleName": "C", "Expression": "true" }] }] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R" }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Operator": "Xor", "Rules": [] }] }""", false)]
    [InlineData("""{ "Rules": [] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "WorkflowsToInject": ["V"] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Expression": null }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Expression": "true", "Operator": null, "Rules": null }] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Operator": "And", "Rules": [] }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Expression": "true", "Rules": [{ "RuleName": "C", "Expression": "true" }] }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Expression": "true", "Output": "1", "Actions": { "OnFailure": { "Name": "OutputExpression" } } }] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Expression": "true", "Output": "1", "Actions": { "OnSuccess": { "Name": "OutputExpression" } } }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": "collect", "Inputs": ["x"], "Outputs": ["Cost"], "Rows": [{ "When": ["> 1"], "Then": ["1m"] }] } }""", true)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Rows": [{ "Name": null, "When": null, "Then": [] }] }, "Rules": [] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": 1, "Rows": [{ }] } }""", true)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": "unique", "Rows": [{ }] } }""", true)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": 3, "Rows": [{ }] } }""", true)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": 2, "Rows": [{ }] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": "Unique", "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": "Any", "Rows": [{ }] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Rows": [] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Outputs": ["A b"], "Rows": [{ "Then": ["1"] }] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Rows": [{ }] }, "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Rows": [{ }] }, "WorkflowsToInject": ["V"] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": null }""", false)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": "First", "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": "firstPassed", "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": null, "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", true)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": 7, "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": "Any", "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": "Collect", "DecisionTable": { "Rows": [{ }] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "HitPolicy": null, "DecisionTable": { "Rows": [{ }] } }""", true)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": "FirstPassed", "Rows": [{ }] } }""", false)]
    public void Schema_accepts_what_the_engine_accepts(string json, bool valid)
    {
        Assert.Equal(valid, Schema().Validate(json).Count == 0);
        Assert.Equal(valid, Record.Exception(() => RuleEngine.FromJson(json)) == null);
    }

    private static JsonSchema Schema() =>
        JsonSchema.FromJsonAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "workflow.schema.json"))).GetAwaiter().GetResult();
}
