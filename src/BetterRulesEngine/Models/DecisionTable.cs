using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>Which rows of a <see cref="DecisionTable"/>, or rules of a <see cref="Workflow"/> or <see cref="RuleSet"/>, are evaluated.</summary>
    public enum HitPolicy
    {
        /// <summary>
        /// Stop at the first that passes. Also stop at one that cannot be evaluated, as going on could pick one that it
        /// should have preceded.
        /// </summary>
        First,

        /// <summary>Evaluate all, in order.</summary>
        Collect,

        /// <summary>
        /// Stop at the first that passes, going on after one that cannot be evaluated. That one's error is still in the
        /// results. Not available for a <see cref="DecisionTable"/>.
        /// </summary>
        FirstPassed,
    }

    /// <summary>
    /// Rows of conditions and outputs. Each row becomes an ordinary rule, so expressions, caching and error handling
    /// are those of any workflow. Put it in <see cref="Workflow.DecisionTable"/> and call
    /// <see cref="RuleEngine.EvaluateTable(string, RuleInput[])"/>, or call <see cref="Evaluate(RuleInput[])"/> directly.
    /// <para>
    /// A condition cell is matched against its input column: empty or <c>-</c> matches anything; <c>&gt;= 100</c>
    /// compares; <c>[1..10)</c> is a range with inclusive [ ] or exclusive ( ) ends; <c>"DE", "FR"</c> matches any item
    /// of the list; a cell containing <c>_</c> is a condition in which <c>_</c> stands for the column's value, such as
    /// <c>_.StartsWith("N")</c>; anything else must equal the column's value. Text keeps its quotes, as cells are
    /// expressions. An input column <c>true</c> takes conditions on anything.
    /// </para>
    /// </summary>
    public sealed class DecisionTable
    {
        private const string WorkflowName = "DecisionTable";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        private RuleEngine? _engine;

        /// <summary><see cref="HitPolicy.First"/> or <see cref="HitPolicy.Collect"/>.</summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public HitPolicy HitPolicy { get; set; } = HitPolicy.First;

        /// <summary>The expressions whose values the conditions test, such as <c>order.Total</c>.</summary>
        public List<string> Inputs { get; set; } = new List<string>();

        /// <summary>The names of the values a row returns, such as <c>Cost</c>.</summary>
        public List<string> Outputs { get; set; } = new List<string>();

        public List<DecisionRow> Rows { get; set; } = new List<DecisionRow>();

        /// <summary>Reads a table from JSON with the properties of this class.</summary>
        public static DecisionTable FromJson(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            return JsonSerializer.Deserialize<DecisionTable>(json.TrimStart('\uFEFF'), JsonOptions) ??
                throw new ArgumentException("The JSON holds no decision table.", nameof(json));
        }

        /// <summary>
        /// Evaluates the table with default options. It is compiled on the first call, and later changes to the table
        /// are not seen. For options, or tables that change, use <see cref="Workflow.DecisionTable"/>.
        /// </summary>
        /// <exception cref="WorkflowValidationException">The table is invalid.</exception>
        /// <exception cref="AggregateException">An evaluated row could not be compiled or evaluated.</exception>
        public DecisionResult Evaluate(params RuleInput[] inputs) => Evaluate(inputs, CancellationToken.None);

        /// <inheritdoc cref="Evaluate(RuleInput[])"/>
        public DecisionResult Evaluate(RuleInput[] inputs, CancellationToken cancellationToken) =>
            GetEngine().EvaluateTable(WorkflowName, inputs, cancellationToken);

        /// <summary>
        /// Compiles every row and returns what is invalid, by row and column as <see cref="DecisionCellException"/>.
        /// Values are not needed: <c>table.Validate(RuleInput.OfType("order", typeof(Order)))</c>.
        /// </summary>
        /// <remarks>As with <see cref="Evaluate(RuleInput[])"/>, the table is compiled once: validate a changed table as a new one.</remarks>
        /// <exception cref="WorkflowValidationException">The table's structure is invalid.</exception>
        public IReadOnlyList<RuleException> Validate(params RuleInput[] inputs) => GetEngine().Validate(WorkflowName, inputs);

        private RuleEngine GetEngine() => LazyInitializer.EnsureInitialized(ref _engine,
            () => new RuleEngine(new[] { new Workflow { WorkflowName = WorkflowName, DecisionTable = this } }))!;
    }

    public sealed class DecisionRow
    {
        public DecisionRow() { }

        public DecisionRow(string? name, IEnumerable<string> when, IEnumerable<string> then)
        {
            Name = name;
            When = when.ToList();
            Then = then.ToList();
        }

        /// <summary>The row's rule name; <c>Row 1</c>, <c>Row 2</c> and so on if not set.</summary>
        public string? Name { get; set; }

        /// <summary>One condition cell per input column.</summary>
        public List<string> When { get; set; } = new List<string>();

        /// <summary>One expression per output column. An empty cell gives null.</summary>
        public List<string> Then { get; set; } = new List<string>();
    }

    /// <summary>The rows that matched, in table order.</summary>
    public sealed class DecisionResult : IReadOnlyList<DecisionHit>
    {
        private readonly DecisionHit[] _hits;

        internal DecisionResult(WorkflowResult results, DecisionHit[] hits)
        {
            Results = results;
            _hits = hits;
        }

        /// <summary>The results of the rows that were evaluated. With <see cref="HitPolicy.First"/>, rows below the hit are not.</summary>
        public WorkflowResult Results { get; }

        /// <summary>The first matching row, or null if none matched.</summary>
        public DecisionHit? FirstHit => _hits.Length == 0 ? null : _hits[0];

        public int Count => _hits.Length;
        public DecisionHit this[int index] => _hits[index];
        public IEnumerator<DecisionHit> GetEnumerator() => ((IEnumerable<DecisionHit>)_hits).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A matching row and its output values.</summary>
    public sealed class DecisionHit
    {
        private static readonly ConcurrentDictionary<Type, Dictionary<string, PropertyInfo>> Properties =
            new ConcurrentDictionary<Type, Dictionary<string, PropertyInfo>>();

        private readonly IReadOnlyList<string> _outputs;
        private IReadOnlyDictionary<string, object?>? _values;

        internal DecisionHit(RuleResult result, int rowNumber, IReadOnlyList<string> outputs)
        {
            Result = result;
            RowNumber = rowNumber;
            _outputs = outputs;
        }

        /// <summary>The row's name.</summary>
        public string Row => Result.RuleName;

        /// <summary>The row's position in the table, from 1.</summary>
        public int RowNumber { get; }

        /// <summary>The row's rule result.</summary>
        public RuleResult Result { get; }

        /// <summary>The output values by output name, ignoring case.</summary>
        public IReadOnlyDictionary<string, object?> Values => _values ??= ReadValues();

        /// <summary>An output value.</summary>
        /// <exception cref="KeyNotFoundException">The table has no such output.</exception>
        public object? this[string output] => Values.TryGetValue(output, out var value) ? value :
            throw new KeyNotFoundException($"The decision table has no output `{output}`. Outputs: {string.Join(", ", _outputs)}.");

        /// <summary>An output value converted to <typeparamref name="T"/>, so a <c>9.9m</c> cell may be read as a double.</summary>
        /// <exception cref="KeyNotFoundException">The table has no such output.</exception>
        /// <exception cref="InvalidCastException">The value cannot be converted, or is null and the type does not allow it.</exception>
        [return: MaybeNull]
        public T Get<T>(string output)
        {
            var value = this[output];
            if (value is T typed) return typed;
            var target = Nullable.GetUnderlyingType(typeof(T));
            if (value == null)
            {
                if (!typeof(T).IsValueType || target != null) return default!;
                throw new InvalidCastException($"Output `{output}` of row `{Row}` is null, which is not a {typeof(T).Name}.");
            }

            target ??= typeof(T);
            if (value is IConvertible && typeof(IConvertible).IsAssignableFrom(target) && !target.IsEnum)
            {
                try
                {
                    return (T)Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is InvalidCastException)
                {
                    throw new InvalidCastException($"Output `{output}` of row `{Row}` is {value}, which is not a {typeof(T).Name}: {ex.Message}", ex);
                }
            }

            throw new InvalidCastException($"Output `{output}` of row `{Row}` is a {value.GetType().Name}, not a {typeof(T).Name}.");
        }

        /// <summary>The row and its outputs, formatted with the invariant culture.</summary>
        public override string ToString() => FormattableString.Invariant(
            $"{Row}: {string.Join(", ", _outputs.Select(o => FormattableString.Invariant($"{o} = {Values[o]}")))}");

        private IReadOnlyDictionary<string, object?> ReadValues()
        {
            var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var output = Result.Output;
            var properties = output == null ? null : Properties.GetOrAdd(output.GetType(), type =>
                type.GetProperties(BindingFlags.Public | BindingFlags.Instance).ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase));
            foreach (var name in _outputs)
            {
                values[name] = properties != null && properties.TryGetValue(name, out var property) ? property.GetValue(output) : null;
            }

            return values;
        }
    }
}
