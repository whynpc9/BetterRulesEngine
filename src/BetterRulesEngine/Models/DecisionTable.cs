using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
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

        /// <summary>
        /// Evaluate all, of which only one may match: <see cref="RuleEngine.EvaluateTable(string, RuleInput[])"/> throws a
        /// <see cref="DecisionConflictException"/> if more do. Only available for a <see cref="DecisionTable"/>.
        /// </summary>
        Unique,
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

        /// <summary><see cref="HitPolicy.First"/>, <see cref="HitPolicy.Collect"/> or <see cref="HitPolicy.Unique"/>.</summary>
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
        /// <exception cref="DecisionConflictException">With <see cref="HitPolicy.Unique"/>, several rows match.</exception>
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

        /// <inheritdoc cref="RuleEngine.AnalyzeTable(string, RuleInput[])"/>
        public TableAnalysis Analyze(params RuleInput[] inputs) => Analyze(null, inputs);

        /// <inheritdoc cref="RuleEngine.AnalyzeTable(string, IReadOnlyDictionary{string, string}, RuleInput[])"/>
        public TableAnalysis Analyze(IReadOnlyDictionary<string, string>? domains, params RuleInput[] inputs) =>
            GetEngine().AnalyzeTable(WorkflowName, domains, inputs);

        /// <inheritdoc cref="RuleEngine.ExplainTable"/>
        public TableExplanation Explain(params RuleInput[] inputs) => GetEngine().ExplainTable(WorkflowName, inputs);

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
        private readonly WorkflowPlan? _plan;
        private readonly object?[]? _frame;
        private readonly int _evaluatedCount;
        private WorkflowResult? _results;

        internal DecisionResult(WorkflowResult results, DecisionHit[] hits)
        {
            _results = results;
            _hits = hits;
        }

        internal DecisionResult(WorkflowPlan plan, object?[] frame, int evaluatedCount, DecisionHit[] hits)
        {
            _plan = plan;
            _frame = frame;
            _evaluatedCount = evaluatedCount;
            _hits = hits;
        }

        /// <summary>The results of the rows that were evaluated. With <see cref="HitPolicy.First"/>, rows below the hit are not.</summary>
        public WorkflowResult Results => Volatile.Read(ref _results) ?? MaterializeResults();

        /// <summary>The first matching row, or null if none matched.</summary>
        public DecisionHit? FirstHit => _hits.Length == 0 ? null : _hits[0];

        public int Count => _hits.Length;
        public DecisionHit this[int index] => _hits[index];
        public IEnumerator<DecisionHit> GetEnumerator() => ((IEnumerable<DecisionHit>)_hits).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private WorkflowResult MaterializeResults()
        {
            var plan = _plan!;
            var rules = plan.Rules;
            var frame = _frame!;
            var count = _evaluatedCount;
            var results = count == 0 ? Array.Empty<RuleResult>() : new RuleResult[count];
            for (var i = 0; i < _hits.Length; i++)
            {
                var hit = _hits[i];
                var idx = hit.RowNumber - 1;
                if ((uint)idx < (uint)count) results[idx] = hit.Result;
            }

            for (var i = 0; i < count; i++)
            {
                if (results[i] == null) results[i] = new RuleResult(rules[i], RuleStatus.Failed, frame, null, null);
            }

            var created = new WorkflowResult(plan.WorkflowName, results);
            return Interlocked.CompareExchange(ref _results, created, null) ?? created;
        }
    }

    /// <summary>A matching row and its output values.</summary>
    public sealed class DecisionHit
    {
        private static readonly ConcurrentDictionary<Type, Dictionary<string, Func<object, object?>>> Getters =
            new ConcurrentDictionary<Type, Dictionary<string, Func<object, object?>>>();

        private readonly TableNode _table;
        private readonly RuleProgram? _program;
        private readonly object?[]? _frame;
        private readonly object?[]? _outputValues;
        private readonly DecisionOutputShape? _outputShape;
        private readonly bool _hasDirectOutputs;
        private RuleResult? _result;
        private IReadOnlyDictionary<string, object?>? _values;

        internal DecisionHit(RuleResult result, int rowNumber, TableNode table)
        {
            _result = result;
            RowNumber = rowNumber;
            _table = table;
        }

        internal DecisionHit(RuleProgram program, object?[] frame, object?[]? outputValues, DecisionOutputShape? outputShape, int rowNumber, TableNode table)
        {
            _program = program;
            _frame = frame;
            _outputValues = outputValues;
            _outputShape = outputShape;
            _hasDirectOutputs = true;
            RowNumber = rowNumber;
            _table = table;
        }

        /// <summary>The row's name.</summary>
        public string Row => _program != null ? _program.Node.Rule.RuleName : _result!.RuleName;

        /// <summary>The row's position in the table, from 1.</summary>
        public int RowNumber { get; }

        /// <summary>The row's rule result.</summary>
        public RuleResult Result => Volatile.Read(ref _result) ?? MaterializeResult();

        /// <summary>The output values by output name, ignoring case.</summary>
        public IReadOnlyDictionary<string, object?> Values => _values ??= ReadValues();

        /// <summary>An output value.</summary>
        /// <exception cref="KeyNotFoundException">The table has no such output.</exception>
        public object? this[string output]
        {
            get
            {
                if (output == null) throw new ArgumentNullException(nameof(output));
                if (_hasDirectOutputs)
                {
                    var directIndex = _table.FindOutput(output);
                    if (directIndex < 0) throw MissingOutput(output);
                    return _outputValues != null ? _outputValues[directIndex] : null;
                }

                if (_values != null)
                {
                    if (_values.TryGetValue(output, out var cached)) return cached;
                    throw MissingOutput(output);
                }

                var index = _table.FindOutput(output);
                if (index < 0) throw MissingOutput(output);
                var raw = Result.Output;
                if (raw == null) return null;
                var getter = GetAccessor(raw.GetType()).Getters[index];
                return getter != null ? getter(raw) : null;
            }
        }

        /// <summary>An output value converted to <typeparamref name="T"/>, so a <c>9.9m</c> cell may be read as a double.</summary>
        /// <exception cref="KeyNotFoundException">The table has no such output.</exception>
        /// <exception cref="InvalidCastException">The value cannot be converted, or is null and the type does not allow it.</exception>
        [return: MaybeNull]
        public T Get<T>(string output)
        {
            var value = this[output];
            if (value is T typed) return typed;
            if (value == null)
            {
                if (TargetType<T>.AllowsNull) return default!;
                throw new InvalidCastException($"Output `{output}` of row `{Row}` is null, which is not a {typeof(T).Name}.");
            }

            if (TargetType<T>.IsConvertible && value is IConvertible)
            {
                try
                {
                    switch (TargetType<T>.TypeCode)
                    {
                        case TypeCode.Int32:
                            if (value is decimal dm) return (T)(object)Convert.ToInt32(dm);
                            if (value is long l) return (T)(object)checked((int)l);
                            if (value is double d) return (T)(object)Convert.ToInt32(d);
                            break;
                        case TypeCode.Double:
                            if (value is decimal dm2) return (T)(object)Convert.ToDouble(dm2);
                            if (value is int i1) return (T)(object)(double)i1;
                            if (value is long l1) return (T)(object)(double)l1;
                            if (value is float f1) return (T)(object)(double)f1;
                            break;
                        case TypeCode.Decimal:
                            if (value is int i2) return (T)(object)(decimal)i2;
                            if (value is long l2) return (T)(object)(decimal)l2;
                            if (value is double d2) return (T)(object)Convert.ToDecimal(d2);
                            break;
                        case TypeCode.Int64:
                            if (value is int i3) return (T)(object)(long)i3;
                            if (value is decimal dm3) return (T)(object)Convert.ToInt64(dm3);
                            break;
                        case TypeCode.Single:
                            if (value is decimal dm4) return (T)(object)Convert.ToSingle(dm4);
                            if (value is double d4) return (T)(object)Convert.ToSingle(d4);
                            if (value is int i4) return (T)(object)(float)i4;
                            break;
                    }

                    return (T)Convert.ChangeType(value, TargetType<T>.Underlying, CultureInfo.InvariantCulture);
                }
                catch (Exception ex) when (ex is FormatException || ex is OverflowException || ex is InvalidCastException)
                {
                    throw new InvalidCastException($"Output `{output}` of row `{Row}` is {value}, which is not a {typeof(T).Name}: {ex.Message}", ex);
                }
            }

            throw new InvalidCastException($"Output `{output}` of row `{Row}` is a {value.GetType().Name}, not a {typeof(T).Name}.");
        }

        /// <summary>The row and its outputs, formatted with the invariant culture.</summary>
        public override string ToString()
        {
            var outputs = _table.Outputs;
            var sb = new StringBuilder();
            sb.Append(Row).Append(": ");
            if (_hasDirectOutputs)
            {
                var values = _outputValues;
                for (var i = 0; i < outputs.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(outputs[i]).Append(" = ");
                    AppendInvariant(sb, values != null ? values[i] : null);
                }
            }
            else if (_values != null)
            {
                for (var i = 0; i < outputs.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(outputs[i]).Append(" = ");
                    AppendInvariant(sb, _values[outputs[i]]);
                }
            }
            else
            {
                var output = Result.Output;
                var getters = output == null ? null : GetAccessor(output.GetType()).Getters;
                for (var i = 0; i < outputs.Length; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(outputs[i]).Append(" = ");
                    var getter = getters?[i];
                    AppendInvariant(sb, getter != null ? getter(output!) : null);
                }
            }

            return sb.ToString();
        }

        private static void AppendInvariant(StringBuilder sb, object? value)
        {
            if (value == null) return;
            if (value is string s) sb.Append(s);
            else if (value is IFormattable f) sb.Append(f.ToString(null, CultureInfo.InvariantCulture));
            else sb.Append(value.ToString());
        }

        private RuleResult MaterializeResult()
        {
            var program = _program!;
            var created = new RuleResult(program, RuleStatus.Passed, _frame!, null, null);
            if (_outputShape != null && _outputValues != null)
            {
                created.Output = _outputShape.Create(_outputValues);
            }

            return Interlocked.CompareExchange(ref _result, created, null) ?? created;
        }

        private KeyNotFoundException MissingOutput(string output) =>
            new KeyNotFoundException($"The decision table has no output `{output}`. Outputs: {string.Join(", ", _table.Outputs)}.");

        private IReadOnlyDictionary<string, object?> ReadValues()
        {
            var outputs = _table.Outputs;
            var values = new Dictionary<string, object?>(outputs.Length, StringComparer.OrdinalIgnoreCase);
            if (_hasDirectOutputs)
            {
                var direct = _outputValues;
                for (var i = 0; i < outputs.Length; i++)
                {
                    values[outputs[i]] = direct != null ? direct[i] : null;
                }

                return values;
            }

            var output = Result.Output;
            var getters = output == null ? null : GetAccessor(output.GetType()).Getters;
            for (var i = 0; i < outputs.Length; i++)
            {
                var getter = getters?[i];
                values[outputs[i]] = getter != null ? getter(output!) : null;
            }

            return values;
        }

        private static class TargetType<T>
        {
            public static readonly Type Underlying = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            public static readonly bool AllowsNull = !typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) != null;
            public static readonly bool IsConvertible = typeof(IConvertible).IsAssignableFrom(Underlying) && !Underlying.IsEnum;
            public static readonly TypeCode TypeCode = Type.GetTypeCode(Underlying);
        }

        private OutputAccessor GetAccessor(Type outputType)
        {
            var row = Result.Node.Row;
            var cached = row?.LastOutputAccessor;
            if (cached != null && cached.Type == outputType) return cached;

            var byName = Getters.GetOrAdd(outputType, CompileGetters);
            var outputs = _table.Outputs;
            var getters = new Func<object, object?>?[outputs.Length];
            for (var i = 0; i < outputs.Length; i++)
            {
                byName.TryGetValue(outputs[i], out getters[i]);
            }

            var accessor = new OutputAccessor(outputType, getters);
            if (row != null) row.LastOutputAccessor = accessor;
            return accessor;
        }

        private static Dictionary<string, Func<object, object?>> CompileGetters(Type type)
        {
            var props = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            var map = new Dictionary<string, Func<object, object?>>(props.Length, StringComparer.OrdinalIgnoreCase);
            var objParam = System.Linq.Expressions.Expression.Parameter(typeof(object), "o");
            var typed = System.Linq.Expressions.Expression.Convert(objParam, type);
            for (var i = 0; i < props.Length; i++)
            {
                var prop = props[i];
                if (!prop.CanRead || prop.GetIndexParameters().Length != 0) continue;
                var body = System.Linq.Expressions.Expression.Convert(
                    System.Linq.Expressions.Expression.Property(typed, prop), typeof(object));
                map.Add(prop.Name, System.Linq.Expressions.Expression.Lambda<Func<object, object?>>(body, objParam).Compile());
            }

            return map;
        }

        internal sealed class OutputAccessor
        {
            public OutputAccessor(Type type, Func<object, object?>?[] getters)
            {
                Type = type;
                Getters = getters;
            }

            public Type Type { get; }
            public Func<object, object?>?[] Getters { get; }
        }
    }
}
