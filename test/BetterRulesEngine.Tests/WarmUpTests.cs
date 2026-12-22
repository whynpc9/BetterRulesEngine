using System.Data;
using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

/// <summary>What is compiled, and how often.</summary>
public class WarmUpTests
{
    private int _compiled;

    private RuleEngineOptions Counting() => new()
    {
        ExpressionCompiler = lambda =>
        {
            Interlocked.Increment(ref _compiled);
            return lambda.Compile();
        },
    };

    [Fact]
    public void A_condition_shared_by_rules_is_compiled_once()
    {
        var rules = new RuleSet(Enumerable.Range(0, 10).Select(i => new Rule("R" + i, "x > 1") { Guard = "x != 0" }), Counting());

        Assert.True(rules.Evaluate(("x", 5)).AllPassed);
        Assert.Equal(2, _compiled);
    }

    [Fact]
    public void Threads_that_need_the_same_code_compile_it_once()
    {
        var rules = new RuleSet(Enumerable.Range(0, 40).Select(i => new Rule("R" + i, i % 2 == 0 ? "x > 1" : "x > 0") { Guard = "x != 0" })
            .Append(new Rule("Param", "y > 1") { LocalParams = [new("y", "x * 2")] }), Counting());
        using var start = new Barrier(8);

        var threads = Enumerable.Range(0, 8).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            if (i % 2 == 0) rules.Evaluate(("x", 5));
            else rules.Validate(RuleInput.OfType("x", typeof(int)));
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Equal(5, _compiled);
    }

    [Fact]
    public void Sharing_does_not_depend_on_the_size_of_the_expression_cache()
    {
        var options = Counting();
        options.MaxCachedExpressions = 1;

        new RuleSet([new Rule("1", "x > 1"), new Rule("2", "x > 2"), new Rule("3", "x > 1")], options).Evaluate(("x", 5));

        Assert.Equal(2, _compiled);
    }

    [Fact]
    public void A_misspelled_column_is_an_error()
    {
        var error = new RuleEngine().CheckExpression<bool>("row.Ttoal == null", new RowSchema(("Total", typeof(int?))).InputType("row"));

        Assert.Equal("Total", error.Suggestion);
    }

    [Fact]
    public void Ignored_columns_may_repeat_and_equal_schemas_share_a_type()
    {
        RowSchema Schema() => new(("Quantity", typeof(int)));
        var pairs = new KeyValuePair<string, object>[] { new("Quantity", 3), new("Extra", 1), new("Extra", 2) };

        Assert.True(new RuleEngine().EvaluateExpression<bool>("row.Quantity == 3", Schema().Input("row", pairs)));
        Assert.Same(Schema().InputType("row").DeclaredType, Schema().InputType("row").DeclaredType);
    }

