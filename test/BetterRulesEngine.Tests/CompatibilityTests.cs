using System.Collections;
using System.Dynamic;
using System.Text.Json;
using RulesEngine.ExpressionBuilders;
using RulesEngine.Models;

namespace BetterRulesEngine.Tests;

/// <summary>Existing RulesEngine configurations must behave exactly as before.</summary>
public class CompatibilityTests
{
    public static IEnumerable<object[]> Expressions => new[]
    {
        // operators, literals and keywords of the dialect
        "order.Quantity > 18 AND order.Total >= 1000", "order.Quantity > 18 && !order.OnHold", "order.OnHold == false AND order.ShippedAt != null",
        "order.Quantity = 40 or order.Quantity <> 40", "not order.OnHold", "order.Quantity % 7", "order.Total * 1.5m", "order.Total > order.Quantity * 1.5",
        "order.Deposit / order.Total", "order.Deposit ?? 0m", "order.Deposit / (order.Total == 0 ? null : order.Total)",
        "order.Quantity > 18 ? \"bulk\" : \"single\"", "iif(order.Quantity > 18, 1, 2)", "\"a\" + order.Quantity + \"b\"", "ORDER.number", "null", "1 == 1",
        "order.Quantity in (39, 40)", "np(order.Lines.FirstOrDefault(Sku == \"zz\").Sku)", "order.ShippedAt.Value.Year", "'x'",
        "new (order.Quantity as A, order.Number as B).A", "int?(order.Quantity)", "Convert.ToString(order.Quantity)", "Math.Max(order.Quantity, 50)",
        "order.ShippedAt > DateTime.Parse(\"2024-01-01\")", "order.ShippedAt < DateTime(2025, 1, 1)", "order.Attributes[\"k\"]", "order.Lines[1].Sku",
        "string.Join(\",\", order.Lines.Select(i => i.Sku))", "order.Number.ToUpper().StartsWith(\"N\")",
        "order.Number.CompareTo(\"N0\") >= 0", "order.Number.Equals(\"n1\", StringComparison.OrdinalIgnoreCase)",
        // enums, extension methods and registered types
        "order.Status == \"Paid\"", "order.Status == OrderStatus.Paid", "order.Status < OrderStatus.Closed", "order.Status.ToNumber()",
        "Helpers.ListContains(\"0,2\", order.Status.ToNumber())", "Helpers.OrDefault(order.Deposit, 0m)", "Helpers.Cut(order.Number, 0, 9)",
        "Regex.IsMatch(order.Number, \"^n\\\\d$\", RegexOptions.IgnoreCase)", "ExpressionUtils.CheckContains(\"a\", \"a,b\")",
        // nested lambdas: closed, using inputs, using outer items, both, and two levels of outer items
        "order.Lines.Any(i => i.IsGift)", "order.Lines.Any(IsGift)", "order.Lines.Count(i => i.Position > flag)",
        "order.Lines.Where(i => i.Sku != null && i.Sku.StartsWith(\"C\")).Select(i => i.Sku).FirstOrDefault()",
        "order.Lines.Any(i => order.Shipments.Any(p => p.OrderLineId == i.LineId))",
        "order.Lines.Count(i => !order.Shipments.Any(p => p.OrderLineId == i.LineId && p.Sku.Trim() != \"\"))",
        "order.Lines.Count(i => order.Shipments.Any(p => order.Lines.Any(d => d.LineId == p.OrderLineId && d.Position == i.Position)))",
        "order.Lines.Any(i => order.Shipments.Any(p => order.Lines.Any(d => d.LineId == p.OrderLineId && d.Position == i.Position && p.Sku != null && d.Position > flag)))",
        "order.Lines.OrderByDescending(i => i.Position).Select(i => i.Position * flag).First()", "order.Lines.OrderBy(\"Position desc\").First().Position",
        "order.Lines.Sum(i => i.Position)", "order.Lines.Max(i => i.Position)", "order.Lines.All(i => i.Position > 0)",
        "order.Lines.GroupBy(i => i.IsGift).Select(g => g.Count()).Max()", "order.Lines.Select(new (Sku, Position)).First().Position",
        "order.Lines.Skip(1).Take(2).Count()", "order.Lines.Select(i => i.Position).Contains(flag)", "numbers.Contains(order.Number)",
        "order.Lines.ToDictionary(i => i.LineId).Count", "order.Lines.SelectMany(i => order.Shipments).Count()",
        // errors must stay errors
        "order.Nope", "order.Quantity >", "order.Quantity ^ 1", "order.Lines.First(i => i.Sku == \"zz\").Sku", "Helpers.Fail()", "unknown == 1",
        "order.Quantity.GetType().Name", "File.Exists(\"x\")", "order.Number[..1]", "order.Untyped > 3", "order.Untyped == 5", "nothing == null", "nothing.X == 1",
    }.Select(e => new object[] { e });

