namespace BetterRulesEngine.Tests;

public class TableAnalysisTests
{
    private static DecisionTable Table(HitPolicy policy, string[] inputs, params string[][] rows) =>
        new() { HitPolicy = policy, Inputs = [.. inputs], Rows = [.. rows.Select(r => new DecisionRow(null, r, []))] };

    private static string[] Analyze(DecisionTable table, string domain, params RuleInput[] inputs) =>
        table.Analyze(domain == null ? null : new Dictionary<string, string> { [table.Inputs[0]] = domain }, inputs).Findings.Select(f => f.ToString()).ToArray();

    private static string[] AnalyzeColumn<T>(HitPolicy policy, string domain, params string[] cells) =>
        Analyze(Table(policy, ["x"], cells.Select(c => new[] { c }).ToArray()), domain, RuleInput.OfType("x", typeof(T)));

    [Fact]
    public void Finds_a_gap_an_overlap_and_a_row_that_is_never_reached()
    {
        Assert.Equal(["Gap: No row matches when `x` is 100."], AnalyzeColumn<decimal>(HitPolicy.Unique, "[0..200]", "[0..100)", "(100..200]"));
        Assert.Equal(["Overlap: Row 1 and Row 2 both match when `x` is 100."], AnalyzeColumn<decimal>(HitPolicy.Unique, "[0..200]", "[0..100]", "[100..200]"));
        Assert.Equal(["Overlap: Row 1 and Row 2 both match when `x` is 100."], AnalyzeColumn<decimal>(HitPolicy.First, "[0..200]", "[0..100]", "[100..200]"));
        Assert.Empty(AnalyzeColumn<decimal>(HitPolicy.Unique, "[0..200]", "[0..100]", "(100..200]"));
        Assert.Equal(["Unreachable: Row 2 is never reached, as Row 1 already matches everything it does."], AnalyzeColumn<decimal>(HitPolicy.First, null, "", "> 5"));
        Assert.Equal(["Unreachable: Row 3 is never reached, as the rows above it already match everything it does."],
            AnalyzeColumn<int>(HitPolicy.First, "[0..9]", "< 5", ">= 5", "[3..7]"));
        Assert.Empty(AnalyzeColumn<decimal>(HitPolicy.Collect, null, "", "> 5"));
    }

