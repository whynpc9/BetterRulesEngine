using System.Linq.Expressions;

namespace BetterRulesEngine.Tests;

public class P0TablePerformanceTests
{
    private static DecisionTable Table(HitPolicy policy, string[] inputs, params string[][] rows) =>
        new() { HitPolicy = policy, Inputs = [.. inputs], Rows = [.. rows.Select(r => new DecisionRow(null, r, []))] };

    [Fact]
    public void Analyze_large_decimal_table_with_converted_int_bounds_is_accurate()
    {
        const int rowCount = 1000;
        var rows = Enumerable.Range(0, rowCount)
            .Select(i => new DecisionRow(null, [$"[{i}..{i + 1})", "> 5", "< 5"], [$"{i}m"]))
            .ToList();

        var table = new DecisionTable
        {
            HitPolicy = HitPolicy.First,
            Inputs = ["order.Total", "order.Quantity", "order.Lines.Count"],
            Outputs = ["Cost"],
            Rows = rows,
        };
        var domains = new Dictionary<string, string>
        {
            ["order.Total"] = $"[0..{rowCount})",
            ["order.Quantity"] = "> 5",
            ["order.Lines.Count"] = "< 5",
        };

        var complete = table.Analyze(domains, RuleInput.OfType("order", typeof(Order)));
        Assert.True(complete.IsConclusive);
        Assert.Empty(complete.Findings);

        // Remove middle row to confirm exact gap detection across converted decimal bounds.
        var withGap = new DecisionTable
        {
            HitPolicy = HitPolicy.Unique,
            Inputs = ["order.Total", "order.Quantity", "order.Lines.Count"],
            Outputs = ["Cost"],
            Rows = rows.Where((_, i) => i != 500).ToList(),
        };
        var gapAnalysis = withGap.Analyze(domains, RuleInput.OfType("order", typeof(Order)));
        Assert.True(gapAnalysis.IsConclusive);
        var gap = Assert.Single(gapAnalysis.Findings);
        Assert.Equal(TableFindingKind.Gap, gap.Kind);
        Assert.Equal(500m, gap.Example["order.Total"]);

        // Introduce an overlap between rows 500 and 501.
        var withOverlapRows = rows.Select(r => new DecisionRow(r.Name, r.When, r.Then)).ToList();
        withOverlapRows[500] = new DecisionRow(null, ["[499..501)", "> 5", "< 5"], ["500m"]);
        var withOverlap = new DecisionTable
        {
            HitPolicy = HitPolicy.Unique,
            Inputs = ["order.Total", "order.Quantity", "order.Lines.Count"],
            Outputs = ["Cost"],
            Rows = withOverlapRows,
        };
        var overlapAnalysis = withOverlap.Analyze(domains, RuleInput.OfType("order", typeof(Order)));
        Assert.True(overlapAnalysis.IsConclusive);
        var overlap = Assert.Single(overlapAnalysis.Findings);
        Assert.Equal(TableFindingKind.Overlap, overlap.Kind);
        Assert.Equal([500, 501], overlap.RowNumbers);
        Assert.Equal(499m, overlap.Example["order.Total"]);
    }

    [Fact]
    public void Analyze_handles_decimal_conversions_negation_fields_and_arithmetic()
    {
        var table = Table(
            HitPolicy.Unique,
            ["x"],
            ["< -5"],
            ["[-5..decimal.Zero)"],
            ["decimal.Zero"],
            ["(0..2 * 5]"],
            ["(10m..100m + 50m)"],
            ["[150..decimal.MaxValue]"]);

        var analysis = table.Analyze(RuleInput.OfType("x", typeof(decimal)));
        Assert.True(analysis.IsConclusive);
        Assert.Empty(analysis.Findings);

        var nullableTable = Table(
            HitPolicy.Unique,
            ["x"],
            ["null"],
            ["< -10"],
            ["[-10..10]"],
            ["> 10"]);
        var nullableAnalysis = nullableTable.Analyze(RuleInput.OfType("x", typeof(decimal?)));
        Assert.True(nullableAnalysis.IsConclusive);
        Assert.Empty(nullableAnalysis.Findings);
    }