    [Theory, MemberData(nameof(Expressions))]
    public void Expression_gives_the_same_value(string expression)
    {
        var order = Order.Sample();
        var numbers = new HashSet<string> { "N1" };
        // The parser never auto-registers types; the engine around it does.
        var settings = ReferenceEngine.Settings();
        settings.CustomTypes = [.. Helpers.Types, typeof(Order), numbers.GetType(), typeof(string), typeof(int), typeof(object), typeof(OrderStatus)];
        var engine = new RuleEngine(ReferenceEngine.Options());

        var expected = Outcome(() => new RuleExpressionParser(settings).Evaluate<object>(expression,
            [new RuleParameter("order", order), new RuleParameter("flag", 2), new RuleParameter("numbers", numbers), new RuleParameter("nothing", (object)null), new RuleParameter("anyStatus", OrderStatus.Draft)]));
        for (var run = 0; run < 2; run++)
        {
            var actual = Outcome(() => engine.EvaluateExpression<object>(expression, ("order", order), ("flag", 2), ("numbers", numbers), ("nothing", null), ("anyStatus", OrderStatus.Draft)));
            Assert.Equal(expected, actual);
        }

        static string Outcome(Func<object> evaluate)
        {
            try
            {
                var value = evaluate();
                return value is IEnumerable and not string ? JsonSerializer.Serialize(value) : $"{value?.GetType()} {value}";
            }
            catch (Exception ex)
            {
                return "error: " + (ex is RuleExpressionException { InnerException: var inner } ? inner : ex).Message;
            }
        }
    }

    [Theory]
    [InlineData("india", 2, 6000, 3, 5)]
    [InlineData("india", 3, 20000, 3, 5)]
    [InlineData("italy", 5, 70000, 9, 20)]
    [InlineData(null, 0, 0, 0, 0)]
    public async Task Discount_demo(string country, int loyaltyFactor, int purchases, int orders, int visits)
    {
        var basic = new { country, loyaltyFactor, totalPurchasesToDate = purchases };
        await ReferenceEngine.AssertSame("""
        [{ "WorkflowName": "Discount", "Rules": [
          { "RuleName": "GiveDiscount10", "SuccessEvent": "10", "ErrorType": "Error", "RuleExpressionType": "LambdaExpression",
            "ErrorMessage": "country $(input1.country), factor $(input1.loyaltyFactor), all $(input2), missing $(input9), unknown $(input1.nope)",
            "Expression": "input1.country == \"india\" AND input1.loyaltyFactor <= 2 AND input1.totalPurchasesToDate >= 5000 AND input2.totalOrders > 2" },
          { "RuleName": "Nested", "Operator": "OrElse", "ErrorMessage": "nested failed", "Rules": [
            { "RuleName": "Loyal", "RuleExpressionType": "LambdaExpression", "Expression": "input1.loyaltyFactor > 3 AND input1.totalPurchasesToDate <= 100000" },
            { "RuleName": "Frequent", "Expression": "input3.noOfVisitsPerMonth > 15" },
            { "RuleName": "Off", "Enabled": false, "Expression": "true" },
            { "RuleName": "Both", "Operator": "And", "Rules": [
              { "RuleName": "A", "Expression": "input2.totalOrders > 2" }, { "RuleName": "B", "Expression": "input1.country.Length > 0" }] }] }] }]
        """, "Discount", ("input1", basic), ("input2", new { totalOrders = orders }), ("input3", new { noOfVisitsPerMonth = visits }));
    }

    [Fact]
    public async Task Global_and_local_params()
    {
        await ReferenceEngine.AssertSame("""
        { "WorkflowName": "W", "WorkflowsToInject": null, "RuleExpressionType": 0,
          "GlobalParams": [{ "Name": "threshold", "Expression": "decimal.Parse(\"1000\")" }, { "Name": "doubled", "Expression": "threshold * 2" }],
          "Rules": [
            { "RuleName": "Locals", "RuleExpressionType": 0, "Properties": null, "Operator": null, "Actions": null,
              "LocalParams": [{ "Name": "gift", "Expression": "order.Lines.FirstOrDefault(IsGift)" },
                              { "Name": "others", "Expression": "order.Lines.Where(i => i.Sku != gift.Sku)" },
                              { "Name": "count", "Expression": "others.Count()" }],
              "Expression": "count == 3 && order.Total > threshold && order.Total < doubled" },
            { "RuleName": "Parent", "Operator": "And", "LocalParams": [{ "Name": "x", "Expression": "order.Quantity + 1" }],
              "Rules": [{ "RuleName": "Child", "LocalParams": [{ "Name": "y", "Expression": "x + 1" }], "Expression": "y == 42 and threshold = 1000" }],
              "Actions": { "OnSuccess": { "Name": "OutputExpression", "Context": { "Expression": "x * 2" } } } },
            { "RuleName": "BadLocal", "LocalParams": [{ "Name": "x", "Expression": "order.Nope" }], "Expression": "true" },
            { "RuleName": "NullLocal", "LocalParams": [{ "Name": "x", "Expression": null }], "Expression": "true" },
            { "RuleName": "ThrowingLocal", "LocalParams": [{ "Name": "x", "Expression": "Helpers.Fail()" }], "Expression": "true" }] }
        """, "W", ("order", Order.Sample()));
    }

