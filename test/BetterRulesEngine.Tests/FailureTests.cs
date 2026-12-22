using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

/// <summary>What is reported when a valid expression fails while it is evaluated.</summary>
public class FailureTests
{
    public static class Probe
    {
        [ThreadStatic] public static int Calls;
        public static bool FailOnce() => ++Calls == 1 ? throw new InvalidOperationException("boom") : true;
        public static bool FailDifferently() => throw new InvalidOperationException("boom " + ++Calls);
        public static string NullThenFail() => ++Calls == 1 ? null : throw new NullReferenceException();
        public static bool Cancel() => throw new OperationCanceledException("gave up " + ++Calls);
        public static bool OnOtherThread(IEnumerable<OrderLine> lines, Func<OrderLine, bool> test)
        {
            Exception error = null;
            var thread = new Thread(() => error = Record.Exception(() => lines.Any(test)));
            thread.Start();
            thread.Join();
            return error == null ? true : throw error;
        }
    }

    private static Order Broken()
    {
        var order = Order.Sample();
        (order.Number, order.Deposit, order.ShippedAt, order.Untyped) = (null, null, null, "text");
        order.Lines[2].Position = 0;
        return order;
    }

    private static RuleEngine Engine(bool explain = true, params Workflow[] workflows) =>
        new(workflows, new RuleEngineOptions { ExplainErrors = explain }.AddTypes(Helpers.Types).AddTypes(typeof(Probe))
            .AddAction("Template", c => c.Format(c.Arguments.Get<string>("template"))));

    private static RuleException Fail(string expression, bool explain = true) =>
        Assert.Throws<RuleException>(() => Engine(explain).EvaluateExpression<object>(expression, ("order", Broken()), ("query", Broken().Lines.AsQueryable()), ("numbers", new[] { 3, 0 })));

    [Theory]
    [InlineData("order.Quantity > 1 && order.Number.Length > 1", "`order.Number` is null, so `.Length` cannot be read.")]
    [InlineData("order.Number.Trim().StartsWith(\"D\")", "`order.Number` is null, so `.Trim()` cannot be called.")]
    [InlineData("order.Lines.Any(l => l.Sku.StartsWith(\"X\"))", "`l.Sku` is null for l = order.Lines[3], so `.StartsWith(\"X\")` cannot be called.")]
    [InlineData("order.Lines.Any(Sku.StartsWith(\"X\"))", "`it.Sku` is null for it = order.Lines[3], so `.StartsWith(\"X\")` cannot be called.")]
    [InlineData("order.Lines.Any(l => order.Shipments.Any(s => s.Sku == l.Sku.Trim()))", "`l.Sku` is null for l = order.Lines[3], s = order.Shipments[0], so `.Trim()` cannot be called.")]
    [InlineData("order.Lines.Where(l => l.Sku != \"a => b\").Select(x => x.Sku.Length).Sum() > 1", "`x.Sku` is null, so `.Length` cannot be read.")]
    [InlineData("order.Lines.Where(l => l.Position / l.Position > 0).Count() > 1", "`l.Position / l.Position` failed for l = order.Lines[2]: *")]
    [InlineData("numbers.All(n => 6 / n > 1)", "`6 / n` failed for n = numbers[1]: *")]
    [InlineData("order.Deposit.Value > 1", "`order.Deposit` is null, so `.Value` cannot be read.")]
    [InlineData("order.ShippedAt.Value.Year > 1", "`order.ShippedAt` is null, so `.Value` cannot be read.")]
    [InlineData("decimal(order.Deposit) > 1", "`order.Deposit` is null, so it cannot be used as Decimal.")]
    [InlineData("int(order.Untyped) > 1", "`order.Untyped` is of type String, so it cannot be used as Int32.")]
    [InlineData("order.Attributes[\"region\"] == \"EU\"", "`order.Attributes[\"region\"]` failed: *")]
    [InlineData("order.Lines.First(l => l.Sku == \"Z\").Position > 1", "`order.Lines.First(l => l.Sku == \"Z\")` failed: *")]
    [InlineData("order.Lines[7].Position > 1", "`order.Lines[7]` failed: *")]
    [InlineData("numbers[7] > 1", "`numbers[7]` failed: *")]
    [InlineData("Helpers.ListContains(order.Number, \"a\")", "`Helpers.ListContains(order.Number, \"a\")` failed (`order.Number` is null): *")]
    [InlineData("new(order.Quantity as A, order.Number.Length as B)", "`order.Number` is null, so `.Length` cannot be read.")]
    [InlineData("order.OnHold ? 1 : order.Number.Length", "`order.Number` is null, so `.Length` cannot be read.")]
    [InlineData("query.Any(l => l.Sku.StartsWith(\"X\"))", "`query.Any(l => l.Sku.StartsWith(\"X\"))` failed: *")]
    public void Names_the_part_that_failed(string expression, string message)
    {
        var error = Fail(expression);

        if (message.EndsWith("*")) message = message.Substring(0, message.Length - 1) + error.InnerException.Message;
        Assert.Equal(message, error.Failure?.Message);
        Assert.Equal($"Error while evaluating expression `{expression}` - {message}", error.Message);
        Assert.Equal(expression, error.Expression);

        var plain = Fail(expression, explain: false);
        Assert.Null(plain.Failure);
        Assert.Equal((plain.InnerException.GetType(), plain.InnerException.Message), (error.InnerException.GetType(), error.InnerException.Message));
        Assert.Equal($"Error while evaluating expression `{expression}` - {plain.InnerException.Message}", plain.Message);
    }

