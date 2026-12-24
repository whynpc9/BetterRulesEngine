using System.Text.Json;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BetterRulesEngine;
using RulesEngine.Models;
using ReWorkflow = RulesEngine.Models.Workflow;

BenchmarkSwitcher.FromAssembly(typeof(Benchmarks).Assembly).Run(args);

public class Item
{
    public string Sku { get; set; }
    public string Id { get; set; }
    public bool IsGift { get; set; }
}

public class Order
{
    public int Quantity { get; set; }
    public decimal Total { get; set; }
    public DateTime Date { get; set; }
    public List<Item> Items { get; set; }
    public List<Item> Shipments { get; set; }
}

public class Quick : ManualConfig
{
    public Quick() => AddJob(Job.Default.WithLaunchCount(1).WithWarmupCount(3).WithIterationCount(6)
        .WithIterationTime(Perfolizer.Horology.TimeInterval.FromMilliseconds(150)));
}

/// <summary>microsoft/RulesEngine 6.0.1 and BetterRulesEngine running the same JSON on the same input.</summary>
[MemoryDiagnoser, CategoriesColumn, HideColumns("Error", "StdDev", "Median", "RatioSD", "Gen0", "Gen1", "Gen2")]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[Config(typeof(Quick))]
public class Benchmarks
{
    private const int RuleCount = 20;

    private readonly Order _order = new()
    {
        Quantity = 40, Total = 1234.5m, Date = new DateTime(2024, 3, 9),
        Items = Enumerable.Range(0, 10).Select(i => new Item { Sku = (i % 2 == 0 ? "C" : "D") + i, Id = "" + i, IsGift = i == 0 }).ToList(),
        Shipments = Enumerable.Range(0, 5).Select(i => new Item { Sku = "M", Id = "" + i }).ToList(),
    };

    private readonly string _simple = Build(i => $"order.Quantity > {i} AND order.Total >= 1000 AND limit < 5", null);
    private readonly string _lambdas = Build(i => $"order.Items.Any(i => !i.IsGift && !order.Shipments.Any(l => l.Id == i.Id) && i.Sku != \"{i}\")", null);
    private readonly string _output = Build(_ => "order.Quantity > 1", new { Name = "OutputExpression", Context = new { Expression = "order.Total * limit" } });

    private RulesEngine.RulesEngine _reSimple, _reLambdas, _reOutput;
    private RuleEngine _simpleEngine, _lambdasEngine, _outputEngine, _tableEngine;

    // Rows of three conditions and two outputs; the 14th row is the first that matches.
    private static BetterRulesEngine.Workflow Table(int rowCount) => new()
    {
        WorkflowName = "T",
        DecisionTable = new DecisionTable
        {
            Inputs = ["order.Total", "order.Quantity", "order.Items.Count"], Outputs = ["Label", "Cost"],
            Rows = Enumerable.Range(0, rowCount).Select(i => new DecisionRow("R" + i, [$"< {i * 100}", $"[{i}..{i + 50})", "> 5"], [$"\"C{i}\"", $"{i}m"])).ToList(),
        },
    };

    // Each rule is a guard and a condition under And.
    private static string Build(Func<int, string> expression, object onSuccess) => JsonSerializer.Serialize(new
    {
        WorkflowName = "W",
        Rules = Enumerable.Range(0, RuleCount).Select(i => new
        {
            RuleName = "R" + i, Operator = "And",
            Rules = new[]
            {
                new { RuleName = "Guard", Expression = "order.Items != null && order.Items.Count > 0" },
                new { RuleName = "Condition", Expression = expression(i) },
            },
            Actions = onSuccess == null ? null : new { OnSuccess = onSuccess },
        }),
    });

    private static RulesEngine.RulesEngine Reference(string json) => new(new[] { JsonSerializer.Deserialize<ReWorkflow>(json) });