    [Theory]
    [InlineData("Helpers.Fail()")]
    [InlineData("nope.X")]
    public async Task Broken_global_param_faults_every_rule(string expression)
    {
        var json = JsonSerializer.Serialize(new
        {
            WorkflowName = "W", GlobalParams = new[] { new { Name = "g", Expression = expression } },
            Rules = new[] { new { RuleName = "A", Expression = "true" }, new { RuleName = "B", Expression = "1 == 1" } },
        });
        var re = new RulesEngine.RulesEngine([json], ReferenceEngine.Settings());
        var expected = await re.ExecuteAllRulesAsync("W", 1);
        var actual = RuleEngine.FromJson(json, ReferenceEngine.Options()).Evaluate("W", RuleInput.Positional(1));
        Assert.All(expected, e => Assert.False(e.IsSuccess || string.IsNullOrEmpty(e.ExceptionMessage)));
        Assert.All(actual, a => Assert.Equal(RuleStatus.Faulted, a.Status));
    }

    /// <summary>The guard / condition / message layout that rule editors typically generate.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Guarded_rules_with_templates(bool hasData)
    {
        const string pending = "!i.IsGift && i.Sku != null && (i.Sku.StartsWith(\"C\") || Helpers.Cut(i.Sku, 0, 3).CompareTo(\"D-0\") >= 0) && " +
            "!order.Shipments.Any(p => p.OrderLineId == i.LineId && p.Sku != null && p.Sku.Trim() != \"\")";
        var json = JsonSerializer.Serialize(new
        {
            WorkflowName = "Checks",
            Rules = new object[]
            {
                new
                {
                    RuleName = "R1", Operator = "And", SuccessEvent = "R1",
                    LocalParams = new[] { new { Name = "limit", Expression = "3" } },
                    Rules = new[]
                    {
                        new { RuleName = "R1 [Guard]", Expression = "order.Lines != null && order.Lines.Any(i => i.Sku != null)" },
                        new { RuleName = "R1 [Condition]", Expression = $"order.Lines.Any(i => {pending}) && limit == 3" },
                    },
                    Actions = new { OnSuccess = new { Name = "Template", Context = new
                    {
                        template = "Items [{string.Join(\", \", order.Lines.Where(i => " + pending +
                                   ").Select(i => i.Sku))}], date {order.ShippedAt:yyyy-MM-dd}, total {order.Total:F1}/{limit}, {order.Deposit}{order.ShippedAt:yyyy}",
                    } } },
                },
                new
                {
                    RuleName = "R2", Expression = "order.Quantity > 0",
                    Actions = new { OnSuccess = new { Name = "Template", Context = new { template = "bad {order.Nope}" } } },
                },
                new { RuleName = "R3", Expression = "true", Actions = new { OnSuccess = new { Name = "Template", Context = new { template = "" } } } },
                new { RuleName = "R4", Expression = "false", Actions = new { OnFailure = new { Name = "Template", Context = new { template = "plain" } } } },
            },
        });
        var order = Order.Sample();
        if (!hasData) order.Lines = null;
        var result = await ReferenceEngine.AssertSame(json, "Checks", ("order", order), ("lookup", new Dictionary<string, List<string>>()));
        if (hasData) Assert.Equal("Items [D-300], date 2024-03-09, total 1234.5/3, 2002024", result["R1"].Output);
    }

