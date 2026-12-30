using System.Dynamic;
using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

/// <summary>Expressions must not reach other types through reflection, unless the options allow it.</summary>
public class ReflectionTests
{
    private static RuleInput[] Inputs()
    {
        var order = Order.Sample();
        order.Untyped = typeof(string);
        var bag = new ExpandoObject();
        ((IDictionary<string, object>)bag)["T"] = typeof(string);
        return
        [
            ("order", order), RuleInput.Of("bag", bag), RuleInput.Of<object>("u", typeof(string)),
            ("dict", new Dictionary<string, object> { ["T"] = typeof(string), ["Assembly"] = "a key" }),
        ];
    }

    private static object Run(string expression, RuleEngineOptions options = null) =>
        new RuleEngine(options ?? new RuleEngineOptions()).EvaluateExpression<object>(expression, Inputs());

    [Theory]
    [InlineData("order.GetType().Assembly")]
    [InlineData("order.GetType().BaseType.Name")]
    [InlineData("order.GetType().GetProperties().Length")]
    [InlineData("order.GetType().Assembly.DefinedTypes.First(t => t.Name == \"Order\").DeclaredMethods.Count()")]
    [InlineData("order.Lines.Any(l => l.GetType().IsPublic)")]
    [InlineData("order.Lines.Select(GetType().Assembly).First()")]
    [InlineData("(true ? order.GetType() : null).Assembly")]
    [InlineData("new(order.GetType() as t).t.Assembly")]
    [InlineData("new[] { order.GetType() }.First().Assembly")]
    [InlineData("np(order.GetType().Assembly)")]
    [InlineData("Type.GetType(\"System.Environment\")")]
    [InlineData("u.Assembly")]
    public void Reflection_is_rejected_when_parsing(string expression)
    {
        var error = Assert.IsType<ExpressionParseException>(Assert.Throws<RuleExpressionException>(() => Run(expression)).InnerException);
        Assert.Contains(nameof(RuleEngineOptions.AllowReflection), error.Message);
        Assert.NotNull(new RuleEngine().CheckExpression<object>(expression, Inputs()));
    }

    /// <summary>Here the type of the value is only known at execution.</summary>
    [Theory]
    [InlineData("order.Untyped.Assembly")]
    [InlineData("order.Untyped.Assembly.Location")]
    [InlineData("dict[\"T\"].Assembly")]
    [InlineData("object(order.GetType()).Assembly")]
    [InlineData("as(order.GetType(), \"System.Object\").Assembly")]
    [InlineData("new(order.GetType() as t)[\"t\"].Assembly")]
    [InlineData("new[] { order.GetType(), \"a\" }[0].Assembly")]
    [InlineData("order.Lines.Select(l => object(l.GetType())).First().Assembly")]
    [InlineData("order.Lines.Any(l => object(l.GetType()).IsPublic != null)")]
    public void Reflection_on_untyped_values_is_rejected_when_executed(string expression)
    {
        var error = Assert.ThrowsAny<RuleException>(() => Run(expression));
        Assert.Contains(nameof(RuleEngineOptions.AllowReflection), error.ToString());
    }

    [Theory]
    [InlineData("order.GetType().Name", "Order")]
    [InlineData("order.Quantity.GetType().FullName", "System.Int32")]
    [InlineData("order.GetType().Namespace", "BetterRulesEngine.Tests")]
    [InlineData("order.GetType().ToString()", "BetterRulesEngine.Tests.Order")]
    [InlineData("order.GetType() == order.GetType()", true)]
    [InlineData("order.GetType().Equals(order.Quantity.GetType())", false)]
    [InlineData("bag.T.FullName", "System.String")]
    [InlineData("order.Untyped.Name", "String")]
    [InlineData("dict[\"T\"].Name", "String")]
    [InlineData("object(dict).Assembly", "a key")]
    public void Names_and_comparisons_are_allowed(string expression, object expected) => Assert.Equal(expected, Run(expression));

    [Fact]
    public void Untyped_values_that_are_not_reflection_are_not_affected()
    {
        var order = Order.Sample();
        order.Untyped = order.Lines[1];
        Assert.Equal("C-200", new RuleEngine().EvaluateExpression<object>("order.Untyped.Sku", ("order", order)));
    }

    [Theory]
    [InlineData("order.GetType().Assembly.FullName")]
    [InlineData("order.Untyped.Assembly.FullName")]
    public void Can_be_allowed(string expression) =>
        Assert.Contains("Version=", (string)Run(expression, new RuleEngineOptions { AllowReflection = true }));

    [Fact]
    public void Applies_to_every_part_of_a_rule()
    {
        const string expression = "order.GetType().Assembly.FullName";
        Rule[] rules =
        [
            new("Rule", $"{expression} != null"),
            new("Local", "a != null") { LocalParams = [new("a", expression)] },
            new("Output", "true") { Actions = new() { OnSuccess = new() { Name = "OutputExpression", Context = new() { ["expression"] = expression } } } },
        ];
        foreach (var rule in rules)
        {
            var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [rule] }]);
            Assert.Contains(nameof(RuleEngineOptions.AllowReflection), Assert.Single(engine.Validate("W", Inputs())).ToString());
        }
    }

    [Theory]
    [InlineData("$(t.FullName)", false, "BetterRulesEngine.Tests.Order")]
    [InlineData("$(t.Assembly.FullName)", false, "$(t.Assembly.FullName)")]
    [InlineData("$(order.Untyped.IsPublic)", false, "$(order.Untyped.IsPublic)")]
    [InlineData("$(order.Untyped.IsPublic)", true, "true")]
    public void Applies_to_placeholders_of_error_messages(string message, bool allow, string expected)
    {
        var rule = new Rule("R", "false") { ErrorMessage = message, LocalParams = [new("t", "order.GetType()")] };
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [rule] }], new RuleEngineOptions { AllowReflection = allow });
        Assert.Equal(expected, engine.Evaluate("W", Inputs())[0].ErrorMessage);
    }

    [Fact]
    public void Applies_to_other_languages()
    {
        var options = new RuleEngineOptions().AddLanguage("C", new TypeLanguage());
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new Rule("R", "x") { RuleExpressionType = "C" }] }], options);
        Assert.Contains(nameof(RuleEngineOptions.AllowReflection), Assert.Single(engine.Validate("W", Inputs())).ToString());
    }

    [Fact]
    public void Says_where()
    {
        var error = (ExpressionParseException)new RuleEngine().CheckExpression<object>("order.GetType().Assembly", Inputs()).InnerException;
        Assert.Equal("order.GetType().".Length, error.Position);
    }

    [Fact]
    public void Long_conditions_can_be_checked()
    {
        var expression = string.Join(" || ", Enumerable.Range(100, 5000).Select(i => $"order.Quantity == {i}"));
        Assert.Null(new RuleEngine().CheckExpression<bool>(expression, Inputs()));
        Assert.NotNull(new RuleEngine().CheckExpression<bool>("order.GetType().IsPublic || " + expression, Inputs()));
    }

    private sealed class TypeLanguage : IExpressionLanguage
    {
        public Expression Parse(ExpressionSource source) =>
            Expression.Property(Expression.Call(source.Parameters[0], nameof(GetType), null), nameof(Type.IsPublic));
    }
}