    [Fact]
    public void Analyze_handles_date_time_and_time_span_constructors_fields_and_methods()
    {
        var dates = Table(
            HitPolicy.Unique,
            ["d"],
            ["DateTime.MinValue"],
            ["(DateTime.MinValue..DateTime(2024, 1, 31)]"],
            ["(DateTime(2024, 1, 31)..DateTime.Parse(\"2024-02-01\"))"],
            ["[DateTime.Parse(\"2024-02-01\")..DateTime.MaxValue]"]);
        var dateAnalysis = dates.Analyze(RuleInput.OfType("d", typeof(DateTime)));
        Assert.True(dateAnalysis.IsConclusive);
        Assert.Empty(dateAnalysis.Findings);

        var offsets = Table(
            HitPolicy.Unique,
            ["d"],
            ["< DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero)"],
            [">= DateTimeOffset.Parse(\"2024-01-01T00:00:00Z\")"]);
        var offsetAnalysis = offsets.Analyze(RuleInput.OfType("d", typeof(DateTimeOffset)));
        Assert.True(offsetAnalysis.IsConclusive);
        Assert.Empty(offsetAnalysis.Findings);

        var spans = Table(
            HitPolicy.Unique,
            ["t"],
            ["< TimeSpan.FromHours(-1)"],
            ["[TimeSpan.FromHours(-1)..TimeSpan.Zero)"],
            ["TimeSpan.Zero"],
            ["(TimeSpan.Zero..TimeSpan(1, 0, 0)]"],
            ["> TimeSpan.FromMinutes(30) + TimeSpan.FromMinutes(30)"]);
        var spanAnalysis = spans.Analyze(RuleInput.OfType("t", typeof(TimeSpan)));
        Assert.True(spanAnalysis.IsConclusive);
        Assert.Empty(spanAnalysis.Findings);

        // Also exercise user-defined unary negation (TimeSpan.op_UnaryNegation) directly via Expression tree.
        var fromHours = typeof(TimeSpan).GetMethod(nameof(TimeSpan.FromHours), [typeof(double)])!;
        var negatedSpan = AnalyzeCustom<TimeSpan>(
            ("r1", col => Expression.LessThan(col, Expression.Negate(Expression.Call(fromHours, Expression.Constant(1.0))))),
            ("r2", col => Expression.GreaterThanOrEqual(col, Expression.Constant(TimeSpan.FromHours(-1)))));
        Assert.True(negatedSpan.IsConclusive);
        Assert.Empty(negatedSpan.Findings);
    }

    [Fact]
    public void Analyze_handles_unary_and_binary_constant_failures_gracefully()
    {
        // Division by zero in constant operand must produce Inconclusive rather than throwing.
        var divZero = Table(HitPolicy.Unique, ["x"], ["> 10 / 0"]);
        var divZeroAnalysis = divZero.Analyze(RuleInput.OfType("x", typeof(int)));
        Assert.False(divZeroAnalysis.IsConclusive);
        Assert.Contains(divZeroAnalysis.Findings, f => f.Kind == TableFindingKind.Inconclusive);

        // Constructor throwing ArgumentOutOfRangeException (invalid calendar date) must produce Inconclusive.
        var badDate = Table(HitPolicy.Unique, ["d"], [">= DateTime(2024, 2, 30)"]);
        var badDateAnalysis = badDate.Analyze(RuleInput.OfType("d", typeof(DateTime)));
        Assert.False(badDateAnalysis.IsConclusive);
        Assert.Contains(badDateAnalysis.Findings, f => f.Kind == TableFindingKind.Inconclusive);

        // Static method throwing FormatException must unwrap TargetInvocationException and produce Inconclusive.
        var badParse = Table(HitPolicy.Unique, ["d"], [">= DateTime.Parse(\"not-a-date\")"]);
        var badParseAnalysis = badParse.Analyze(RuleInput.OfType("d", typeof(DateTime)));
        Assert.False(badParseAnalysis.IsConclusive);
        Assert.Contains(badParseAnalysis.Findings, f => f.Kind == TableFindingKind.Inconclusive);
    }