    [Theory]
    [InlineData("order.Lines.Any(i => i.Position > 1)")]
    [InlineData("order.Lines.Any(i => i.Position > 100)")]
    [InlineData("order.OnHold")]
    public async Task Guard_and_message_equal_a_nested_rule_with_a_template_action(string condition)
    {
        const string guard = "order.Lines != null && order.Lines.Count > 1";
        const string message = "{string.Join(\", \", order.Lines.Where(i => i.Position > min).Select(i => i.Sku))} on {order.ShippedAt:yyyy-MM-dd}";
        var verbose = JsonSerializer.Serialize(new { WorkflowName = "W", Rules = new[] { new {
            RuleName = "R", Operator = "And", LocalParams = new[] { new { Name = "min", Expression = "1" } },
            Rules = new[] { new { RuleName = "Guard", Expression = guard }, new { RuleName = "Condition", Expression = condition } },
            Actions = new { OnSuccess = new { Name = "Template", Context = new { template = message } } } } } });
        var simple = new RuleSet([new Rule("R", condition) { Guard = guard, Message = message, LocalParams = [new ScopedParam("min", "1")] }], ReferenceEngine.Options());

        foreach (var lines in new[] { Order.Sample().Lines, [], null })
        {
            var order = Order.Sample();
            order.Lines = lines;
            var expected = (await new RulesEngine.RulesEngine([verbose], ReferenceEngine.Settings(RulesEngine.Models.NestedRuleExecutionMode.Performance))
                .ExecuteAllRulesAsync("W", new RuleParameter("order", order)))[0];
            var actual = simple.Evaluate(("order", order)).ThrowIfErrors()[0];
            Assert.Equal(expected.IsSuccess, actual.IsSuccess);
            Assert.Equal(expected.ActionResult.Output, actual.Message);
        }
    }

    [Fact]
    public async Task Injected_workflows_and_chained_rules()
    {
        await ReferenceEngine.AssertSame("""
        [{ "WorkflowName": "Main", "WorkflowsToInject": ["Shared"], "GlobalParams": [{ "Name": "g", "Expression": "10" }], "Rules": [
            { "RuleName": "Chain", "Expression": "order.Quantity > g", "Actions": { "OnSuccess": { "Name": "EvaluateRule", "Context": {
                "workflowName": "Shared", "ruleName": "Sum", "inputFilter": ["order"],
                "additionalInputs": [{ "Name": "extra", "Expression": "order.Quantity + g" }] } } } }] },
         { "WorkflowName": "Shared", "Rules": [
            { "RuleName": "Sum", "Expression": "extra > 0", "Actions": {
                "OnSuccess": { "Name": "OutputExpression", "Context": { "Expression": "extra * 2" } } } },
            { "RuleName": "Plain", "Expression": "order.Quantity == 40", "Actions": {
                "OnSuccess": { "Name": "outputexpression", "Context": { "expression": "new (order.Quantity as Quantity).Quantity" } } } }] }]
        """, "Main", ("order", Order.Sample()));
    }

    [Fact]
    public async Task Action_sees_the_runtime_type_of_weakly_typed_values()
    {
        await ReferenceEngine.AssertSame("""
        { "WorkflowName": "W", "Rules": [{ "RuleName": "R", "Expression": "true",
            "LocalParams": [{ "Name": "x", "Expression": "order.Untyped" }, { "Name": "seq", "Expression": "order.Lines.Select(i => i.Sku)" }],
            "Actions": { "OnSuccess": { "Name": "OutputExpression", "Context": { "Expression": "x + 1 + seq.Count()" } } } }] }
        """, "W", ("order", Order.Sample()));
    }

    [Fact]
    public async Task Expando_inputs()
    {
        dynamic child = new ExpandoObject();
        child.Id = 1;
        child.Tags = new List<string> { "a", "b" };
        IDictionary<string, object> input = new ExpandoObject();
        input["Amount"] = 12.5m;
        input["Missing"] = DBNull.Value;
        input["Nothing"] = null;
        input["Child"] = child;
        input["Children"] = new List<ExpandoObject> { child, child };
        input["Mixed"] = new object[] { 1, 2L };
        input["Empty"] = new List<int>();

        // The generated class instances are not comparable, so compare values rather than whole results.
        foreach (var expression in new[]
        {
            "input.Amount * 2", "input.Missing == null", "input.Nothing == null", "input.Child.Tags[1]", "input.Children.Count(c => c.Id == 1)",
            "input.Children.Any(c => c.Tags.Contains(\"b\"))", "input.Mixed.Count(x => x > 1)", "input.Empty.Count", "input.amount > 3",
        })
        {
            var json = JsonSerializer.Serialize(new { WorkflowName = "W", Rules = new[] { new { RuleName = "R", Expression = "true",
                Actions = new { OnSuccess = new { Name = "OutputExpression", Context = new { Expression = expression } } } } } });
            var expected = await new RulesEngine.RulesEngine([json]).ExecuteAllRulesAsync("W", new RuleParameter("input", input));
            var actual = await RuleEngine.FromJson(json).ExecuteAsync("W", ("input", input));
            Assert.Null(expected[0].ActionResult.Exception);
            Assert.Null(actual[0].OutputException);
            Assert.Equal(expected[0].ActionResult.Output, actual[0].Output);
        }
    }
}