    [GlobalSetup]
    public void Setup()
    {
        (_reSimple, _reLambdas, _reOutput) = (Reference(_simple), Reference(_lambdas), Reference(_output));
        (_simpleEngine, _lambdasEngine, _outputEngine) = (RuleEngine.FromJson(_simple), RuleEngine.FromJson(_lambdas), RuleEngine.FromJson(_output));
        _tableEngine = new RuleEngine([Table(RuleCount)]);
        if (Better_Table() != 13) throw new InvalidOperationException("The wrong row matched.");
        foreach (var run in new[] { RulesEngine_Simple(), RulesEngine_Lambdas(), RulesEngine_Output(), Better_Simple(), Better_Lambdas(), Better_Output() })
        {
            if (run != RuleCount) throw new InvalidOperationException("Not every rule passed.");
        }
    }

    private int Run(RulesEngine.RulesEngine engine) => engine.ExecuteAllRulesAsync("W", new RuleParameter("order", _order), new RuleParameter("limit", 2))
        .AsTask().GetAwaiter().GetResult().Count(r => r.IsSuccess && r.ActionResult.Exception == null);

    private int Run(RuleEngine engine) => engine.ExecuteAsync("W", ("order", _order), ("limit", 2))
        .AsTask().GetAwaiter().GetResult().Count(r => r.IsSuccess && r.OutputException == null);

    [Benchmark(Baseline = true), BenchmarkCategory("1 Comparisons")] public int RulesEngine_Simple() => Run(_reSimple);
    [Benchmark, BenchmarkCategory("1 Comparisons")] public int Better_Simple() => Run(_simpleEngine);
    [Benchmark(Baseline = true), BenchmarkCategory("2 Nested lambdas")] public int RulesEngine_Lambdas() => Run(_reLambdas);
    [Benchmark, BenchmarkCategory("2 Nested lambdas")] public int Better_Lambdas() => Run(_lambdasEngine);
    [Benchmark(Baseline = true), BenchmarkCategory("3 Output expressions")] public int RulesEngine_Output() => Run(_reOutput);
    [Benchmark, BenchmarkCategory("3 Output expressions")] public int Better_Output() => Run(_outputEngine);
    [Benchmark(Baseline = true), BenchmarkCategory("4 New engine + first run")] public int RulesEngine_Cold() => Run(Reference(_lambdas));
    [Benchmark, BenchmarkCategory("4 New engine + first run")] public int Better_Cold() => Run(RuleEngine.FromJson(_lambdas));
    [Benchmark, BenchmarkCategory("5 Decision table")] public int Better_Table() => _tableEngine.EvaluateTable("T", ("order", _order))[0].Get<int>("Cost");
}

/// <summary>Larger decision tables, of which only the last row matches, or none.</summary>
[MemoryDiagnoser, HideColumns("Error", "StdDev", "Median", "Gen0", "Gen1", "Gen2")]
[Config(typeof(Quick))]
public class TableBenchmarks
{
    [Params(100, 1000)] public int Rows { get; set; }

    private readonly Order _none = new() { Total = -1, Quantity = 40, Items = [] };
    private Order _last;
    private RuleEngine _engine;

    private RuleEngine Create() => new([new BetterRulesEngine.Workflow
    {
        WorkflowName = "T",
        DecisionTable = new DecisionTable
        {
            Inputs = ["order.Total", "order.Quantity", "order.Items.Count"], Outputs = ["Cost"],
            Rows = Enumerable.Range(0, Rows).Select(i => new DecisionRow(null, [$"[{i}..{i + 1})", "> 5", "< 5"], [$"{i}m"])).ToList(),
        },
    }]);

    [GlobalSetup]
    public void Setup()
    {
        _last = new() { Total = Rows - 0.5m, Quantity = 40, Items = [] };
        _engine = Create();
        if (Last_row() != Rows || No_row() != 0 || Validate_new_engine() != 0 || Analyze() != 0) throw new InvalidOperationException("Wrong result.");
    }

    [Benchmark] public int Last_row() => _engine.EvaluateTable("T", ("order", _last)).FirstHit!.RowNumber;
    [Benchmark] public int No_row() => _engine.EvaluateTable("T", ("order", _none)).Count;
    [Benchmark] public int Validate_new_engine() => Create().Validate("T", ("order", _last)).Count;
    [Benchmark] public int Analyze() => _engine.AnalyzeTable("T", new Dictionary<string, string> { ["order.Total"] = $"[0..{Rows})", ["order.Quantity"] = "> 5", ["order.Items.Count"] = "< 5" }, ("order", _last)).Findings.Count;
}