    [Fact]
    public void A_condition_is_not_shared_if_its_names_differ_in_meaning()
    {
        var rules = new RuleSet(
        [
            new Rule("Input", "x > 1"),
            new Rule("Param", "x > 1") { LocalParams = [new("x", "0")] },
            new Rule { RuleName = "Child", Operator = "And", LocalParams = [new("x", "x + 1")], Rules = [new Rule("C", "x == 6")] },
        ]);

        Assert.Equal([true, false, true], rules.Evaluate(("x", 5)).Select(r => r.IsSuccess));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Validate_compiles_many_rules_and_reports_errors_in_order(bool parallel)
    {
        var rules = new RuleSet(Enumerable.Range(0, 300).Select(i => new Rule("R" + i, i % 50 == 7 ? "x > nope" : "x > " + i) { Output = "x + " + i }), parallel ? new RuleEngineOptions() : Counting());

        var errors = rules.Validate(RuleInput.OfType("x", typeof(int)));

        Assert.Equal(["R7", "R57", "R107", "R157", "R207", "R257"], errors.Select(e => e.RuleName));
        var compiled = _compiled;
        Assert.Equal(5, rules.Evaluate(("x", 5)).Passed.Count());
        Assert.Equal(compiled, _compiled);
    }

    [Fact]
    public void Rows_with_a_schema_are_compiled_once_whichever_columns_are_null()
    {
        var schema = new RowSchema(("Total", typeof(decimal?)), ("Number", typeof(string)), ("Quantity", typeof(int)), ("Status", typeof(OrderStatus)));
        var rules = new RuleSet([new Rule("R", "row.Total == null || row.Total > 10 && row.Number.StartsWith(\"N\") && row.Status == \"Paid\"") { Message = "{row.Number}: {row.Total:F2}" }], Counting());
        Assert.Empty(rules.Validate(schema.InputType("row")));
        var compiled = _compiled;

        // A database may deliver other numeric types than the model has.
        var full = new Dictionary<string, object> { ["Total"] = 12.5, ["Number"] = "N1", ["Quantity"] = 3L, ["Status"] = 2, ["Other"] = 1 };
        Assert.Equal("N1: 12.50", rules.Evaluate(schema.Input("row", full))["R"].Message);
        Assert.Equal(": ", rules.Evaluate(schema.Input("row", new Dictionary<string, object> { ["Quantity"] = 1, ["Status"] = "paid" }))["R"].Message);
        Assert.Equal(compiled, _compiled);
    }

    [Fact]
    public void Rows_of_a_data_table()
    {
        var table = new DataTable();
        table.Columns.Add(new DataColumn("Number", typeof(string)));
        table.Columns.Add(new DataColumn("Code", typeof(string)) { AllowDBNull = false });
        table.Columns.Add(new DataColumn("Total", typeof(decimal)));
        table.Columns.Add(new DataColumn("OnHold", typeof(bool)) { AllowDBNull = false });
        table.Rows.Add("N1", "C1", 20m, true);
        table.Rows.Add(DBNull.Value, "C2", DBNull.Value, false);
        var schema = RowSchema.FromTable(table);
        var rules = new RuleSet([new Rule("Large", "row.Total > 10"), new Rule("Held", "row.OnHold")]);

        Assert.Equal([true, true], rules.Evaluate(schema.Input("row", table.Rows[0])).ThrowIfErrors().Select(r => r.IsSuccess));
        Assert.Equal([false, false], rules.Evaluate(schema.Input("row", table.Rows[1])).ThrowIfErrors().Select(r => r.IsSuccess));
    }

    [Fact]
    public void All_columns_of_a_data_table_can_be_made_nullable()
    {
        var table = new DataTable();
        table.Columns.Add(new DataColumn("Code", typeof(string)) { AllowDBNull = false });
        table.Columns.Add(new DataColumn("Total", typeof(decimal)) { AllowDBNull = false });
        table.Columns.Add(new DataColumn("Quantity", typeof(int)));
        var schema = RowSchema.FromTable(table, allColumnsNullable: true);
        var rules = new RuleSet([new Rule("R", "row.Code == null && row.Total == null && row.Quantity == null"), new Rule("Large", "row.Total > 10")], Counting());
        Assert.Empty(rules.Validate(schema.InputType("row")));
        var compiled = _compiled;

        var other = new DataTable(); // has none of the columns but one, which is null
        other.Columns.Add("Total", typeof(decimal));
        RuleInput[] empty =
        [
            schema.Input("row", other.Rows.Add(DBNull.Value)),
            schema.Input("row", new Dictionary<string, object>()),
            schema.Input("row", new Dictionary<string, object> { ["Code"] = null, ["Total"] = DBNull.Value, ["Quantity"] = null }),
        ];
        foreach (var input in empty)
        {
            Assert.Equal([true, false], rules.Evaluate(input).ThrowIfErrors().Select(r => r.IsSuccess));
        }

        Assert.Equal([false, true], rules.Evaluate(schema.Input("row", table.Rows.Add("C1", 20m, 1))).ThrowIfErrors().Select(r => r.IsSuccess));
        Assert.Equal(compiled, _compiled);
    }

    private static DataTable OrderTable()
    {
        var table = new DataTable();
        table.Columns.Add("Number", typeof(string));
        table.Columns.Add(new DataColumn("Total", typeof(decimal)) { AllowDBNull = false });
        table.Columns.Add("OnHold", typeof(bool));
        return table;
    }

    [Fact]
    public void Data_rows_can_be_inputs_and_tables_with_equal_columns_share_what_is_compiled()
    {
        var rules = new RuleSet([new Rule("Large", "order.Total > 10") { Message = "{order.Number}: {order.Total:F2}" }, new Rule("Held", "order.OnHold == true")],
            Counting().AddDataRowAdapter());
        Assert.Empty(rules.Validate(RowSchema.FromTable(OrderTable(), true).InputType("order")));
        var compiled = _compiled;

        for (var i = 0; i < 3; i++)
        {
            var table = OrderTable();
            var full = rules.Evaluate(("order", table.Rows.Add("N1", 20m, true))).ThrowIfErrors();
            Assert.True(full.AllPassed);
            Assert.Equal("N1: 20.00", full["Large"].Message);
            table.Columns["Total"].AllowDBNull = true;
            Assert.False(rules.Evaluate(("order", table.Rows.Add())).ThrowIfErrors().AnyPassed);
        }

        Assert.Equal(compiled, _compiled);
    }

    [Fact]
    public void A_misspelled_column_of_a_data_row_is_an_error()
    {
        var rules = new RuleSet([new Rule("R", "order.Totl == null")], new RuleEngineOptions().AddDataRowAdapter());
        Assert.Contains("Did you mean `Total`?", rules.Evaluate(("order", OrderTable().Rows.Add("N1", 1m, true)))[0].Exception.Message);
    }

    [Fact]
    public void Data_rows_follow_changes_of_their_table()
    {
        var engine = new RuleEngine(new RuleEngineOptions().AddDataRowAdapter());
        var table = OrderTable();
        var row = table.Rows.Add("N1", 20m, true);
        Assert.Equal("N1", engine.EvaluateExpression<string>("order.Number", ("order", row)));

        table.Columns["Number"].ColumnName = "Code";
        table.Columns.Add("Quantity", typeof(int));
        row["Quantity"] = 3;
        Assert.Equal("N1 3", engine.Format("{order.Code} {order.Quantity}", ("order", row)));
        Assert.Throws<RuleExpressionException>(() => engine.EvaluateExpression<string>("order.Number", ("order", row)));
    }

    [Fact]
    public void Rows_of_several_tables_can_be_used_together()
    {
        var customers = new DataTable();
        customers.Columns.Add("Limit", typeof(decimal));
        var customer = customers.Rows.Add(15m);
        var order = OrderTable().Rows.Add("N1", 20m, false);
        var rules = new RuleSet([new Rule("R", "order.Total > customer.Limit")], new RuleEngineOptions().AddDataRowAdapter());
        Parallel.For(0, 200, _ => Assert.True(rules.Evaluate(("order", order), ("customer", customer)).ThrowIfErrors().AllPassed));
    }

    [Fact]
    public void Data_rows_are_only_adapted_if_asked()
    {
        var row = OrderTable().Rows.Add("N1", 20m, true);
        Assert.True(new RuleSet([new Rule("R", "decimal(order[\"Total\"]) > 10")]).Evaluate(("order", row)).ThrowIfErrors().AllPassed);
    }

    [Fact]
    public void Columns_of_a_data_table_stay_required_unless_asked_otherwise()
    {
        var table = new DataTable();
        table.Columns.Add(new DataColumn("Total", typeof(decimal)) { AllowDBNull = false });
        var row = new Dictionary<string, object> { ["Total"] = null };

        Assert.Throws<ArgumentException>(() => RowSchema.FromTable(table).Input("row", row));
        Assert.Throws<ArgumentException>(() => RowSchema.FromTable(table, false).Input("row", row));
    }

    [Fact]
    public void Required_text_and_enum_values_out_of_range_are_checked()
    {
        var table = new DataTable();
        table.Columns.Add(new DataColumn("Code", typeof(string)) { AllowDBNull = false });
        var row = new Dictionary<string, object> { ["Status"] = 4294967298L };

        Assert.Throws<ArgumentException>(() => RowSchema.FromTable(table).Input("row", new Dictionary<string, object>()));
        Assert.Throws<ArgumentException>(() => new RowSchema(("Status", typeof(OrderStatus))).Input("row", row));
    }

    [Theory]
    [InlineData(null, "Column `Quantity` has no value.")]
    [InlineData("many", "Column `Quantity`: cannot convert `many` to Int32.")]
    public void Rows_that_do_not_fit_the_schema_are_rejected(object value, string message)
    {
        var schema = new RowSchema(("Quantity", typeof(int)));

        var error = Assert.Throws<ArgumentException>(() => schema.Input("row", new Dictionary<string, object> { ["Quantity"] = value }));

        Assert.StartsWith(message, error.Message);
    }
}