    [Fact]
    public void Analyze_preserves_checked_vs_unchecked_convert_and_negate_semantics()
    {
        // Checked conversion overflow -> AddValue must fail (Inconclusive).
        var checkedConvert = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.ConvertChecked(Expression.Constant(long.MaxValue), typeof(int)))));
        Assert.False(checkedConvert.IsConclusive);
        Assert.Contains(checkedConvert.Findings, f => f.Kind == TableFindingKind.Inconclusive);

        // Unchecked conversion wraps 0x1_0000_0005L -> 5 without throwing.
        var uncheckedConvert = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.Convert(Expression.Constant(0x1_0000_0005L), typeof(int)))),
            ("r2", col => Expression.GreaterThanOrEqual(col, Expression.Constant(5))));
        Assert.True(uncheckedConvert.IsConclusive);
        Assert.Empty(uncheckedConvert.Findings);

        // Checked negate of int.MinValue overflows -> Inconclusive.
        var checkedNegate = AnalyzeCustom<int>(
            ("r1", col => Expression.Equal(col, Expression.NegateChecked(Expression.Constant(int.MinValue)))));
        Assert.False(checkedNegate.IsConclusive);
        Assert.Contains(checkedNegate.Findings, f => f.Kind == TableFindingKind.Inconclusive);

        // Unchecked negate of int.MinValue yields int.MinValue without throwing.
        var uncheckedNegate = AnalyzeCustom<int>(
            ("r1", col => Expression.Equal(col, Expression.Negate(Expression.Constant(int.MinValue)))),
            ("r2", col => Expression.GreaterThan(col, Expression.Constant(int.MinValue))));
        Assert.True(uncheckedNegate.IsConclusive);
        Assert.Empty(uncheckedNegate.Findings);
    }

    [Fact]
    public void Analyze_preserves_lifted_and_nonlifted_nullable_conversion_semantics()
    {
        // Lifted Convert(Constant(null, int?), decimal?) evaluates to null without throwing.
        var liftedNull = AnalyzeCustom<decimal?>(
            ("r1", col => Expression.Equal(col, Expression.Convert(Expression.Constant(null, typeof(int?)), typeof(decimal?)))),
            ("r2", col => Expression.LessThan(col, Expression.Constant((decimal?)0m, typeof(decimal?)))),
            ("r3", col => Expression.GreaterThanOrEqual(col, Expression.Constant((decimal?)0m, typeof(decimal?)))));
        Assert.True(liftedNull.IsConclusive);
        Assert.Empty(liftedNull.Findings);

        // Non-lifted Convert(Constant(null, int?), decimal) throws InvalidOperationException -> Inconclusive.
        var nonLiftedNull = AnalyzeCustom<decimal>(
            ("r1", col => Expression.Equal(col, Expression.Convert(Expression.Constant(null, typeof(int?)), typeof(decimal)))));
        Assert.False(nonLiftedNull.IsConclusive);
        Assert.Contains(nonLiftedNull.Findings, f => f.Kind == TableFindingKind.Inconclusive);

        // Lifted Convert(Constant((int?)5, int?), decimal?) evaluates to 5m.
        var liftedValue = AnalyzeCustom<decimal?>(
            ("r1", col => Expression.Equal(col, Expression.Constant(null, typeof(decimal?)))),
            ("r2", col => Expression.LessThan(col, Expression.Convert(Expression.Constant((int?)5, typeof(int?)), typeof(decimal?)))),
            ("r3", col => Expression.GreaterThanOrEqual(col, Expression.Constant((decimal?)5m, typeof(decimal?)))));
        Assert.True(liftedValue.IsConclusive);
        Assert.Empty(liftedValue.Findings);
    }

    [Fact]
    public void Analyze_handles_enum_conversions_default_struct_new_unary_not_and_conditional()
    {
        // Enum <-> numeric conversions and bitwise Not.
        var enumConv = AnalyzeCustom<OrderStatus>(
            ("r1", col => Expression.Equal(col, Expression.Convert(Expression.Constant(0L), typeof(OrderStatus)))),
            ("r2", col => Expression.Equal(col, Expression.Convert(Expression.Constant((byte)2), typeof(OrderStatus)))),
            ("r3", col => Expression.Equal(col, Expression.Convert(Expression.Constant(9), typeof(OrderStatus)))));
        Assert.True(enumConv.IsConclusive);
        Assert.Empty(enumConv.Findings);

        // Default value-type NewExpression (Constructor == null) produces DateTime.MinValue.
        var defaultNew = AnalyzeCustom<DateTime>(
            ("r1", col => Expression.Equal(col, Expression.New(typeof(DateTime)))),
            ("r2", col => Expression.GreaterThan(col, Expression.Constant(DateTime.MinValue))));
        Assert.True(defaultNew.IsConclusive);
        Assert.Empty(defaultNew.Findings);

        // Unary Not (bitwise complement ~0 == -1) and UnaryPlus (+(-1) == -1).
        var unaryNot = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.UnaryPlus(Expression.Not(Expression.Constant(0))))),
            ("r2", col => Expression.GreaterThanOrEqual(col, Expression.Constant(-1))));
        Assert.True(unaryNot.IsConclusive);
        Assert.Empty(unaryNot.Findings);

        // ConditionalExpression short-circuits untaken throwing branch (1 / 0).
        var conditional = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.Condition(
                Expression.Constant(true),
                Expression.Constant(5),
                Expression.Divide(Expression.Constant(1), Expression.Constant(0))))),
            ("r2", col => Expression.GreaterThanOrEqual(col, Expression.Constant(5))));
        Assert.True(conditional.IsConclusive);
        Assert.Empty(conditional.Findings);
    }

    [Fact]
    public void Analyze_handles_numeric_widening_and_narrowing_matrix()
    {
        // Unsigned (ulong) -> signed (int) unchecked vs checked.
        var unsignedToSignedCheckedOverflow = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.ConvertChecked(Expression.Constant(ulong.MaxValue), typeof(int)))));
        Assert.False(unsignedToSignedCheckedOverflow.IsConclusive);

        var unsignedToSignedUnchecked = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.Convert(Expression.Constant(ulong.MaxValue), typeof(int)))),
            ("r2", col => Expression.GreaterThanOrEqual(col, Expression.Constant(-1))));
        Assert.True(unsignedToSignedUnchecked.IsConclusive);
        Assert.Empty(unsignedToSignedUnchecked.Findings);

        // Signed negative -> ulong checked overflows.
        var negToUlongChecked = AnalyzeCustom<ulong>(
            ("r1", col => Expression.Equal(col, Expression.ConvertChecked(Expression.Constant(-1), typeof(ulong)))));
        Assert.False(negToUlongChecked.IsConclusive);

        // Double -> int checked overflow (NaN / huge) vs normal truncation.
        var doubleCheckedOverflow = AnalyzeCustom<int>(
            ("r1", col => Expression.Equal(col, Expression.ConvertChecked(Expression.Constant(1e30), typeof(int)))));
        Assert.False(doubleCheckedOverflow.IsConclusive);

        var doubleToInt = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.Convert(Expression.Constant(5.9), typeof(int)))),
            ("r2", col => Expression.GreaterThanOrEqual(col, Expression.Constant(5))));
        Assert.True(doubleToInt.IsConclusive);
        Assert.Empty(doubleToInt.Findings);

        // Enum -> int conversion on RHS.
        var enumToInt = AnalyzeCustom<int>(
            ("r1", col => Expression.LessThan(col, Expression.Convert(Expression.Constant(OrderStatus.Paid), typeof(int)))),
            ("r2", col => Expression.GreaterThanOrEqual(col, Expression.Constant(2))));
        Assert.True(enumToInt.IsConclusive);
        Assert.Empty(enumToInt.Findings);
    }

    private static TableAnalysis AnalyzeCustom<T>(params (string Key, Func<ParameterExpression, Expression> Build)[] cells)
    {
        var map = cells.ToDictionary(c => c.Key, c => c.Build);
        var options = new RuleEngineOptions().AddLanguage(RuleExpressionType.LambdaExpression, new CustomCellLanguage(map));
        var table = Table(HitPolicy.Unique, ["x"], cells.Select(c => new[] { c.Key }).ToArray());
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }], options);
        return engine.AnalyzeTable("T", RuleInput.OfType("x", typeof(T)));
    }

    private sealed class CustomCellLanguage : IExpressionLanguage
    {
        private readonly Dictionary<string, Func<ParameterExpression, Expression>> _builders;

        public CustomCellLanguage(Dictionary<string, Func<ParameterExpression, Expression>> builders) =>
            _builders = builders;

        public Expression Parse(ExpressionSource source)
        {
            var col = source.Parameters.FirstOrDefault(p => p.Name == "column_")
                ?? source.Parameters.Single(p => p.Name == "x");
            if (source.Text == "x") return col;

            // DecisionTableRules.ToCondition produces "(x) == (key)" or "(column_) == (key)".
            var eq = source.Text.IndexOf("==", StringComparison.Ordinal);
            var key = source.Text.Substring(eq + 2).Trim();
            if (key.StartsWith("(") && key.EndsWith(")")) key = key.Substring(1, key.Length - 2).Trim();
            return _builders[key](col);
        }
    }
}