    [Fact]
    public void Values_are_properties_and_not_in_the_message()
    {
        var failure = Fail("order.Lines.Any(l => order.Quantity / l.Position > 100)").Failure;

        Assert.Equal("order.Quantity / l.Position", failure.Part);
        Assert.Equal((40, 0), (failure.Values["order.Quantity"], failure.Values["l.Position"]));
        Assert.Equal("D-300", Assert.IsType<OrderLine>(failure.Values["l"]).Sku);
        Assert.DoesNotContain("40", failure.Message);
        Assert.DoesNotContain("D-300", failure.Message);
    }

    [Theory]
    [InlineData("Probe.FailOnce()", 2)]
    [InlineData("Probe.FailDifferently()", 2)]
    public void Says_nothing_rather_than_guess(string expression, int calls)
    {
        Probe.Calls = 0;
        var error = Fail(expression);
        Assert.Null(error.Failure);
        Assert.Contains(error.InnerException.Message, error.Message);
        Assert.Equal(calls, Probe.Calls);
    }

    [Fact]
    public void Expressions_that_gave_up_are_not_run_again()
    {
        Probe.Calls = 0;
        Assert.Throws<OperationCanceledException>(() => Engine().EvaluateExpression<bool>("Probe.Cancel()"));
        Assert.Equal(1, Probe.Calls);

        var engine = Engine(true, new Workflow { WorkflowName = "W", Rules = [new Rule("R", "Probe.Cancel()")] });
        Assert.Equal("Error while executing rule : R - gave up 2", engine.Evaluate("W")["R"].Exception.Message);
        Assert.Equal(2, Probe.Calls);
    }

    private static readonly Workflow Rules = new()
    {
        WorkflowName = "W",
        Rules =
        [
            new Rule("Condition", "order.Number.Length > 1"),
            new Rule("Guard", "true") { Guard = "order.Number.Length > 1" },
            new Rule("Param", "a > 1") { LocalParams = [new() { Name = "a", Expression = "order.Quantity" }, new() { Name = "b", Expression = "order.Number" }, new() { Name = "c", Expression = "b.Length + a" }] },
            new Rule("Output", "true") { Output = "order.Number.Length" },
            new Rule("Message", "true") { Message = "{order.Quantity} {order.Number.Length}" },
            new Rule("Action", "true") { Actions = new() { OnSuccess = new() { Name = "OutputExpression", Context = new() { ["expression"] = "order.Number.Length" } } } },
            new Rule("Template", "true") { Actions = new() { OnSuccess = new() { Name = "Template", Context = new() { ["template"] = "{order.Number.Length}" } } } },
        ],
    };