    [Fact]
    public void Findings_have_the_rows_and_an_example()
    {
        var table = Table(HitPolicy.Unique, ["order.Total", "order.Number", "order.Quantity"], ["[0..10]", "\"A\"", ""], ["[5..20]", "\"A\", \"B\"", ""]);
        table.Rows[0].Name = "Small";
        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = table }]);
        var analysis = engine.AnalyzeTable("T", new Dictionary<string, string> { ["order.Total"] = "[0..20]", ["order.Number"] = "\"A\", \"B\"" }, RuleInput.OfType("order", typeof(Order)));
        Assert.True(analysis.IsConclusive);
        Assert.Equal(
        [
            "Overlap: Row 1 `Small` and Row 2 both match when `order.Total` is 5 and `order.Number` is \"A\".",
            "Gap: No row matches when `order.Total` is 0 and `order.Number` is \"B\".",
        ], analysis.Findings.Select(f => f.ToString()));
        var overlap = analysis.Findings[0];
        Assert.Equal([1, 2], overlap.RowNumbers);
        Assert.Equal(new Dictionary<string, object> { ["order.Total"] = 5m, ["order.Number"] = "A" }, overlap.Example);
        var gap = Assert.Single(analysis.Findings.Skip(1));
        Assert.Equal((TableFindingKind.Gap, 0), (gap.Kind, gap.RowNumbers.Count));
        Assert.Equal(new Dictionary<string, object> { ["order.Total"] = 0m, ["order.Number"] = "B" }, gap.Example);
    }

    [Fact]
    public void An_exception_above_a_general_row_is_no_overlap_unless_rows_must_be_unique()
    {
        string[] cells = ["[10..20]", "> 5", ""];
        Assert.Empty(AnalyzeColumn<int>(HitPolicy.First, null, cells));
        Assert.Equal(3, AnalyzeColumn<int>(HitPolicy.Unique, null, cells).Length);
        Assert.Empty(AnalyzeColumn<int>(HitPolicy.Collect, null, cells));
    }

    [Fact]
    public void A_gap_is_reported_once_with_the_inputs_that_matter()
    {
        var rows = Enumerable.Range(0, 200).Select(i => new[] { $"{i}", "> 5" }).ToArray();
        RuleInput[] inputs = [RuleInput.OfType("x", typeof(int)), RuleInput.OfType("n", typeof(int))];
        Assert.Equal(["Gap: No row matches when `n` is 4."], Analyze(Table(HitPolicy.First, ["x", "n"], rows), "[0..199]", inputs));
        Assert.Equal(["Gap: No row matches when `x` is -1.", "Gap: No row matches when `n` is 4."], Analyze(Table(HitPolicy.First, ["x", "n"], rows), "[-1..199]", inputs));
        Assert.Equal(["Gap: No row matches when `x` is 7 and `n` is 4."],
            Analyze(Table(HitPolicy.First, ["x", "n"], ["!= 7", ""], ["7", "> 5"]), null, inputs));
    }

    [Fact]
    public void Types_have_the_values_they_can_have()
    {
        // Nothing lies between two neighbouring whole numbers, but it does between other numbers and points in time.
        Assert.Empty(AnalyzeColumn<int>(HitPolicy.Unique, "[0..9]", "[0..4]", "[5..9]"));
        Assert.Equal(["Gap: No row matches when `x` is 4.5."], AnalyzeColumn<decimal>(HitPolicy.Unique, "[0..9]", "[0..4]", "[5..9]"));
        Assert.Equal(["Gap: No row matches when `x` is 4.5."], AnalyzeColumn<double>(HitPolicy.Unique, "[0..9]", "[0..4]", "[5..9]"));
        Assert.Equal(["Gap: No row matches when `x` is 4.5."], AnalyzeColumn<float>(HitPolicy.Unique, "[0..9]", "[0..4]", "[5..9]"));
        Assert.Equal(["Gap: No row matches when `x` is 2024-01-31 12:00:00."], AnalyzeColumn<DateTime>(HitPolicy.Unique, null, "<= DateTime(2024, 1, 31)", ">= DateTime(2024, 2, 1)"));
        Assert.Empty(AnalyzeColumn<TimeSpan>(HitPolicy.Unique, null, "< TimeSpan.FromHours(1)", ">= TimeSpan.FromHours(1)"));
        Assert.Empty(AnalyzeColumn<DateTimeOffset>(HitPolicy.Unique, null, "< DateTimeOffset.Parse(\"2024-01-01T00:00:00+02:00\")", ">= DateTimeOffset.Parse(\"2023-12-31T22:00:00Z\")"));
        Assert.Empty(AnalyzeColumn<byte>(HitPolicy.Unique, null, "< 255", "255"));
        Assert.Empty(AnalyzeColumn<long>(HitPolicy.Unique, null, "< 9223372036854775807", "9223372036854775807"));
        Assert.Empty(AnalyzeColumn<int>(HitPolicy.Unique, null, "< 1.5", ">= 2"));
        Assert.Empty(AnalyzeColumn<bool>(HitPolicy.Unique, null, "true", "false"));
        Assert.Equal(["Gap: No row matches when `x` is null."], AnalyzeColumn<bool?>(HitPolicy.Unique, null, "true", "false"));
        Assert.Equal(["Gap: No row matches when `x` is null."], AnalyzeColumn<int?>(HitPolicy.Unique, null, "< 5", ">= 5"));
        Assert.Empty(AnalyzeColumn<int?>(HitPolicy.Unique, "_ != null", "< 5", ">= 5"));
        Assert.Equal(["Gap: No row matches when `x` is Closed."], AnalyzeColumn<OrderStatus>(HitPolicy.Unique, null, "\"Draft\"", "OrderStatus.Paid"));
        Assert.Empty(AnalyzeColumn<OrderStatus>(HitPolicy.Unique, null, "\"Draft\"", "> OrderStatus.Draft"));
        Assert.Equal(["Gap: No row matches when `x` is \"other\"."], AnalyzeColumn<string>(HitPolicy.Unique, null, "\"DE\"", "\"FR\""));
        Assert.Equal(["Gap: No row matches when `x` is \"other_\"."], AnalyzeColumn<string>(HitPolicy.Unique, null, "\"other\"", "null"));
        Assert.Empty(AnalyzeColumn<string>(HitPolicy.Unique, "\"DE\", \"FR\"", "\"DE\"", "\"FR\""));
        Assert.Empty(AnalyzeColumn<string>(HitPolicy.Unique, null, "\"DE\"", "!= \"DE\""));
    }

    [Fact]
    public void Numbers_near_the_limits_of_their_type_are_not_overlooked()
    {
        foreach (var cell in new[] { "> 1e308", "< -1e308", "> 1e-300", "> 1.7976931348623157e308" }) Assert.DoesNotContain(AnalyzeColumn<double>(HitPolicy.Unique, null, cell), f => !f.StartsWith("Gap"));
        foreach (var cell in new[] { "> 3e38", "< -3e38", "(1e30..1e300)", "> 1e300" }) Assert.DoesNotContain(AnalyzeColumn<float>(HitPolicy.Unique, null, cell), f => !f.StartsWith("Gap"));
        Assert.Empty(AnalyzeColumn<double>(HitPolicy.Unique, null, "<= 1e308", "> 1e308"));
        Assert.Single(AnalyzeColumn<double>(HitPolicy.Unique, null, "<= 1e308"), f => f.StartsWith("Gap"));
        Assert.Empty(AnalyzeColumn<decimal>(HitPolicy.Unique, null, "< decimal.MaxValue", "decimal.MaxValue"));
        Assert.Single(AnalyzeColumn<ulong>(HitPolicy.Unique, null, "> 18446744073709551614"));
    }

    [Fact]
    public void Enum_values_without_a_name_can_be_reached_but_need_no_row()
    {
        string[] named = ["\"Draft\"", "\"Paid\"", "\"Closed\""];
        Assert.Empty(AnalyzeColumn<OrderStatus>(HitPolicy.First, null, named));
        Assert.Empty(AnalyzeColumn<OrderStatus>(HitPolicy.First, null, [.. named, ""]));
        Assert.Empty(AnalyzeColumn<OrderStatus>(HitPolicy.Unique, null, [.. named, "_ != OrderStatus.Draft && _ != OrderStatus.Paid && _ != OrderStatus.Closed"]));
        Assert.Equal(["Unreachable: Row 4 is never reached, as the rows above it already match everything it does."],
            AnalyzeColumn<OrderStatus>(HitPolicy.First, string.Join(", ", named), [.. named, ""]));

        Assert.Empty(AnalyzeColumn<Sparse>(HitPolicy.Unique, null, "Sparse.A", "Sparse.B", "_ > Sparse.A && _ < Sparse.B"));
        Assert.Equal(["Overlap: Row 3 and Row 4 both match when `x` is 1."],
            AnalyzeColumn<Sparse>(HitPolicy.Unique, null, "Sparse.A", "Sparse.B", "_ > Sparse.A && _ < Sparse.B", "_ != Sparse.A && _ != Sparse.B && _ < Sparse.B"));
        // The same rows match null and values without a name, but only null needs one.
        Assert.Equal(["Gap: No row matches when `x` is null."], AnalyzeColumn<OrderStatus?>(HitPolicy.First, null, named));
        Assert.Empty(AnalyzeColumn<OrderStatus?>(HitPolicy.First, null, [.. named, "null"]));
        // A combination of flags is as good as one of them.
        Assert.Equal(["Gap: No row matches when `x` is Gift, Fragile."], AnalyzeColumn<Marks>(HitPolicy.Unique, ">= Marks.None, <= Marks.Heavy", "<= Marks.Fragile", ">= Marks.Heavy"));
    }

    public enum Sparse { A = 0, B = 2 }

    [Flags]
    public enum Marks { None = 0, Gift = 1, Fragile = 2, Heavy = 4 }

    [Fact]
    public void A_cell_the_engine_rejects_or_reads_differently_is_not_analyzed()
    {
        // With this as the only input, the parser takes DateTime(...) for a method of its type.
        var table = Table(HitPolicy.Unique, ["x"], [">= DateTime(2024, 1, 1)"], [">= DateTime(2024, 1, 1)"]);
        var only = RuleInput.OfType("x", typeof(DateTimeOffset));
        Assert.NotEmpty(table.Validate(only));
        Assert.Equal(TableFindingKind.Inconclusive, Assert.Single(table.Analyze(only).Findings).Kind);
    }

    [Fact]
    public void Conditions_on_the_column_may_be_written_in_any_way()
    {
        Assert.Empty(AnalyzeColumn<int>(HitPolicy.Unique, null, "_ > 5 && !(_ >= 2 * 5)", "5 >= _", "[10..20), 20", "_ > 20 ? true : false"));
        Assert.Equal(["Unreachable: Row 1 never matches, as its conditions contradict each other or do not allow any value the input can have."],
            AnalyzeColumn<int>(HitPolicy.Collect, null, "[9..1]", ""));
    }

    [Theory]
    [InlineData("_.StartsWith(\"N\")")]
    [InlineData("< \"b\"")]
    [InlineData("other")]
    [InlineData("nope")]
    public void What_cannot_be_analyzed_is_said_and_never_guessed(string cell)
    {
        foreach (var policy in new[] { HitPolicy.First, HitPolicy.Unique })
        {
            var analysis = Table(policy, ["text"], ["\"A\""], [cell], ["\"A\""]).Analyze(RuleInput.OfType("text", typeof(string)), RuleInput.OfType("other", typeof(string)));
            Assert.False(analysis.IsConclusive);
            var inconclusive = Assert.Single(analysis.Findings, f => f.Kind == TableFindingKind.Inconclusive);
            Assert.Equal($"Input `text`: cell `{cell}` of Row 2 is not a valid comparison with fixed values, so not everything about it can be found.", inconclusive.Message);
            Assert.Equal(("text", 2), (inconclusive.Column, inconclusive.RowNumbers.Single()));
            // What is known without the cell is still found, and there is no gap, as the cell might match the rest.
            var kind = policy == HitPolicy.First ? TableFindingKind.Unreachable : TableFindingKind.Overlap;
            Assert.Equal([kind, TableFindingKind.Inconclusive], analysis.Findings.Select(f => f.Kind));
        }
    }

    [Fact]
    public void Columns_that_cannot_be_analyzed()
    {
        Assert.StartsWith("Inconclusive: Input `order.Nope` cannot be analyzed: Exception while parsing", Analyze(Table(HitPolicy.First, ["order.Nope"], ["1"]), null, RuleInput.OfType("order", typeof(Order))).Single());
        Assert.StartsWith("Inconclusive: Input `order.Lines` cannot be analyzed: values of type", Analyze(Table(HitPolicy.First, ["order.Lines"], ["null"]), null, RuleInput.OfType("order", typeof(Order))).Single());
        Assert.StartsWith("Inconclusive: Input `x`: cell `> 1.5`", AnalyzeColumn<long>(HitPolicy.First, null, "> 1.5").Single());
        Assert.Contains("rows 1, 2 can", Analyze(Table(HitPolicy.First, ["true"], ["x > 1"], ["x > 2"], [""]), null, RuleInput.OfType("x", typeof(int))).Single());
        Assert.Empty(Analyze(Table(HitPolicy.First, ["order.Lines"], [""]), null, RuleInput.OfType("order", typeof(Order))));
    }

    [Fact]
    public void Inputs_used_twice_have_one_value_and_a_table_may_have_none()
    {
        Assert.Equal(["Gap: No row matches when `x` is 5."], Analyze(Table(HitPolicy.Unique, ["x", "x"], ["> 5", "-"], ["", "< 5"]), null, RuleInput.OfType("x", typeof(int))));
        foreach (var other in new[] { "X", "(x)", " x " })
        {
            var table = Table(HitPolicy.Unique, ["x", other], ["> 5", "-"], ["", "< 5"]);
            Assert.Equal(["Gap: No row matches when `x` is 5."], Analyze(table, null, RuleInput.OfType("x", typeof(int))));
            Assert.Empty(table.Analyze(new Dictionary<string, string> { [other] = "!= 5" }, RuleInput.OfType("x", typeof(int))).Findings);
        }

        var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = Table(HitPolicy.Unique, ["x", "X"], ["> 5", "-"], ["", "< 5"]) }], new RuleEngineOptions { CaseSensitive = true });
        Assert.Contains(engine.AnalyzeTable("T", RuleInput.OfType("x", typeof(int)), RuleInput.OfType("X", typeof(int))).Findings, f => f.Kind == TableFindingKind.Overlap);
        Assert.Empty(Analyze(Table(HitPolicy.First, [], [[]]), null));
        Assert.Equal(["Overlap: Row 1 and Row 2 both match whatever the inputs are."], Analyze(Table(HitPolicy.Unique, [], [], []), null));
        Assert.Equal(["Unreachable: Row 2 is never reached, as Row 1 already matches everything it does."], Analyze(Table(HitPolicy.First, [], [], []), null));
    }

    [Fact]
    public void Global_params_can_be_inputs()
    {
        var engine = new RuleEngine([new Workflow
        {
            WorkflowName = "T", GlobalParams = [new("count", "order.Lines.Count()")],
            DecisionTable = Table(HitPolicy.First, ["count"], ["< 3"], ["> 3"]),
        }]);
        Assert.Equal("No row matches when `count` is 3.", engine.AnalyzeTable("T", RuleInput.OfType("order", typeof(Order))).Findings.Single().Message);
    }

    [Theory]
    [InlineData("y", "> 1", "The decision table has no input `y`. Inputs: x.")]
    [InlineData("x", "> z", "The domain of `x` cannot be used: `> z` is not a valid comparison with fixed values.")]
    [InlineData("x", "[5..1]", "The domain of `x` cannot be used: it allows no value.")]
    [InlineData("x", "1,,2", "The domain of `x` cannot be used: An item of the list is empty.")]
    public void Invalid_domains_are_rejected(string input, string domain, string message)
    {
        var error = Assert.Throws<ArgumentException>(() => Table(HitPolicy.First, ["x"], ["1"]).Analyze(new Dictionary<string, string> { [input] = domain }, RuleInput.OfType("x", typeof(int))));
        Assert.StartsWith(message, error.Message);
        Assert.Throws<ArgumentException>(() => new RuleEngine([new Workflow { WorkflowName = "W", Rules = [new("R", "true")] }]).AnalyzeTable("W"));
    }

    [Fact]
    public void Large_tables_are_analyzed_in_reasonable_time_and_long_lists_are_cut()
    {
        var rows = Enumerable.Range(0, 1000).Select(i => new[] { $"[{i}..{i + 1})", i % 2 == 0 ? "\"A\", \"B\"" : "", "> 5" }).ToArray();
        RuleInput[] inputs = [RuleInput.OfType("x", typeof(decimal)), RuleInput.OfType("s", typeof(string)), RuleInput.OfType("n", typeof(int))];
        var domains = new Dictionary<string, string> { ["x"] = "[0..1000)", ["s"] = "\"A\", \"B\"", ["n"] = "> 5" };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(Table(HitPolicy.Unique, ["x", "s", "n"], rows).Analyze(domains, inputs).Findings);
        Assert.Empty(Table(HitPolicy.First, ["x", "s", "n"], rows).Analyze(domains, inputs).Findings);

        var same = Table(HitPolicy.Unique, ["x", "s", "n"], Enumerable.Repeat(new[] { "", "", "" }, 500).ToArray()).Analyze(inputs);
        Assert.Equal((101, "Only the first 100 overlaps are listed."), (same.Findings.Count, same.Findings.Last().Message));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), clock.Elapsed.ToString());
    }

    [Fact]
    public void Finds_what_evaluating_every_value_of_an_enum_finds()
    {
        var random = new Random(7);
        string[] nullable = ["", "Sparse.A", "Sparse.B", "null", "!= null", "!= Sparse.A", "Sparse.A, null", "_ != Sparse.A && _ != Sparse.B"];
        string[] ordered = ["", "Sparse.A", "Sparse.B", "!= Sparse.A", "< Sparse.B", ">= Sparse.A", "_ > Sparse.A && _ < Sparse.B"];
        Sparse[] all = [(Sparse)(-1), Sparse.A, (Sparse)1, Sparse.B, (Sparse)3];
        var values = (from x in all.Cast<Sparse?>().Append(null) from y in all select new[] { RuleInput.Of("x", x), RuleInput.Of("y", y) }).ToList();

        for (var run = 0; run < 150; run++)
        {
            var rows = Enumerable.Range(0, random.Next(1, 7)).Select(_ => new[] { nullable[random.Next(nullable.Length)], ordered[random.Next(ordered.Length)] }).ToArray();
            var context = string.Join(" / ", rows.Select(r => string.Join(" | ", r)));
            var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = Table(HitPolicy.Collect, ["x", "y"], rows) }]);
            var matches = values.Select(v => engine.Evaluate("T", v).ThrowIfErrors().Select(r => r.IsSuccess).ToArray()).ToList();
            var analysis = Table(HitPolicy.First, ["x", "y"], rows).Analyze(values[0]);
            Assert.True(analysis.IsConclusive, context);

            // Values without a name need no row, but can reach one.
            var isMissed = values.Where((v, i) => v.All(o => o.Value == null || Enum.IsDefined(typeof(Sparse), o.Value)) && !matches[i].Contains(true)).Any();
            Assert.True(isMissed == analysis.Findings.Any(f => f.Kind == TableFindingKind.Gap), context);
            var unreachable = Enumerable.Range(0, rows.Length).Where(r => !matches.Any(m => m[r] && !m.Take(r).Contains(true))).Select(r => r + 1);
            Assert.True(unreachable.SequenceEqual(analysis.Findings.Where(f => f.Kind == TableFindingKind.Unreachable).Select(f => f.RowNumbers[0])), context);
        }
    }

    /// <summary>Random tables over few values, for all of which the engine evaluates the table.</summary>
    [Theory]
    [InlineData(HitPolicy.First)]
    [InlineData(HitPolicy.Unique)]
    [InlineData(HitPolicy.Collect)]
    public void Finds_what_evaluating_every_value_finds(HitPolicy policy)
    {
        var random = new Random(7);
        string[] numbers = ["", "", "< 2", ">= 2", "[1..3)", "(0..4]", "0, 3", "!= 1", "null", "[3..1]", "_ > 0 && _ < 3"];
        string[] texts = ["", "", "\"a\"", "\"b\", null", "!= \"a\"", "null"];
        string[] flags = ["", "true", "false"];
        var values = (from x in new int?[] { null, 0, 1, 2, 3, 4 } from s in new[] { null, "a", "b", "c" } from f in new[] { true, false }
            select new RuleInput[] { RuleInput.Of("x", x), RuleInput.Of("s", s), RuleInput.Of("f", f) }).ToList();
        var domains = new Dictionary<string, string> { ["x"] = "[0..4], null", ["s"] = "\"a\", \"b\", \"c\", null" };

        for (var run = 0; run < 150; run++)
        {
            var rows = Enumerable.Range(0, random.Next(1, 7)).Select(_ => new[] { Pick(numbers), Pick(texts), Pick(flags) }).ToArray();
            var context = string.Join(" / ", rows.Select(r => string.Join(" | ", r)));
            // Collect evaluates every row, whatever the policy that is analyzed.
            var engine = new RuleEngine([new Workflow { WorkflowName = "T", DecisionTable = Table(HitPolicy.Collect, ["x", "s", "f"], rows) }]);
            var matches = values.Select(v => engine.Evaluate("T", v).ThrowIfErrors().Select(r => r.IsSuccess).ToArray()).ToList();
            var analysis = Table(policy, ["x", "s", "f"], rows).Analyze(domains, values[0]);
            Assert.True(analysis.IsConclusive, context);

            var gaps = analysis.Findings.Where(f => f.Kind == TableFindingKind.Gap).ToList();
            var missed = values.Where((_, i) => !matches[i].Contains(true)).ToList();
            Assert.True(missed.Count > 0 == gaps.Count > 0, context);
            // Whatever is not part of the example does not matter.
            Assert.All(gaps, g => Assert.All(values.Where(v => IsExample(g, v)), v => Assert.Contains(v, missed)));

            bool Reaches(int r) => matches.Any(m => m[r] && (policy != HitPolicy.First || !m.Take(r).Contains(true)));
            var unreachable = Enumerable.Range(0, rows.Length).Where(r => !Reaches(r)).ToList();
            Assert.True(unreachable.Select(r => r + 1).SequenceEqual(Rows(TableFindingKind.Unreachable).Select(r => r[0])), context);

            var overlaps = from b in Enumerable.Range(0, rows.Length) from a in Enumerable.Range(0, b)
                where policy != HitPolicy.Collect && !unreachable.Contains(a) && !unreachable.Contains(b) && matches.Any(m => m[a] && m[b])
                where policy != HitPolicy.First || matches.Any(m => m[a] && !m[b])
                select new[] { a + 1, b + 1 };
            Assert.True(overlaps.Select(o => (o[0], o[1])).SequenceEqual(Rows(TableFindingKind.Overlap).Select(o => (o[0], o[1]))), context);
            Assert.All(analysis.Findings.Where(f => f.Kind == TableFindingKind.Overlap), o =>
                Assert.All(values.Where(v => IsExample(o, v)), v => Assert.All(o.RowNumbers, r => Assert.True(matches[values.IndexOf(v)][r - 1], context))));

            IEnumerable<IReadOnlyList<int>> Rows(TableFindingKind kind) => analysis.Findings.Where(f => f.Kind == kind).Select(f => f.RowNumbers);
        }

        string Pick(string[] cells) => cells[random.Next(cells.Length)];

        static bool IsExample(TableFinding finding, RuleInput[] inputs) => inputs.All(i => !finding.Example.TryGetValue(i.Name, out var value) || Equals(value, i.Value));
    }
}
