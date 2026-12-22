using System.Reflection;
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
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "HitPolicy": "Any", "Rows": [{ }] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Rows": [] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Outputs": ["A b"], "Rows": [{ "Then": ["1"] }] } }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Rows": [{ }] }, "Rules": [{ "RuleName": "R", "Expression": "true" }] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": { "Rows": [{ }] }, "WorkflowsToInject": ["V"] }""", false)]
    [InlineData("""{ "WorkflowName": "W", "DecisionTable": null }""", false)]
    public void Schema_accepts_what_the_engine_accepts(string json, bool valid)
    {
        Assert.Equal(valid, Schema().Validate(json).Count == 0);
        Assert.Equal(valid, Record.Exception(() => RuleEngine.FromJson(json)) == null);
    }

    private static JsonSchema Schema() =>
        JsonSchema.FromJsonAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "workflow.schema.json"))).GetAwaiter().GetResult();
}