    [Theory]
    [InlineData("Condition", "order.Number.Length > 1", "Error while executing rule : Condition - ")]
    [InlineData("Guard", "order.Number.Length > 1", "Error while executing rule : Guard - ")]
    [InlineData("Param", "b.Length + a", "Error while executing scoped params for rule `Param` - param `c`: ", "b")]
    [InlineData("Output", "order.Number.Length", "Error in the message or output of rule `Output` - ")]
    [InlineData("Message", "order.Number.Length", "Error in the message or output of rule `Message` - ")]
    [InlineData("Action", "order.Number.Length", "Error while executing action `OutputExpression` of rule `Action` - ")]
    [InlineData("Template", "order.Number.Length", "Error while executing action `Template` of rule `Template` - ")]
    public async Task Every_error_names_its_own_expression(string rule, string expression, string prefix, string isNull = "order.Number")
    {
        foreach (var explain in new[] { true, false })
        {
            var result = (await Engine(explain, Rules).ExecuteAsync("W", ("order", Broken())))[rule];
            var error = Assert.IsType<RuleException>(result.Exception ?? result.OutputException);

            Assert.IsType<NullReferenceException>(error.InnerException);
            Assert.Equal(rule, error.RuleName);
            if (explain)
            {
                Assert.Equal(prefix + $"`{isNull}` is null, so `.Length` cannot be read.", error.Message);
                Assert.Equal(expression, error.Expression);
            }
            else
            {
                Assert.EndsWith(" - " + error.InnerException.Message, error.Message);
                Assert.Equal(rule == "Param" ? null : expression, error.Expression); // which of several params it was takes a second run
            }
        }
    }

    [Fact]
    public void Params_that_were_null_are_not_run_again()
    {
        Probe.Calls = 0;
        var workflow = new Workflow
        {
            WorkflowName = "W",
            Rules = [new Rule("R", "true") { LocalParams = [new() { Name = "a", Expression = "Probe.NullThenFail()" }, new() { Name = "b", Expression = "order.Number.Length" }] }],
        };
        var error = Engine(true, workflow).Evaluate("W", ("order", Broken()))["R"].Exception;
        Assert.Equal("Error while executing scoped params for rule `R` - param `b`: `order.Number` is null, so `.Length` cannot be read.", error.Message);
        Assert.Equal(1, Probe.Calls);
    }

    [Fact]
    public void Params_after_the_one_that_failed_are_not_run()
    {
        Probe.Calls = 0;
        var workflow = new Workflow
        {
            WorkflowName = "W",
            Rules = [new Rule("R", "true") { LocalParams = [new() { Name = "a", Expression = "Probe.FailOnce()" }, new() { Name = "b", Expression = "Probe.FailOnce()" }] }],
        };
        var error = Assert.IsType<RuleException>(Engine(true, workflow).Evaluate("W")["R"].Exception);
        Assert.Equal("Error while executing scoped params for rule `R` - param `a`: boom", error.Message);
        Assert.Equal("Probe.FailOnce()", error.Expression);
        Assert.Null(error.Failure);
        Assert.Equal(2, Probe.Calls);
    }

    [Fact]
    public void A_failed_global_param_is_named_on_every_rule()
    {
        var workflow = new Workflow
        {
            WorkflowName = "W", GlobalParams = [new() { Name = "size", Expression = "order.Number.Length" }],
            Rules = [new Rule("A", "true"), new Rule("B", "size > 1")],
        };
        foreach (var result in Engine(true, workflow).Evaluate("W", ("order", Broken())))
        {
            var error = Assert.IsType<RuleException>(result.Exception);
            Assert.Equal($"Error in global params for rule `{result.RuleName}` - param `size`: `order.Number` is null, so `.Length` cannot be read.", error.Message);
            Assert.Equal("order.Number.Length", error.Expression);
        }
    }

    [Fact]
    public void Values_typed_only_at_run_time_are_explained_too()
    {
        var workflow = new Workflow { WorkflowName = "W", Rules = [new Rule("R", "true") { Output = "order.Number.Length" }] };
        var result = Engine(true, workflow).Evaluate("W", RuleInput.Of<object>("order", Broken()))["R"];
        Assert.EndsWith("`order.Number` is null, so `.Length` cannot be read.", result.OutputException.Message);
    }

