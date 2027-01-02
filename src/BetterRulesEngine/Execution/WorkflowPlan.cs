using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterRulesEngine
{
    /// <summary>
    /// A workflow bound to one set of input names and types. The frame layout is fixed up front, giving every param
    /// its own slot; expressions are compiled the first time they are needed.
    /// </summary>
    internal sealed class WorkflowPlan
    {
        private const int MinRulesPerThread = 8;
        private const int MaxThreads = 8; // more hardly helps, as compiling has a shared part

        private readonly string _workflowName;
        private readonly RuleEngineOptions _options;
        private readonly IRuleObserver[] _observers;
        private readonly ParamsProgram? _globals;
        private readonly bool _hasGlobals;
        private readonly RuleProgram[] _rules;
        private readonly InputShape _shape;
        private readonly int _frameSize;
        private readonly Slot[] _inputs;
        private readonly ExpressionScope _outerScope;
        private readonly HitPolicy _hitPolicy;

        public WorkflowPlan(string workflowName, RuleEngineOptions options, string globalsLanguage, ScopedParam[] globals, RuleNode[] rules,
            TableNode? table, HitPolicy hitPolicy, RuleInput[] inputs, Type[] types, InputShape shape)
        {
            _workflowName = workflowName;
            Table = table;
            _hitPolicy = hitPolicy;
            _options = options;
            _observers = options.Observers;
            _shape = shape;
            var slots = new Slot[inputs.Length];
            for (var i = 0; i < inputs.Length; i++) slots[i] = new Slot(inputs[i].Name, types[i], i);
            _inputs = slots;
            var globalsLang = options.Languages[globalsLanguage];
            _outerScope = new ExpressionScope(options, globalsLang, TypeSet.Create(options, types), slots);
            var builder = new PlanBuilder(options, _outerScope.Types, slots.Length);
            _hasGlobals = globals.Length > 0;
            _globals = _hasGlobals ? new ParamsProgram(builder, globalsLanguage, globals, () => _outerScope) : null;
            _rules = new RuleProgram[rules.Length];
            var hasActions = false;
            var fixedOuter = _hasGlobals ? null : _outerScope;
            Func<ExpressionScope>? scopeProvider = _hasGlobals ? () => _globals!.Scope : null;
            for (var i = 0; i < rules.Length; i++)
            {
                _rules[i] = new RuleProgram(builder, rules[i], fixedOuter, scopeProvider, globalsLang);
                if (rules[i].HasActions) hasActions = true;
            }
            _frameSize = builder.FrameSize;
            HasActions = hasActions;
        }

        private ExpressionScope GlobalsScope => _globals != null ? _globals.Scope : _outerScope;

        public bool HasActions { get; }

        public TableNode? Table { get; }
        public int FrameSize => _frameSize;
        public int InputCount => _shape.Length;
        public string[] InputNames => _shape.Names;
        public Type[] InputTypes => _shape.Types;

        public bool Matches(RuleInput[] inputs, Type[] types) => _shape.Matches(inputs, types);

        public RuleResult[] EvaluateFrame(object?[] frame, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fault = _hasGlobals ? RunGlobals(frame) : null;
            if (_hitPolicy == HitPolicy.First || _hitPolicy == HitPolicy.FirstPassed) return EvaluateUntilHit(frame, fault, cancellationToken);
            var rules = _rules;
            var results = new RuleResult[rules.Length];
            if (fault == null && _observers.Length == 0)
            {
                for (var i = 0; i < rules.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    results[i] = rules[i].Evaluate(frame, cancellationToken);
                }
            }
            else
            {
                for (var i = 0; i < rules.Length; i++)
                {
                    results[i] = Evaluate(rules[i], frame, fault, cancellationToken);
                }
            }

            return results;
        }

        /// <summary>
        /// The rules up to the first that passes. With <see cref="HitPolicy.First"/>, one that might have passed but for a
        /// fault stops it too, as going on could pick a rule it should have preceded.
        /// </summary>
        private RuleResult[] EvaluateUntilHit(object?[] frame, ErrorCause? fault, CancellationToken cancellationToken)
        {
            var rules = _rules;
            if (rules.Length == 0) return Array.Empty<RuleResult>();

            var fast = fault == null && _observers.Length == 0;
            var stopOnUndecided = _hitPolicy == HitPolicy.First;

            RuleResult first;
            if (fast)
            {
                cancellationToken.ThrowIfCancellationRequested();
                first = rules[0].Evaluate(frame, cancellationToken);
            }
            else
            {
                first = Evaluate(rules[0], frame, fault, cancellationToken);
            }

            if (rules.Length == 1 || first.IsSuccess || (stopOnUndecided && first.IsUndecided))
            {
                return new[] { first };
            }

            var rented = ArrayPool<RuleResult>.Shared.Rent(rules.Length);
            var count = 0;
            try
            {
                rented[count++] = first;
                for (var i = 1; i < rules.Length; i++)
                {
                    RuleResult result;
                    if (fast)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        result = rules[i].Evaluate(frame, cancellationToken);
                    }
                    else
                    {
                        result = Evaluate(rules[i], frame, fault, cancellationToken);
                    }

                    rented[count++] = result;
                    if (result.IsSuccess || (stopOnUndecided && result.IsUndecided)) break;
                }

                var exact = new RuleResult[count];
                Array.Copy(rented, 0, exact, 0, count);
                return exact;
            }
            finally
            {
                Array.Clear(rented, 0, count);
                ArrayPool<RuleResult>.Shared.Return(rented);
            }
        }

        public RuleResult? EvaluateRuleFrame(string ruleName, object?[] frame, CancellationToken cancellationToken)
        {
            var rule = Array.Find(_rules, r => r.Node.Rule.RuleName == ruleName);
            if (rule == null) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var fault = _hasGlobals ? RunGlobals(frame) : null;
            return Evaluate(rule, frame, fault, cancellationToken);
        }

        private RuleResult Evaluate(RuleProgram rule, object?[] frame, ErrorCause? globalsFault, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var observers = _observers;
            if (observers.Length == 0)
            {
                return globalsFault == null ? rule.Evaluate(frame, cancellationToken) : rule.Fault(frame, globalsFault);
            }

            var started = Observers.GetTimestamp(observers);
            var result = globalsFault == null ? rule.Evaluate(frame, cancellationToken) : rule.Fault(frame, globalsFault);
            Observers.RuleEvaluated(observers, _workflowName, result, started);
            return result;
        }

        /// <summary>Evaluates the table cell by cell, each at most once, and up to where the hit policy would stop.</summary>
        public TableExplanation ExplainTable(object?[] frame)
        {
            var fault = _hasGlobals ? RunGlobals(frame) : null;
            if (fault != null) throw fault.ToException("Error in global params", null);
            var rows = new RowExplanation[_rules.Length];
            var stopped = false;
            for (var i = 0; i < rows.Length; i++)
            {
                var row = _rules[i].Node.Row!;
                rows[i] = stopped ? row.Unreached() : row.Explain(_rules[i].Scope, frame);
                if (_hitPolicy == HitPolicy.First && rows[i].Status != MatchStatus.NotMatched) stopped = true;
            }

            return new TableExplanation(rows);
        }

        public TableAnalysis AnalyzeTable(IReadOnlyDictionary<string, string>? domains)
        {
            var globals = GlobalsScope;
            var lambdaLang = _options.Languages[RuleExpressionType.LambdaExpression];
            var scope = ReferenceEquals(globals.Language, lambdaLang)
                ? globals
                : new ExpressionScope(_options, lambdaLang, globals.Types, globals.Slots);
            return TableAnalyzer.Analyze(scope, _options, Table!, _rules.Select(r => r.Node.Row!).ToArray(), domains);
        }

        /// <summary>Compiles everything and reports what is invalid, without evaluating.</summary>
        public List<RuleException> Validate()
        {
            var errors = new List<RuleException>();
            if (_globals != null)
            {
                try
                {
                    _globals.Compile();
                }
                catch (RuleExpressionException ex)
                {
                    errors.Add(new RuleException($"Error in global params - {ex.Message}", null, ex.Expression, ex));
                    return errors; // every rule depends on them
                }
            }

            var invalidInputs = ValidateTableInputs(errors);

            // Compilers set by the application have never been required to be thread-safe.
            if (_rules.Length < MinRulesPerThread * 2 || _options.ExpressionCompiler != RuleEngineOptions.DefaultCompiler)
            {
                foreach (var rule in _rules) rule.Validate(errors, invalidInputs);
                return errors;
            }

            // Compiling is nearly all of the work, and this is where an application can do it ahead of time.
            var perRule = new List<RuleException>[_rules.Length];
            var threads = Math.Min(MaxThreads, Math.Min(Environment.ProcessorCount, _rules.Length / MinRulesPerThread));
            Parallel.For(0, _rules.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, i => _rules[i].Validate(perRule[i] = new List<RuleException>(), invalidInputs));
            foreach (var found in perRule) errors.AddRange(found);
            return errors;
        }

        /// <summary>Reports each invalid input column of a decision table once, and returns their indexes.</summary>
        private HashSet<int>? ValidateTableInputs(List<RuleException> errors)
        {
            if (Table == null) return null;
            var invalid = new HashSet<int>();
            var globals = GlobalsScope;
            var lambdaLang = _options.Languages[RuleExpressionType.LambdaExpression];
            var scope = ReferenceEquals(globals.Language, lambdaLang)
                ? globals
                : new ExpressionScope(_options, lambdaLang, globals.Types, globals.Slots);
            for (var i = 0; i < Table.Inputs.Length; i++)
            {
                try
                {
                    scope.Parse(Table.Inputs[i], null);
                }
                catch (RuleExpressionException ex)
                {
                    invalid.Add(i);
                    errors.Add(DecisionTableRules.CellError(null, null, Table.Inputs[i], false, null, ex));
                }
            }

            return invalid;
        }

        public List<RuleReferences> GetReferences()
        {
            var result = new List<RuleReferences>();
            foreach (var rule in _rules)
            {
                var references = new ReferenceCollector(_inputs);
                var errors = new List<RuleException>();
                if (_globals != null && _globals.Declare(references) is { } error)
                {
                    errors.Add(new RuleException($"Error in global params - {error.Message}", null, error.Expression, error));
                }
                else
                {
                    rule.CollectReferences(references, errors);
                }

                result.Add(new RuleReferences(rule.Node.Rule.RuleName, references.Inputs, references.Members, errors));
            }

            return result;
        }

        public object?[] CreateFrame(object?[] inputs)
        {
            if (_frameSize == 0) return Array.Empty<object?>();
            var frame = new object?[_frameSize];
            if (inputs.Length > 0) Array.Copy(inputs, frame, inputs.Length);
            return frame;
        }

        private ErrorCause? RunGlobals(object?[] frame)
        {
            try
            {
                _globals!.Run(frame);
                return null;
            }
            catch (Exception ex)
            {
                return _globals!.Explain(frame, ex);
            }
        }
    }

    internal sealed class PlanBuilder
    {
        private Dictionary<(ExpressionScope Outer, IExpressionLanguage Language), ExpressionScope>? _languageScopes;

        public PlanBuilder(RuleEngineOptions options, TypeSet types, int frameSize)
        {
            Options = options;
            Types = types;
            FrameSize = frameSize;
        }

        public RuleEngineOptions Options { get; }
        public TypeSet Types { get; }
        public int FrameSize { get; private set; }

        public int Reserve(int count)
        {
            var first = FrameSize;
            FrameSize += count;
            return first;
        }

        public ExpressionScope GetScopeForLanguage(ExpressionScope outer, IExpressionLanguage language)
        {
            if (ReferenceEquals(outer.Language, language)) return outer;
            _languageScopes ??= new Dictionary<(ExpressionScope, IExpressionLanguage), ExpressionScope>();
            var key = (outer, language);
            if (!_languageScopes.TryGetValue(key, out var scope))
            {
                scope = new ExpressionScope(Options, language, Types, outer.Slots, outer.Conditions);
                _languageScopes[key] = scope;
            }

            return scope;
        }
    }

    /// <summary>
    /// Global or local params, and the scope that results from adding them to the outer one. If a guard is given, the
    /// params it needs run first, and the others separately, so that the guard can protect them.
    /// </summary>
    internal sealed class ParamsProgram
    {
        private readonly PlanBuilder _builder;
        private readonly IExpressionLanguage _language;
        private readonly ScopedParam[] _params;
        private readonly Func<ExpressionScope> _outer;
        private readonly string? _guard;
        private readonly int _firstSlot;
        private readonly int _progressSlot; // how many params have been computed, so that one that was null is not run again
        private readonly object _bindLock = new object();
        private volatile ExpressionScope? _scope;
        private List<(Slot Slot, System.Linq.Expressions.Expression Value, ScopedParam Param)>? _assignments; // in the order they run
        private int _guardCount; // how many of them, from the first, the guard needs
        private bool _guardNeedsInvalid; // the guard uses the param that _error is about, or one after it
        private List<Slot>? _allSlots; // including outer ones hidden by a param, which may be computed from them
        private RuleExpressionException? _error;
        private volatile Action<object?[]>? _assignForGuard;
        private volatile Action<object?[]>? _assign; // the params that the guard does not need
        private volatile TracedExpression?[]? _traced; // created by the first failure

        public ParamsProgram(PlanBuilder builder, string language, ScopedParam[] parameters, Func<ExpressionScope> outer, string? guard = null)
        {
            _builder = builder;
            _language = builder.Options.Languages[language];
            _params = parameters;
            _outer = outer;
            _guard = parameters.Length == 0 ? null : guard;
            _firstSlot = builder.Reserve(parameters.Length);
            _progressSlot = builder.Options.ExplainErrors && parameters.Length > 1 ? builder.Reserve(1) : -1;
        }

        /// <summary>The outer names plus these params. If a param is invalid, just the names before it.</summary>
        public ExpressionScope Scope
        {
            get
            {
                if (_scope == null) Bind();
                return _scope!;
            }
        }

        /// <summary>Makes the params known to the collector. Returns the reason one is invalid, or null.</summary>
        public RuleExpressionException? Declare(ReferenceCollector references)
        {
            _ = Scope;
            foreach (var (slot, value, _) in _assignments!) references.AddParam(slot, value);
            return _error;
        }

        /// <summary>Compiles all params, also those the guard needs.</summary>
        public void Compile()
        {
            if (_assign != null) return;
            if (_guard != null) CompileForGuard();
            _ = Scope;
            if (_error != null) throw InvalidParam();
            lock (_bindLock)
            {
                _assign ??= CompileRange(_guardCount, _assignments!.Count);
            }
        }

        private void CompileForGuard()
        {
            if (_assignForGuard != null) return;
            _ = Scope;
            if (_guardNeedsInvalid) throw InvalidParam();
            lock (_bindLock)
            {
                _assignForGuard ??= CompileRange(0, _guardCount);
            }
        }

        private RuleExpressionException InvalidParam() => new RuleExpressionException(_error!.Expression, _error.InnerException!);

        private Action<object?[]> CompileRange(int first, int end) => first == end
            ? _ => { }
            : FrameLambda.CompileAssignments(_assignments!.Skip(first).Take(end - first).Select(a => (a.Slot, a.Value)).ToList(),
                _allSlots!, _builder.Options.ExpressionCompiler, _progressSlot, first);

        /// <summary>Computes the params that the guard needs. The others are left null until <see cref="Run"/>.</summary>
        public void RunForGuard(object?[] frame)
        {
            if (_guard == null) return;
            CompileForGuard();
            _assignForGuard!(frame);
        }

        /// <summary>Computes the params, except those that <see cref="RunForGuard"/> already has.</summary>
        public void Run(object?[] frame)
        {
            if (_params.Length == 0 && _scope != null) return;
            Compile();
            _assign!(frame);
        }

        /// <summary>Finds the param that made <see cref="Run"/>, or <see cref="RunForGuard"/>, throw, and why.</summary>
        public ErrorCause Explain(object?[] frame, Exception error, bool forGuard = false)
        {
            if (error is RuleExpressionException || (forGuard ? _assignForGuard : _assign) == null) return ErrorCause.Of(error);
            var assignments = _assignments!;
            var first = forGuard ? 0 : _guardCount;
            var end = forGuard ? _guardCount : assignments.Count;
            // Once the params are counted, the one that failed is known, and it is the only one that is run again.
            var computed = _progressSlot < 0 ? (int?)null : frame[_progressSlot] as int? ?? 0;
            var failed = computed is int done && done < end ? done : end - first == 1 ? first : -1;
            if (_builder.Options.ExplainErrors && TracedExpression.IsWorthRepeating(error))
            {
                var traced = _traced ??= assignments.Select(a => TracedExpression.Create(a.Param.Expression ?? "", a.Value, a.Slot.Type, _allSlots!)).ToArray();
                frame = (object?[])frame.Clone();
                for (var i = first; i < end; i++)
                {
                    var (slot, _, param) = assignments[i];
                    if (computed is int count ? i < count : frame[slot.Index] != null) continue; // it had been computed before the error
                    var run = traced[i]?.Run(frame);
                    if (run == null || run.Error != null && !run.Repeats(error)) break;
                    if (run.Error != null) return new ErrorCause(error, param.Expression, run.Failure, param.Name);
                    if (computed != null) break; // it succeeded this time, and the params after it were never reached
                    frame[slot.Index] = run.Value;
                }
            }

            return failed >= 0
                ? new ErrorCause(error, assignments[failed].Param.Expression, null, assignments[failed].Param.Name)
                : new ErrorCause(error, null);
        }

        private void Bind()
        {
            lock (_bindLock)
            {
                if (_scope != null) return;
                var outer = _outer();
                var outerSlots = outer.Slots;
                var slots = new List<Slot>(outerSlots.Count + _params.Length);
                for (var i = 0; i < outerSlots.Count; i++) slots.Add(outerSlots[i]);
                var assignments = new List<(Slot, System.Linq.Expressions.Expression, ScopedParam)>(_params.Length);
                for (var i = 0; i < _params.Length; i++)
                {
                    try
                    {
                        var value = ParseExpression(_params[i].Expression, slots, null);
                        var slot = new Slot(_params[i].Name, value.Type, _firstSlot + i);
                        assignments.Add((slot, value, _params[i]));
                        AddAndHideInPlace(slots, slot);
                    }
                    catch (Exception ex)
                    {
                        var cause = ex is RuleExpressionException ? ex.InnerException! : ex;
                        _error = new RuleExpressionException(_params[i].Expression ?? "",
                            new Exception($"{cause.Message}, in ScopedParam: {_params[i].Name}", cause));
                        break;
                    }
                }

                _assignments = _guard == null ? assignments : MoveForGuard(assignments, slots);
                if (assignments.Count > 0)
                {
                    var all = new List<Slot>(outerSlots.Count + assignments.Count);
                    for (var i = 0; i < outerSlots.Count; i++) all.Add(outerSlots[i]);
                    for (var i = 0; i < assignments.Count; i++) all.Add(assignments[i].Item1);
                    _allSlots = all;
                }

                _scope = assignments.Count == 0 && ReferenceEquals(_language, outer.Language)
                    ? outer
                    : CreateScope(slots, assignments.Count == 0 ? outer.Conditions : null);
            }
        }

        private System.Linq.Expressions.Expression ParseExpression(string? text, List<Slot> slots, Type? resultType)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("The expression is empty.");
                var parameters = new System.Linq.Expressions.ParameterExpression[slots.Count];
                for (var i = 0; i < slots.Count; i++) parameters[i] = slots[i].Parameter;
                var body = _language.Parse(new ExpressionSource(text!, parameters, resultType, _builder.Types));
                return _builder.Options.AllowReflection ? body : ReflectionGuard.Apply(body, text!);
            }
            catch (Exception ex)
            {
                throw new RuleExpressionException(text ?? "", ex);
            }
        }

        /// <summary>Puts the params that the guard uses, directly or through others, before the rest.</summary>
        private List<(Slot, System.Linq.Expressions.Expression, ScopedParam)> MoveForGuard(
            List<(Slot Slot, System.Linq.Expressions.Expression Value, ScopedParam Param)> assignments, List<Slot> slots)
        {
            // An invalid param and those after it have no type, but the guard may still name them, and must then not be
            // taken to mean something else, such as an input they hide.
            var unknown = new List<Slot>();
            var guardSlots = slots;
            if (_error != null)
            {
                guardSlots = new List<Slot>(slots);
                for (var i = assignments.Count; i < _params.Length; i++)
                {
                    var name = _params[i].Name;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var u = new Slot(name, typeof(object), -1); // only parsed with, and never compiled
                    unknown.Add(u);
                    AddAndHideInPlace(guardSlots, u);
                }
            }

            HashSet<System.Linq.Expressions.ParameterExpression> needed;
            try
            {
                needed = FrameLambda.FreeVariables.Of(ParseExpression(_guard, guardSlots, typeof(bool))).Free;
            }
            catch (RuleExpressionException)
            {
                _guardNeedsInvalid = _error != null; // else it is the guard that is invalid, which is reported when it is compiled
                return assignments;
            }

            _guardNeedsInvalid = unknown.Any(s => needed.Contains(s.Parameter));
            // A param only uses earlier ones, so going back finds them all.
            for (var i = assignments.Count - 1; i >= 0; i--)
            {
                if (needed.Contains(assignments[i].Slot.Parameter)) needed.UnionWith(FrameLambda.FreeVariables.Of(assignments[i].Value).Free);
            }

            _guardCount = assignments.Count(a => needed.Contains(a.Slot.Parameter));
            return assignments.OrderBy(a => needed.Contains(a.Slot.Parameter) ? 0 : 1).ToList(); // which keeps their order otherwise
        }

        /// <summary>An inner param hides an outer one of the same name.</summary>
        private void AddAndHideInPlace(List<Slot> slots, Slot added)
        {
            var comparison = _builder.Options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            for (var i = slots.Count - 1; i >= 0; i--)
            {
                if (string.Equals(slots[i].Name, added.Name, comparison)) slots.RemoveAt(i);
            }

            slots.Add(added);
        }

        private ExpressionScope CreateScope(IReadOnlyList<Slot> slots, ConditionCache? conditions = null) =>
            new ExpressionScope(_builder.Options, _language, _builder.Types, slots, conditions);
    }

    /// <summary>A rule bound to its plan.</summary>
    internal sealed class RuleProgram
    {
        private readonly RuleEngineOptions _options;
        private readonly Rule _rule;
        private readonly RuleOperator _operator;
        private readonly bool _hasProblems;
        private readonly bool _hasLocalParams;
        private readonly bool _isPerformanceMode;
        private readonly ParamsProgram? _locals;
        private readonly Func<ExpressionScope>? _outer;
        private readonly RuleProgram[] _children;
        private readonly string? _guardText;
        private readonly string? _conditionText;
        private volatile ExpressionScope? _scope;
        private volatile Func<object?[], bool>? _guardCompiled;
        private volatile Func<object?[], bool>? _conditionCompiled;
        private volatile Template? _message;
        private volatile LateExpression? _output;
        private volatile LateExpression? _onSuccessOutput;
        private volatile LateExpression? _onFailureOutput;
        private volatile LateExpression[]? _onSuccessAdditional;
        private volatile LateExpression[]? _onFailureAdditional;

        public RuleProgram(PlanBuilder builder, RuleNode node, ExpressionScope? fixedOuter, Func<ExpressionScope>? outer,
            IExpressionLanguage outerLanguage)
        {
            _options = builder.Options;
            Node = node;
            _rule = node.Rule;
            _operator = node.Operator;
            _hasProblems = node.Problems != null;
            _hasLocalParams = node.LocalParams.Length > 0;
            _isPerformanceMode = builder.Options.NestedRuleExecutionMode == NestedRuleExecutionMode.Performance;
            _guardText = string.IsNullOrWhiteSpace(node.Rule.Guard) ? null : node.Rule.Guard;
            _conditionText = node.Rule.Expression;
            var ruleLang = builder.Options.Languages[node.Language];
            if (!_hasLocalParams && fixedOuter != null)
            {
                _scope = builder.GetScopeForLanguage(fixedOuter, ruleLang);
            }
            else if (!_hasLocalParams && ReferenceEquals(ruleLang, outerLanguage))
            {
                _outer = outer;
            }
            else
            {
                _locals = new ParamsProgram(builder, node.Language, node.LocalParams,
                    fixedOuter != null ? () => fixedOuter : outer!, _guardText);
            }

            if (_hasProblems || node.Children.Length == 0)
            {
                _children = Array.Empty<RuleProgram>();
            }
            else
            {
                _children = new RuleProgram[node.Children.Length];
                var childFixedOuter = _scope;
                Func<ExpressionScope>? scopeProvider = childFixedOuter == null ? () => Scope : null;
                for (var i = 0; i < node.Children.Length; i++)
                {
                    _children[i] = new RuleProgram(builder, node.Children[i], childFixedOuter, scopeProvider, ruleLang);
                }
            }
        }

        public RuleNode Node { get; }

        /// <summary>The names the rule can see.</summary>
        public ExpressionScope Scope => _scope ?? ResolveScope();

        private ExpressionScope ResolveScope() =>
            _scope = _locals != null ? _locals.Scope : _outer!();

        public object? EvaluateActionExpression(bool isSuccess, string expression, object?[] frame)
        {
            if (isSuccess)
            {
                var late = _onSuccessOutput ??= new LateExpression(expression);
                return late.Evaluate(Scope, frame);
            }
            else
            {
                var late = _onFailureOutput ??= new LateExpression(expression);
                return late.Evaluate(Scope, frame);
            }
        }

        public object? EvaluateAdditionalInput(bool isSuccess, ScopedParam[] additional, int index, object?[] frame)
        {
            var cache = isSuccess ? _onSuccessAdditional : _onFailureAdditional;
            if (cache == null)
            {
                cache = new LateExpression[additional.Length];
                for (var i = 0; i < additional.Length; i++) cache[i] = new LateExpression(additional[i].Expression ?? "");
                if (isSuccess) _onSuccessAdditional = cache;
                else _onFailureAdditional = cache;
            }

            return cache[index].Evaluate(Scope, frame);
        }

        public RuleResult Evaluate(object?[] frame, CancellationToken cancellationToken)
        {
            if (_hasProblems) return Fault(frame, InvalidDefinition());
            if (_guardText != null && CheckGuard(frame, cancellationToken) is { } ended) return ended;
            if (_hasLocalParams && RunLocals(frame, false) is { } fault) return fault;

            RuleResult result;
            try
            {
                if (_operator != RuleOperator.None)
                {
                    result = EvaluateChildren(frame, cancellationToken);
                }
                else
                {
                    var condition = _conditionCompiled ?? CompileCondition();
                    result = new RuleResult(this, condition(frame) ? RuleStatus.Passed : RuleStatus.Failed, frame, null, null);
                }
            }
            catch (RuleExpressionException ex)
            {
                return CompileFault(frame, ex);
            }
            catch (OperationCanceledException) when (_operator != RuleOperator.None && cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (_operator == RuleOperator.None || !(ex is RuleException))
            {
                return Fault(frame, EvaluationError(frame, _conditionText, ex));
            }

            if (result.Status == RuleStatus.Passed && (_rule.Message != null || _rule.Output != null))
            {
                AddMessageAndOutput(result);
            }

            return result;
        }

        private Func<object?[], bool> CompileCondition()
        {
            var scope = Scope;
            return _conditionCompiled = scope.Conditions.Get(scope, _conditionText ?? "");
        }

        private Func<object?[], bool> CompileGuard()
        {
            var scope = Scope;
            return _guardCompiled = scope.Conditions.Get(scope, _guardText ?? "");
        }

        /// <summary>Returns the rule's result if the guard, or a local param it needs, ends the evaluation, else null.</summary>
        private RuleResult? CheckGuard(object?[] frame, CancellationToken cancellationToken)
        {
            if (_hasLocalParams && RunLocals(frame, true) is { } fault) return fault;
            try
            {
                var guard = _guardCompiled ?? CompileGuard();
                return guard(frame) ? null : Result(RuleStatus.Skipped, frame);
            }
            catch (RuleExpressionException ex)
            {
                return CompileFault(frame, ex);
            }
            catch (OperationCanceledException) when (_operator != RuleOperator.None && cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return Fault(frame, EvaluationError(frame, _guardText, ex));
            }
        }

        /// <summary>Computes the local params that the guard needs, or all others. Returns the rule's result if one fails, else null.</summary>
        private RuleResult? RunLocals(object?[] frame, bool forGuard)
        {
            try
            {
                if (forGuard) _locals!.RunForGuard(frame);
                else _locals!.Run(frame);
                return null;
            }
            catch (RuleExpressionException ex)
            {
                return CompileFault(frame, ex);
            }
            catch (Exception ex)
            {
                return Fault(frame, _locals!.Explain(frame, ex, forGuard).ToException($"Error while executing scoped params for rule `{_rule.RuleName}`", _rule.RuleName));
            }
        }

        private void AddMessageAndOutput(RuleResult result)
        {
            // The application may still change these two properties of its rule, so what is kept is only used for the same text.
            var message = _rule.Message;
            var output = _rule.Output;
            try
            {
                if (message != null)
                {
                    var template = _message;
                    if (template == null || !ReferenceEquals(template.Text, message)) _message = template = Scope.GetTemplate(message);
                    result.Message = template.Format(Scope, result.Frame);
                }

                if (!string.IsNullOrWhiteSpace(output))
                {
                    var expression = _output;
                    if (expression == null || !ReferenceEquals(expression.Text, output)) _output = expression = new LateExpression(output!);
                    result.Output = expression.Evaluate(Scope, result.Frame, explain: Node.Row == null);
                }
            }
            catch (Exception ex)
            {
                var cause = ErrorCause.Of(ex);
                result.OutputException = FindFailedCell(result.Frame, true, cause.Error) ??
                    cause.ToException($"Error in the message or output of rule `{_rule.RuleName}`", _rule.RuleName);
            }
        }

        // A row's cells have already been run again, so its whole condition is not run a third time.
        private RuleException EvaluationError(object?[] frame, string? expressionText, Exception error) =>
            FindFailedCell(frame, false, error) ??
            new ErrorCause(error, expressionText, Node.Row == null ? Scope.Explain<bool>(expressionText ?? "", frame, error) : null)
                .ToException($"Error while executing rule : {_rule.RuleName}", _rule.RuleName);

        /// <summary>For a row of a decision table: the cell that failed, or null if that is not known.</summary>
        private DecisionCellException? FindFailedCell(object?[] frame, bool outputs, Exception error) =>
            Node.Row == null || !_options.ExplainErrors || error is RuleExpressionException || !TracedExpression.IsWorthRepeating(error)
                ? null
                : Node.Row.FindFailedCell(Scope, frame, outputs, error);

        /// <summary>The result for a rule whose global params failed.</summary>
        public RuleResult Fault(object?[] frame, ErrorCause globalsError) =>
            Fault(frame, globalsError.ToException($"Error in global params for rule `{_rule.RuleName}`", _rule.RuleName));

        // A new one each time, as it may be thrown on several threads.
        private RuleException InvalidDefinition() =>
            new RuleException(RuleNode.DescribeProblems(_rule, Node.Problems!), _rule.RuleName, null);

        public void Validate(List<RuleException> errors, ICollection<int>? invalidInputs = null)
        {
            if (_hasProblems)
            {
                errors.Add(InvalidDefinition());
                return;
            }

            void Add(RuleExpressionException ex) => errors.Add(CompileError(ex));

            try
            {
                _locals?.Compile();
                if (_guardText != null && _guardCompiled == null) CompileGuard();
                if (_operator == RuleOperator.None && _conditionCompiled == null) CompileCondition();
            }
            catch (RuleExpressionException ex)
            {
                if (Node.Row == null) Add(ex);
                else AddCellErrors(errors, ex, false, invalidInputs);
                return;
            }

            foreach (var child in _children) child.Validate(errors);

            var scope = Scope;
            if (scope.HasUntypedSlots) return; // only an execution can tell the types action expressions will see
            if (_rule.Message != null)
            {
                foreach (var expression in scope.GetTemplate(_rule.Message).Expressions) Check(expression);
            }

            if (!string.IsNullOrWhiteSpace(_rule.Output))
            {
                if (Node.Row == null) Check(_rule.Output!);
                else if (scope.Check<object?>(_rule.Output!) is { } error) AddCellErrors(errors, error, true, null);
            }

            CheckActions(errors, action => new ActionValidationContext(action.Arguments, scope, Add));

            void Check(string expression)
            {
                var error = scope.Check<object?>(expression);
                if (error != null) Add(error);
            }
        }

        public void CollectReferences(ReferenceCollector references, List<RuleException> errors)
        {
            if (_hasProblems)
            {
                errors.Add(InvalidDefinition());
                return;
            }

            void Add(RuleExpressionException? ex)
            {
                if (ex != null) errors.Add(CompileError(ex));
            }

            if (_locals != null)
            {
                var error = _locals.Declare(references);
                Add(error);
                if (error != null) return; // the rest may use the missing param
            }

            var rule = _rule;
            var scope = Scope;
            if (_guardText != null) Add(scope.Collect<bool>(rule.Guard, references));
            if (_operator == RuleOperator.None) Add(scope.Collect<bool>(rule.Expression, references));
            foreach (var child in _children) child.CollectReferences(references, errors);
            if (rule.Message != null)
            {
                foreach (var expression in scope.GetTemplate(rule.Message).Expressions) Add(scope.CollectLate<object?>(expression, references));
            }

            if (!string.IsNullOrWhiteSpace(rule.Output)) Add(scope.CollectLate<object?>(rule.Output!, references));
            if (rule.ErrorMessage != null) CollectErrorMessage(rule.ErrorMessage, references);
            CheckActions(errors, action => new ActionValidationContext(action.Arguments, scope, Add, references));
        }

        private void CollectErrorMessage(string message, ReferenceCollector references)
        {
            var slots = Scope.Slots;
            foreach (var path in ErrorMessageFormatter.GetPaths(message))
            {
                var slot = slots.FirstOrDefault(s => s.Name == path[0]);
                if (slot == null) continue;
                System.Linq.Expressions.Expression value = slot.Parameter;
                foreach (var name in path.Skip(1))
                {
                    var property = ErrorMessageFormatter.FindProperty(value.Type, name);
                    if (property == null) break;
                    value = System.Linq.Expressions.Expression.Property(value, property);
                }

                references.Visit(value);
            }
        }

        private void CheckActions(List<RuleException> errors, Func<ActionNode, ActionValidationContext> createContext)
        {
            foreach (var action in new[] { Node.OnSuccess, Node.OnFailure })
            {
                if (action == null) continue;
                try
                {
                    action.Action.Validate(createContext(action));
                }
                catch (Exception ex)
                {
                    errors.Add(new RuleException($"Error in action `{action.Arguments.ActionName}` of rule `{_rule.RuleName}` - {ex.Message}",
                        _rule.RuleName, null, ex));
                }
            }
        }

        private RuleResult EvaluateChildren(object?[] frame, CancellationToken cancellationToken)
        {
            var isAnd = _operator == RuleOperator.And;
            var children = _children;
            var passed = isAnd && children.Length > 0;
            var results = new RuleResult[children.Length];
            var stopEarly = _isPerformanceMode;
            for (var i = 0; i < children.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = results[i] = children[i].Evaluate(frame, cancellationToken);
                passed = isAnd ? passed && result.IsSuccess : passed || result.IsSuccess;
                if (passed != isAnd && stopEarly)
                {
                    Array.Resize(ref results, i + 1);
                    break;
                }
            }

            return new RuleResult(this, passed ? RuleStatus.Passed : RuleStatus.Failed, frame, null, results);
        }

        /// <summary>Reports the cells of a table row that cause <paramref name="error"/>, or the error itself if none does.</summary>
        private void AddCellErrors(List<RuleException> errors, RuleExpressionException error, bool outputs, ICollection<int>? invalidInputs)
        {
            var cells = Node.Row!.FindCellErrors(Scope, outputs, invalidInputs);
            errors.AddRange(cells);
            var explained = cells.Count > 0 || !outputs && invalidInputs != null &&
                invalidInputs.Any(i => Node.Row.Conditions[i] != null);
            if (!explained) errors.Add(CompileError(error));
        }

        private RuleException CompileError(RuleExpressionException ex)
        {
            if (Node.Row != null)
            {
                var cells = Node.Row.FindCellErrors(Scope, ex.Expression == _rule.Output, null);
                if (cells.Count > 0) return cells[0];
            }

            return new RuleException($"Error while compiling rule `{_rule.RuleName}`: {ex.Message}", _rule.RuleName, ex.Expression, ex);
        }

        private RuleResult CompileFault(object?[] frame, RuleExpressionException ex) => Fault(frame, CompileError(ex));

        private RuleResult Fault(object?[] frame, RuleException exception)
        {
            if (_options.ThrowOnError) throw exception;
            return Result(RuleStatus.Faulted, frame, exception);
        }

        private RuleResult Result(RuleStatus status, object?[] frame, Exception? exception = null, RuleResult[]? children = null) =>
            new RuleResult(this, status, frame, exception, children);
    }
}