    [Fact]
    public void A_table_names_the_cell_that_failed()
    {
        var table = new DecisionTable
        {
            Inputs = ["order.Quantity", "order.Number"], Outputs = ["Cost", "Size"],
            Rows = [new DecisionRow("Prefix", ["> 1", "_.StartsWith(\"X\")"], ["1", "2"])],
        };
        Check(table, "Row 1 `Prefix`, input `order.Number`, cell `_.StartsWith(\"X\")`: `order.Number` is null, so `.StartsWith(\"X\")` cannot be called.", "order.Number", false);

        table = new DecisionTable { Inputs = ["order.Quantity"], Outputs = ["Cost", "Size"], Rows = [new DecisionRow(null, ["> 1"], ["1", "order.Number.Length"])] };
        Check(table, "Row 1, output `Size`, cell `order.Number.Length`: `order.Number` is null, so `.Length` cannot be read.", "Size", true);

        static void Check(DecisionTable table, string message, string column, bool isOutput)
        {
            var errors = Assert.Throws<AggregateException>(() => table.Evaluate(("order", Broken())));
            var cell = Assert.IsType<DecisionCellException>(Assert.Single(errors.InnerExceptions));
            Assert.Equal((message, column, isOutput, 1), (cell.Message, cell.Column, cell.IsOutput, cell.RowNumber));
            Assert.IsType<NullReferenceException>(cell.InnerException);
            Assert.NotNull(cell.Failure);
        }
    }

    [Fact]
    public void A_table_whose_cells_do_not_fail_again_is_not_run_a_third_time()
    {
        Probe.Calls = 0;
        var workflow = new Workflow
        {
            WorkflowName = "T",
            DecisionTable = new DecisionTable { Inputs = ["n"], Outputs = ["Cost"], Rows = [new DecisionRow(null, ["_ > 0 && Probe.FailOnce()"], ["1"])] },
        };
        var errors = Assert.Throws<AggregateException>(() => Engine(true, workflow).EvaluateTable("T", ("n", 4)));
        var error = Assert.IsAssignableFrom<RuleException>(Assert.Single(errors.InnerExceptions));
        Assert.Null(error.Failure);
        Assert.Equal("boom", error.InnerException.Message);
        Assert.Equal(2, Probe.Calls);
    }

    /// <summary>x = null, then x.Length: running it again could change data.</summary>
    private sealed class AssigningLanguage : IExpressionLanguage
    {
        public Expression Parse(ExpressionSource source)
        {
            var x = Expression.Variable(typeof(string));
            return Expression.Block([x], Expression.Assign(x, Expression.Constant(null, typeof(string))),
                Expression.GreaterThan(Expression.Property(x, "Length"), Expression.Constant(1)));
        }
    }

    [Fact]
    public void Custom_languages_that_assign_report_the_original_error()
    {
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new Rule("R", "x") { RuleExpressionType = "A" }] }],
            new RuleEngineOptions().AddLanguage("A", new AssigningLanguage()));
        var error = Assert.IsType<RuleException>(engine.Evaluate("W")["R"].Exception);
        Assert.Null(error.Failure);
        Assert.Equal("x", error.Expression);
        Assert.EndsWith(error.InnerException.Message, error.Message);
    }

    private sealed class OtherThreadLanguage : IExpressionLanguage
    {
        public Expression Parse(ExpressionSource source)
        {
            Expression<Func<Order, bool>> test = order => Probe.OnOtherThread(order.Lines, l => l.Sku.Length > 100);
            return Expression.Invoke(test, source.Parameters[0]);
        }
    }

    [Fact]
    public void Lambdas_run_on_another_thread_are_not_explained()
    {
        var engine = new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new Rule("R", "x") { RuleExpressionType = "T" }] }],
            new RuleEngineOptions().AddLanguage("T", new OtherThreadLanguage()));
        var error = Assert.IsType<RuleException>(engine.Evaluate("W", ("order", Broken()))["R"].Exception);
        Assert.IsType<NullReferenceException>(error.InnerException);
        Assert.Null(error.Failure);
    }

    [Fact]
    public void Long_conditions_and_several_threads()
    {
        var text = string.Join(" && ", Enumerable.Repeat("order.Quantity > 1", 1000)) + " && order.Number.Length > 1";
        var engine = Engine(true, new Workflow { WorkflowName = "W", Rules = [new Rule("R", text)] });
        Parallel.For(0, 200, i => Assert.EndsWith("`order.Number` is null, so `.Length` cannot be read.", engine.Evaluate("W", ("order", Broken()))["R"].Exception.Message));
    }
}
