using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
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
        private const int MaxWholeExprCse = 64;
        private static readonly object NoTablePlan = new object();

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
        private readonly Dictionary<string, SharedConditionEntry>? _sharedConditions;
        private readonly SubexpressionCsePlan? _subexprCse;
        private readonly int _cseSelfSlot = -1;
        private readonly int _cseClearStart;
        private readonly int _cseClearCount;
        private Dictionary<string, RuleProgram>? _rulesByName;
        private volatile object? _tablePlan;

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
            var enableCse = table == null && options.Observers.Length == 0 && ReferenceEquals(options.ExpressionCompiler, RuleEngineOptions.DefaultCompiler);
            for (var i = 0; i < rules.Length; i++)
            {
                _rules[i] = new RuleProgram(this, builder, rules[i], fixedOuter, scopeProvider, globalsLang, enableCse);
                if (rules[i].HasActions) hasActions = true;
            }

            if (enableCse)
            {
                ConfigureCse(builder, out _sharedConditions, out _subexprCse, out _cseSelfSlot, out _cseClearStart, out _cseClearCount);
            }

            _frameSize = builder.FrameSize;
            HasActions = hasActions;
        }

        private ExpressionScope GlobalsScope => _globals != null ? _globals.Scope : _outerScope;

        private ExpressionScope TableScope
        {
            get
            {
                var globals = GlobalsScope;
                var lambdaLang = _options.Languages[RuleExpressionType.LambdaExpression];
                return ReferenceEquals(globals.Language, lambdaLang)
                    ? globals
                    : new ExpressionScope(_options, lambdaLang, globals.Types, globals.Slots);
            }
        }

        internal string WorkflowName => _workflowName;
        internal RuleProgram[] Rules => _rules;
        internal bool HasGlobals => _hasGlobals;
        internal bool HasCse => _cseClearCount > 0;
        public bool HasActions { get; }

        internal void InvalidateCse(object?[] frame)
        {
            if (_cseClearCount > 0) Array.Clear(frame, _cseClearStart, _cseClearCount);
        }

        public TableNode? Table { get; }
        public int FrameSize => _frameSize;
        public int InputCount => _shape.Length;
        public string[] InputNames => _shape.Names;
        public Type[] InputTypes => _shape.Types;

        public bool Matches(RuleInput[] inputs, Type[] types) => _shape.Matches(inputs, types);

        internal DecisionTablePlan? GetOrCreateTablePlan()
        {
            var cached = _tablePlan;
            if (cached != null) return ReferenceEquals(cached, NoTablePlan) ? null : (DecisionTablePlan)cached;
            lock (this)
            {
                cached = _tablePlan;
                if (cached != null) return ReferenceEquals(cached, NoTablePlan) ? null : (DecisionTablePlan)cached;
                var created = DecisionTablePlan.TryCreate(Table!, this, TableScope, _options);
                _tablePlan = (object?)created ?? NoTablePlan;
                return created;
            }
        }

        internal DecisionResult EvaluateTableFallback(object?[] frame, CancellationToken cancellationToken,
            bool globalsAlreadyRun = false, ErrorCause? globalsError = null)
        {
            var table = Table!;
            var evaluated = globalsAlreadyRun
                ? EvaluateFrameAfterGlobals(frame, globalsError, cancellationToken)
                : EvaluateFrame(frame, cancellationToken);
            var results = new WorkflowResult(_workflowName, evaluated);
            DecisionHit[] hits;
            if (table.HitPolicy == HitPolicy.First)
            {
                if (evaluated.Length > 0)
                {
                    var last = evaluated[evaluated.Length - 1];
                    if (last.HasErrors) results.ThrowIfErrors();
                    hits = last.IsSuccess
                        ? new[] { new DecisionHit(last, last.Node.Row!.Number, table) }
                        : Array.Empty<DecisionHit>();
                }
                else
                {
                    hits = Array.Empty<DecisionHit>();
                }
            }
            else
            {
                var count = 0;
                for (var i = 0; i < evaluated.Length; i++)
                {
                    var r = evaluated[i];
                    if (r.HasErrors) results.ThrowIfErrors();
                    if (r.IsSuccess) count++;
                }

                if (count == 0)
                {
                    hits = Array.Empty<DecisionHit>();
                }
                else
                {
                    hits = new DecisionHit[count];
                    var pos = 0;
                    for (var i = 0; i < evaluated.Length; i++)
                    {
                        var r = evaluated[i];
                        if (r.IsSuccess) hits[pos++] = new DecisionHit(r, r.Node.Row!.Number, table);
                    }
                }
            }

            if (hits.Length > 1 && table.HitPolicy == HitPolicy.Unique) throw new DecisionConflictException(_workflowName, hits);
            return new DecisionResult(results, hits);
        }

        public RuleResult[] EvaluateFrame(object?[] frame, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_cseSelfSlot >= 0) frame[_cseSelfSlot] = frame;
            var fault = _hasGlobals ? RunGlobals(frame) : null;
            return EvaluateFrameAfterGlobals(frame, fault, cancellationToken);
        }

        private RuleResult[] EvaluateFrameAfterGlobals(object?[] frame, ErrorCause? fault, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_cseSelfSlot >= 0) frame[_cseSelfSlot] = frame;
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
            var rule = FindRule(ruleName);
            if (rule == null) return null;
            cancellationToken.ThrowIfCancellationRequested();
            if (_cseSelfSlot >= 0) frame[_cseSelfSlot] = frame;
            var fault = _hasGlobals ? RunGlobals(frame) : null;
            return Evaluate(rule, frame, fault, cancellationToken);
        }

        private RuleProgram? FindRule(string ruleName)
        {
            var rules = _rules;
            if (rules.Length <= 8 || ruleName == null)
            {
                for (var i = 0; i < rules.Length; i++)
                {
                    if (string.Equals(rules[i].Node.Rule.RuleName, ruleName, StringComparison.Ordinal)) return rules[i];
                }

                return null;
            }

            var map = Volatile.Read(ref _rulesByName) ?? BuildRulesByNameMap(rules);
            return map.TryGetValue(ruleName, out var found) ? found : null;
        }

        private Dictionary<string, RuleProgram> BuildRulesByNameMap(RuleProgram[] rules)
        {
            var map = new Dictionary<string, RuleProgram>(rules.Length, StringComparer.Ordinal);
            for (var i = 0; i < rules.Length; i++)
            {
                var name = rules[i].Node.Rule.RuleName;
                if (name != null && !map.ContainsKey(name)) map.Add(name, rules[i]);
            }

            return Interlocked.CompareExchange(ref _rulesByName, map, null) ?? map;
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

        public TableAnalysis AnalyzeTable(IReadOnlyDictionary<string, string>? domains) =>
            TableAnalyzer.Analyze(TableScope, _options, Table!, _rules.Select(r => r.Node.Row!).ToArray(), domains);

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
            var perRule = new List<RuleException>?[_rules.Length];
            var threads = Math.Min(MaxThreads, Math.Min(Environment.ProcessorCount, _rules.Length / MinRulesPerThread));
            Parallel.For(0, _rules.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
            {
                List<RuleException>? ruleErrors = null;
                _rules[i].Validate(ref ruleErrors, invalidInputs);
                if (ruleErrors != null) perRule[i] = ruleErrors;
            });
            for (var i = 0; i < perRule.Length; i++)
            {
                var found = perRule[i];
                if (found != null) errors.AddRange(found);
            }

            return errors;
        }

        /// <summary>Reports each invalid input column of a decision table once, and returns their indexes.</summary>
        private HashSet<int>? ValidateTableInputs(List<RuleException> errors)
        {
            if (Table == null) return null;
            var invalid = new HashSet<int>();
            var scope = TableScope;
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

        internal ErrorCause? RunGlobals(object?[] frame)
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

        internal bool TryCompileCseCondition(ExpressionScope scope, string text, out Func<object?[], bool> compiled,
            out bool isPure, out Func<object?[], bool>? pureGuard)
        {
            Func<object?[], bool>? baseCompiled = null;
            var basePure = false;
            Func<object?[], bool>? baseGuard = null;
            var hasBase = _subexprCse != null && _subexprCse.TryGetOrCompile(scope, text, out baseCompiled, out basePure, out baseGuard);

            if (_sharedConditions != null && _sharedConditions.TryGetValue(text, out var shared))
            {
                compiled = shared.GetOrCompile(scope, text, _cseClearStart, _cseClearCount, baseCompiled, out isPure);
                pureGuard = null; // SharedConditionEntry already guards all unsealed sources in the whole expression.
                return true;
            }

            if (hasBase)
            {
                compiled = baseCompiled!;
                isPure = basePure;
                pureGuard = baseGuard;
                return true;
            }

            compiled = null!;
            isPure = false;
            pureGuard = null;
            return false;
        }

        private void ConfigureCse(PlanBuilder builder, out Dictionary<string, SharedConditionEntry>? sharedConditions,
            out SubexpressionCsePlan? subexprCse, out int cseSelfSlot, out int cseClearStart, out int cseClearCount)
        {
            sharedConditions = null;
            subexprCse = null;
            cseSelfSlot = -1;
            cseClearStart = 0;
            cseClearCount = 0;

            Dictionary<string, int>? counts = null;
            List<string>? linqTexts = null;
            HashSet<string>? linqTextSet = null;

            void RecordText(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                counts ??= new Dictionary<string, int>(StringComparer.Ordinal);
                counts[text!] = counts.TryGetValue(text!, out var c) ? c + 1 : 1;
                if (CseAnalyzer.ContainsLinqAggregateToken(text!))
                {
                    linqTextSet ??= new HashSet<string>(StringComparer.Ordinal);
                    if (linqTextSet.Add(text!))
                    {
                        linqTexts ??= new List<string>();
                        linqTexts.Add(text!);
                    }
                }
            }

            void Collect(RuleProgram[] programs)
            {
                for (var i = 0; i < programs.Length; i++)
                {
                    var p = programs[i];
                    if (!p.SharesGlobalsScope) continue;
                    RecordText(p.GuardText);
                    if (p.IsLeaf) RecordText(p.ConditionText);
                    if (p.Children.Length > 0) Collect(p.Children);
                }
            }

            Collect(_rules);

            var hasSubexpr = linqTexts != null && linqTexts.Count >= 2;
            if (hasSubexpr)
            {
                // Keep self-reference slot outside the cleared CSE cache range.
                cseSelfSlot = builder.Reserve(1);
            }

            cseClearStart = builder.FrameSize;

            if (counts != null)
            {
                var reserved = 0;
                foreach (var pair in counts)
                {
                    if (pair.Value < 2) continue;
                    if (reserved >= MaxWholeExprCse) break;
                    sharedConditions ??= new Dictionary<string, SharedConditionEntry>(StringComparer.Ordinal);
                    sharedConditions[pair.Key] = new SharedConditionEntry(builder.Reserve(1));
                    reserved++;
                }
            }

            var dataSlot = -1;
            if (hasSubexpr)
            {
                dataSlot = builder.Reserve(1);
            }

            cseClearCount = builder.FrameSize - cseClearStart;

            if (hasSubexpr)
            {
                subexprCse = new SubexpressionCsePlan(linqTexts!.ToArray(), linqTextSet!, cseSelfSlot, dataSlot, cseClearStart, cseClearCount);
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
        private volatile bool _guardParamsMayMutate;
        private volatile bool _restParamsMayMutate;
        private volatile Action<object?[]>? _assignForGuard;
        private volatile Action<object?[]>? _assign; // the params that the guard does not need
        private volatile TracedExpression?[]? _traced; // created by the first failure

        public bool GuardParamsMayMutate => _guardParamsMayMutate;
        public bool RestParamsMayMutate => _restParamsMayMutate;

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

                    var allParams = CseAnalyzer.CreateScopeParamSet(all);
                    var guardMutates = false;
                    for (var i = 0; i < _guardCount; i++)
                    {
                        if (!CseAnalyzer.IsProvablyPure(_assignments[i].Value, allParams))
                        {
                            guardMutates = true;
                            break;
                        }
                    }

                    var restMutates = false;
                    for (var i = _guardCount; i < _assignments.Count; i++)
                    {
                        if (!CseAnalyzer.IsProvablyPure(_assignments[i].Value, allParams))
                        {
                            restMutates = true;
                            break;
                        }
                    }

                    _guardParamsMayMutate = guardMutates;
                    _restParamsMayMutate = restMutates;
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
        private readonly WorkflowPlan _plan;
        private readonly RuleEngineOptions _options;
        private readonly Rule _rule;
        private readonly RuleOperator _operator;
        private readonly bool _hasProblems;
        private readonly bool _hasLocalParams;
        private readonly bool _sharesGlobalsScope;
        private readonly bool _isPerformanceMode;
        private readonly ParamsProgram? _locals;
        private readonly Func<ExpressionScope>? _outer;
        private readonly RuleProgram[] _children;
        private readonly string? _guardText;
        private readonly string? _conditionText;
        private volatile ExpressionScope? _scope;
        private volatile Func<object?[], bool>? _guardCompiled;
        private volatile Func<object?[], bool>? _conditionCompiled;
        private volatile bool _guardMayMutate;
        private volatile bool _conditionMayMutate;
        private volatile Func<object?[], bool>? _guardPureGuard;
        private volatile Func<object?[], bool>? _conditionPureGuard;
        private volatile Template? _message;
        private volatile bool _messageMayMutate;
        private volatile LateExpression? _output;
        private volatile bool _outputMayMutate;
        private volatile LateExpression? _onSuccessOutput;
        private volatile LateExpression? _onFailureOutput;
        private volatile LateExpression[]? _onSuccessAdditional;
        private volatile LateExpression[]? _onFailureAdditional;

        public RuleProgram(WorkflowPlan plan, PlanBuilder builder, RuleNode node, ExpressionScope? fixedOuter, Func<ExpressionScope>? outer,
            IExpressionLanguage outerLanguage, bool parentSharesGlobalsScope)
        {
            _plan = plan;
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
            _sharesGlobalsScope = parentSharesGlobalsScope && !_hasProblems && !_hasLocalParams && ReferenceEquals(ruleLang, outerLanguage);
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
                    _children[i] = new RuleProgram(plan, builder, node.Children[i], childFixedOuter, scopeProvider, ruleLang, _sharesGlobalsScope);
                }
            }
        }

        public RuleNode Node { get; }
        internal bool SharesGlobalsScope => _sharesGlobalsScope;
        internal bool IsLeaf => _operator == RuleOperator.None;
        internal string? GuardText => _guardText;
        internal string? ConditionText => _conditionText;
        internal RuleProgram[] Children => _children;

        /// <summary>The names the rule can see.</summary>
        public ExpressionScope Scope => _scope ?? ResolveScope();

        internal void PopulateOutput(RuleResult result) => AddMessageAndOutput(result);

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
                    bool passed;
                    var condGuard = _conditionPureGuard;
                    if (_conditionMayMutate || (condGuard != null && !condGuard(frame)))
                    {
                        try
                        {
                            passed = condition(frame);
                        }
                        finally
                        {
                            _plan.InvalidateCse(frame);
                        }
                    }
                    else
                    {
                        passed = condition(frame);
                    }

                    result = new RuleResult(this, passed ? RuleStatus.Passed : RuleStatus.Failed, frame, null, null);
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
            var text = _conditionText ?? "";
            if (!_plan.HasCse)
            {
                return _conditionCompiled = scope.Conditions.Get(scope, text);
            }

            if (_sharesGlobalsScope && _plan.TryCompileCseCondition(scope, text, out var cseCompiled, out var isPure, out var pureGuard))
            {
                _conditionMayMutate = !isPure;
                _conditionPureGuard = pureGuard;
                return _conditionCompiled = cseCompiled;
            }

            var body = scope.Parse(text, typeof(bool));
            var pure = CseAnalyzer.IsProvablyPure(body, scope.Slots, out var unsealedSources);
            _conditionMayMutate = !pure;
            _conditionPureGuard = pure && unsealedSources != null ? CseAnalyzer.CompileExactTypeGuard(scope, unsealedSources) : null;
            return _conditionCompiled = scope.CompileExpression<bool>(body);
        }

        private Func<object?[], bool> CompileGuard()
        {
            var scope = Scope;
            var text = _guardText ?? "";
            if (!_plan.HasCse)
            {
                return _guardCompiled = scope.Conditions.Get(scope, text);
            }

            if (_sharesGlobalsScope && _plan.TryCompileCseCondition(scope, text, out var cseCompiled, out var isPure, out var pureGuard))
            {
                _guardMayMutate = !isPure;
                _guardPureGuard = pureGuard;
                return _guardCompiled = cseCompiled;
            }

            var body = scope.Parse(text, typeof(bool));
            var pure = CseAnalyzer.IsProvablyPure(body, scope.Slots, out var unsealedSources);
            _guardMayMutate = !pure;
            _guardPureGuard = pure && unsealedSources != null ? CseAnalyzer.CompileExactTypeGuard(scope, unsealedSources) : null;
            return _guardCompiled = scope.CompileExpression<bool>(body);
        }

        /// <summary>Returns the rule's result if the guard, or a local param it needs, ends the evaluation, else null.</summary>
        private RuleResult? CheckGuard(object?[] frame, CancellationToken cancellationToken)
        {
            if (_hasLocalParams && RunLocals(frame, true) is { } fault) return fault;
            try
            {
                var guard = _guardCompiled ?? CompileGuard();
                bool applies;
                var pureGuard = _guardPureGuard;
                if (_guardMayMutate || (pureGuard != null && !pureGuard(frame)))
                {
                    try
                    {
                        applies = guard(frame);
                    }
                    finally
                    {
                        _plan.InvalidateCse(frame);
                    }
                }
                else
                {
                    applies = guard(frame);
                }

                return applies ? null : Result(RuleStatus.Skipped, frame);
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
            var locals = _locals!;
            var checkInvalidate = _plan.HasCse;
            try
            {
                if (forGuard) locals.RunForGuard(frame);
                else locals.Run(frame);
                return null;
            }
            catch (RuleExpressionException ex)
            {
                return CompileFault(frame, ex);
            }
            catch (Exception ex)
            {
                return Fault(frame, locals.Explain(frame, ex, forGuard).ToException($"Error while executing scoped params for rule `{_rule.RuleName}`", _rule.RuleName));
            }
            finally
            {
                if (checkInvalidate && (forGuard ? locals.GuardParamsMayMutate : locals.RestParamsMayMutate))
                {
                    _plan.InvalidateCse(frame);
                }
            }
        }

        private void AddMessageAndOutput(RuleResult result)
        {
            // The application may still change these two properties of its rule, so what is kept is only used for the same text.
            var message = _rule.Message;
            var output = _rule.Output;
            var scope = _scope ?? ResolveScope();
            var invalidate = false;
            try
            {
                if (message != null)
                {
                    var template = _message;
                    if (template == null || !ReferenceEquals(template.Text, message))
                    {
                        template = scope.GetTemplate(message);
                        if (_plan.HasCse) _messageMayMutate = TemplateMayMutate(scope, template);
                        _message = template;
                    }

                    if (_messageMayMutate) invalidate = true;
                    result.Message = template.Format(scope, result.Frame);
                }

                if (output != null)
                {
                    var expression = _output;
                    if (expression == null || !ReferenceEquals(expression.Text, output))
                    {
                        if (string.IsNullOrWhiteSpace(output)) return;
                        expression = new LateExpression(output);
                        if (_plan.HasCse) _outputMayMutate = ExpressionMayMutate(scope, output);
                        _output = expression;
                    }

                    if (_outputMayMutate) invalidate = true;
                    result.Output = expression.Evaluate(scope, result.Frame, explain: Node.Row == null);
                }
            }
            catch (Exception ex)
            {
                var cause = ErrorCause.Of(ex);
                result.OutputException = FindFailedCell(result.Frame, true, cause.Error) ??
                    cause.ToException($"Error in the message or output of rule `{_rule.RuleName}`", _rule.RuleName);
            }
            finally
            {
                if (invalidate) _plan.InvalidateCse(result.Frame);
            }
        }

        private static bool ExpressionMayMutate(ExpressionScope scope, string text)
        {
            if (scope.HasUntypedSlots) return true;
            try
            {
                return !CseAnalyzer.IsProvablyPure(scope.Parse(text, null), scope.Slots);
            }
            catch (RuleExpressionException)
            {
                return true;
            }
        }

        private static bool TemplateMayMutate(ExpressionScope scope, Template template)
        {
            foreach (var expr in template.Expressions)
            {
                if (ExpressionMayMutate(scope, expr)) return true;
            }

            return false;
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
            List<RuleException>? list = errors;
            Validate(ref list, invalidInputs);
        }

        public void Validate(ref List<RuleException>? errors, ICollection<int>? invalidInputs = null)
        {
            if (_hasProblems)
            {
                (errors ??= new List<RuleException>()).Add(InvalidDefinition());
                return;
            }

            List<RuleException>? localErrors = errors;
            void Add(RuleExpressionException ex) => (localErrors ??= new List<RuleException>()).Add(CompileError(ex));

            try
            {
                _locals?.Compile();
                if (_guardText != null && _guardCompiled == null) CompileGuard();
                if (_operator == RuleOperator.None && _conditionCompiled == null) CompileCondition();
            }
            catch (RuleExpressionException ex)
            {
                if (Node.Row == null) Add(ex);
                else AddCellErrors(localErrors ??= new List<RuleException>(), ex, false, invalidInputs);
                errors = localErrors;
                return;
            }

            foreach (var child in _children) child.Validate(ref localErrors);

            var scope = Scope;
            if (scope.HasUntypedSlots)
            {
                errors = localErrors;
                return; // only an execution can tell the types action expressions will see
            }

            if (_rule.Message != null)
            {
                foreach (var expression in scope.GetTemplate(_rule.Message).Expressions) Check(expression);
            }

            if (!string.IsNullOrWhiteSpace(_rule.Output))
            {
                if (Node.Row == null) Check(_rule.Output!);
                else if (scope.Check<object?>(_rule.Output!) is { } error) AddCellErrors(localErrors ??= new List<RuleException>(), error, true, null);
            }

            CheckActions(ref localErrors, action => new ActionValidationContext(action.Arguments, scope, Add));
            errors = localErrors;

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
            List<RuleException>? list = errors;
            CheckActions(ref list, createContext);
        }

        private void CheckActions(ref List<RuleException>? errors, Func<ActionNode, ActionValidationContext> createContext)
        {
            CheckAction(Node.OnSuccess, ref errors, createContext);
            CheckAction(Node.OnFailure, ref errors, createContext);
        }

        private void CheckAction(ActionNode? action, ref List<RuleException>? errors, Func<ActionNode, ActionValidationContext> createContext)
        {
            if (action == null) return;
            try
            {
                action.Action.Validate(createContext(action));
            }
            catch (Exception ex)
            {
                (errors ??= new List<RuleException>()).Add(new RuleException(
                    $"Error in action `{action.Arguments.ActionName}` of rule `{_rule.RuleName}` - {ex.Message}",
                    _rule.RuleName, null, ex));
            }
        }

        private RuleResult EvaluateChildren(object?[] frame, CancellationToken cancellationToken)
        {
            var isAnd = _operator == RuleOperator.And;
            var children = _children;
            if (children.Length == 0)
            {
                return new RuleResult(this, RuleStatus.Failed, frame, null, Array.Empty<RuleResult>());
            }

            if (!_isPerformanceMode || children.Length == 1)
            {
                var passed = isAnd;
                var results = new RuleResult[children.Length];
                for (var i = 0; i < children.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = results[i] = children[i].Evaluate(frame, cancellationToken);
                    passed = isAnd ? passed && result.IsSuccess : passed || result.IsSuccess;
                }

                return new RuleResult(this, passed ? RuleStatus.Passed : RuleStatus.Failed, frame, null, results);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var first = children[0].Evaluate(frame, cancellationToken);
            var passedFast = first.IsSuccess;
            if (passedFast != isAnd)
            {
                return new RuleResult(this, passedFast ? RuleStatus.Passed : RuleStatus.Failed, frame, null, new[] { first });
            }

            var rented = ArrayPool<RuleResult>.Shared.Rent(children.Length);
            var count = 0;
            try
            {
                rented[count++] = first;
                for (var i = 1; i < children.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = rented[count++] = children[i].Evaluate(frame, cancellationToken);
                    passedFast = isAnd ? passedFast && result.IsSuccess : passedFast || result.IsSuccess;
                    if (passedFast != isAnd) break;
                }

                var exact = new RuleResult[count];
                Array.Copy(rented, 0, exact, 0, count);
                return new RuleResult(this, passedFast ? RuleStatus.Passed : RuleStatus.Failed, frame, null, exact);
            }
            finally
            {
                Array.Clear(rented, 0, count);
                ArrayPool<RuleResult>.Shared.Return(rented);
            }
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

    /// <summary>Per-execution lazy cache helpers for provably-pure shared conditions and subexpressions.</summary>
    internal static class CseRuntime
    {
        private static readonly object NullSentinel = new object();
        private static readonly object BoxedTrue = true;
        private static readonly object BoxedFalse = false;

        internal static readonly MethodInfo IsExactTypeOrNullMethod =
            typeof(CseRuntime).GetMethod(nameof(IsExactTypeOrNull), BindingFlags.NonPublic | BindingFlags.Static)!;

        internal static readonly MethodInfo GetOrComputeSingleMethod =
            typeof(CseRuntime).GetMethod(nameof(GetOrComputeSingle), BindingFlags.NonPublic | BindingFlags.Static)!;

        internal static readonly MethodInfo GetOrComputeSingleGuardedMethod =
            typeof(CseRuntime).GetMethod(nameof(GetOrComputeSingleGuarded), BindingFlags.NonPublic | BindingFlags.Static)!;

        internal static readonly MethodInfo GetOrComputeMultiMethod =
            typeof(CseRuntime).GetMethod(nameof(GetOrComputeMulti), BindingFlags.NonPublic | BindingFlags.Static)!;

        internal static readonly MethodInfo GetOrComputeMultiGuardedMethod =
            typeof(CseRuntime).GetMethod(nameof(GetOrComputeMultiGuarded), BindingFlags.NonPublic | BindingFlags.Static)!;

        internal static bool IsExactTypeOrNull(object? value, Type expectedType) =>
            value == null || ReferenceEquals(value.GetType(), expectedType);

        internal static bool GetOrComputeBool(object?[] frame, int slot, Func<object?[], bool> compute)
        {
            var cached = frame[slot];
            if (cached != null)
            {
                if (cached is CseFault fault) fault.Rethrow();
                return ReferenceEquals(cached, BoxedTrue);
            }

            try
            {
                var value = compute(frame);
                frame[slot] = value ? BoxedTrue : BoxedFalse;
                return value;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                frame[slot] = new CseFault(ex);
                throw;
            }
        }

        internal static bool GetOrComputeBoolGuarded(object?[] frame, int slot, int clearStart, int clearCount,
            Func<object?[], bool> guard, Func<object?[], bool> compute)
        {
            var cached = frame[slot];
            if (cached != null)
            {
                if (cached is CseFault fault) fault.Rethrow();
                return ReferenceEquals(cached, BoxedTrue);
            }

            if (!guard(frame))
            {
                try
                {
                    return compute(frame);
                }
                finally
                {
                    if (clearCount > 0) Array.Clear(frame, clearStart, clearCount);
                }
            }

            try
            {
                var value = compute(frame);
                frame[slot] = value ? BoxedTrue : BoxedFalse;
                return value;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                frame[slot] = new CseFault(ex);
                throw;
            }
        }

        internal static T GetOrComputeSingle<T>(object?[] frame, int dataSlot, Func<object?[], T> compute)
        {
            var cached = frame[dataSlot];
            if (cached != null)
            {
                if (cached is CseFault fault) fault.Rethrow();
                return ReferenceEquals(cached, NullSentinel) ? default! : (T)cached;
            }

            try
            {
                var value = compute(frame);
                frame[dataSlot] = BoxValue(value);
                return value;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                frame[dataSlot] = new CseFault(ex);
                throw;
            }
        }

        internal static T GetOrComputeSingleGuarded<T>(object?[] frame, int dataSlot, int clearStart, int clearCount,
            Func<object?[], bool> guard, Func<object?[], T> compute)
        {
            var cached = frame[dataSlot];
            if (cached != null)
            {
                if (cached is CseFault fault) fault.Rethrow();
                return ReferenceEquals(cached, NullSentinel) ? default! : (T)cached;
            }

            if (!guard(frame))
            {
                try
                {
                    return compute(frame);
                }
                finally
                {
                    if (clearCount > 0) Array.Clear(frame, clearStart, clearCount);
                }
            }

            try
            {
                var value = compute(frame);
                frame[dataSlot] = BoxValue(value);
                return value;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                frame[dataSlot] = new CseFault(ex);
                throw;
            }
        }

        internal static T GetOrComputeMulti<T>(object?[] frame, int dataSlot, int index, int count, Func<object?[], T> compute)
        {
            var table = (object?[]?)frame[dataSlot];
            if (table != null)
            {
                var cached = table[index];
                if (cached != null)
                {
                    if (cached is CseFault fault) fault.Rethrow();
                    return ReferenceEquals(cached, NullSentinel) ? default! : (T)cached;
                }
            }

            try
            {
                var value = compute(frame);
                if (table == null) frame[dataSlot] = table = new object?[count];
                table[index] = BoxValue(value);
                return value;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                if (table == null) frame[dataSlot] = table = new object?[count];
                table[index] = new CseFault(ex);
                throw;
            }
        }

        internal static T GetOrComputeMultiGuarded<T>(object?[] frame, int dataSlot, int index, int count, int clearStart, int clearCount,
            Func<object?[], bool> guard, Func<object?[], T> compute)
        {
            var table = (object?[]?)frame[dataSlot];
            if (table != null)
            {
                var cached = table[index];
                if (cached != null)
                {
                    if (cached is CseFault fault) fault.Rethrow();
                    return ReferenceEquals(cached, NullSentinel) ? default! : (T)cached;
                }
            }

            if (!guard(frame))
            {
                try
                {
                    return compute(frame);
                }
                finally
                {
                    if (clearCount > 0) Array.Clear(frame, clearStart, clearCount);
                }
            }

            try
            {
                var value = compute(frame);
                if (table == null) frame[dataSlot] = table = new object?[count];
                table[index] = BoxValue(value);
                return value;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                if (table == null) frame[dataSlot] = table = new object?[count];
                table[index] = new CseFault(ex);
                throw;
            }
        }

        private static object BoxValue<T>(T value)
        {
            if (typeof(T) == typeof(bool)) return (bool)(object)value! ? BoxedTrue : BoxedFalse;
            return (object?)value ?? NullSentinel;
        }

        private sealed class CseFault
        {
            private readonly ExceptionDispatchInfo _edi;
            public CseFault(Exception ex) => _edi = ExceptionDispatchInfo.Capture(ex);
            public void Rethrow() => _edi.Throw();
        }
    }

    /// <summary>Caches a provably-pure condition or guard shared verbatim by two or more rules in the same scope.</summary>
    internal sealed class SharedConditionEntry
    {
        private readonly object _lock = new object();
        private readonly int _slot;
        private volatile Func<object?[], bool>? _compiled;
        private volatile bool _isPure;
        private volatile RuleExpressionException? _error;

        public SharedConditionEntry(int slot) => _slot = slot;

        public Func<object?[], bool> GetOrCompile(ExpressionScope scope, string text, int clearStart, int clearCount,
            Func<object?[], bool>? precompiled, out bool isPure)
        {
            var compiled = _compiled;
            if (compiled != null)
            {
                isPure = _isPure;
                return compiled;
            }

            var error = _error;
            if (error != null) throw new RuleExpressionException(text, error.InnerException!);

            lock (_lock)
            {
                compiled = _compiled;
                if (compiled != null)
                {
                    isPure = _isPure;
                    return compiled;
                }

                error = _error;
                if (error != null) throw new RuleExpressionException(text, error.InnerException!);

                Expression body;
                try
                {
                    body = scope.Parse(text, typeof(bool));
                }
                catch (RuleExpressionException ex)
                {
                    _error = ex;
                    throw;
                }

                var raw = precompiled ?? scope.CompileExpression<bool>(body);
                var pure = CseAnalyzer.IsProvablyPure(body, scope.Slots, out var unsealedSources);
                if (pure)
                {
                    var slot = _slot;
                    if (unsealedSources != null)
                    {
                        var guard = CseAnalyzer.CompileExactTypeGuard(scope, unsealedSources);
                        compiled = frame => CseRuntime.GetOrComputeBoolGuarded(frame, slot, clearStart, clearCount, guard, raw);
                    }
                    else
                    {
                        compiled = frame => CseRuntime.GetOrComputeBool(frame, slot, raw);
                    }
                }
                else
                {
                    compiled = raw;
                }

                _isPure = pure;
                isPure = pure;
                return _compiled = compiled;
            }
        }
    }

    /// <summary>
    /// Identifies provably-pure, lambda-free LINQ aggregate subexpressions shared across multiple rules in the same
    /// workflow scope and rewrites them to evaluate at most once per execution via lazy CSE frame slots.
    /// </summary>
    internal sealed class SubexpressionCsePlan
    {
        private const int MaxSubexprCse = 32;
        private const int MinTextsPerThread = 8;
        private const int MaxThreads = 8;

        private static readonly MethodInfo CompileTypedSubexprMethod =
            typeof(SubexpressionCsePlan).GetMethod(nameof(CompileTypedSubexpr), BindingFlags.NonPublic | BindingFlags.Static)!;

        private readonly object _initLock = new object();
        private readonly string[] _candidateTexts;
        private readonly HashSet<string> _candidateTextSet;
        private readonly int _selfSlot;
        private readonly int _dataSlot;
        private readonly int _clearStart;
        private readonly int _clearCount;
        private volatile bool _initialized;
        private Dictionary<string, (Func<object?[], bool> Compiled, Func<object?[], bool>? PureGuard)>? _rewritten;
        private ConcurrentDictionary<string, (Expression Body, bool IsPure, List<Expression>? UnsealedSources)>? _unrewrittenParsed;
        private ConcurrentDictionary<string, (Func<object?[], bool> Compiled, bool IsPure, Func<object?[], bool>? PureGuard)>? _unrewrittenCompiled;

        public SubexpressionCsePlan(string[] candidateTexts, HashSet<string> candidateTextSet, int selfSlot, int dataSlot,
            int clearStart, int clearCount)
        {
            _candidateTexts = candidateTexts;
            _candidateTextSet = candidateTextSet;
            _selfSlot = selfSlot;
            _dataSlot = dataSlot;
            _clearStart = clearStart;
            _clearCount = clearCount;
        }

        public bool TryGetOrCompile(ExpressionScope scope, string text, out Func<object?[], bool>? compiled,
            out bool isPure, out Func<object?[], bool>? pureGuard)
        {
            if (!_candidateTextSet.Contains(text))
            {
                compiled = null;
                isPure = false;
                pureGuard = null;
                return false;
            }

            if (!_initialized) Initialize(scope);
            if (_rewritten != null && _rewritten.TryGetValue(text, out var rewritten))
            {
                // Only provably-pure rule expressions are rewritten; PureGuard checks any non-promoted unsealed sources.
                compiled = rewritten.Compiled;
                isPure = true;
                pureGuard = rewritten.PureGuard;
                return true;
            }

            if (_unrewrittenCompiled != null)
            {
                if (_unrewrittenCompiled.TryGetValue(text, out var existing))
                {
                    compiled = existing.Compiled;
                    isPure = existing.IsPure;
                    pureGuard = existing.PureGuard;
                    return true;
                }

                if (_unrewrittenParsed != null && _unrewrittenParsed.TryGetValue(text, out var entry))
                {
                    var res = _unrewrittenCompiled.GetOrAdd(text, _ =>
                    {
                        var fn = scope.CompileExpression<bool>(entry.Body);
                        var guard = entry.IsPure && entry.UnsealedSources != null
                            ? CseAnalyzer.CompileExactTypeGuard(scope, entry.UnsealedSources)
                            : null;
                        return (fn, entry.IsPure, guard);
                    });
                    _unrewrittenParsed.TryRemove(text, out _);
                    compiled = res.Compiled;
                    isPure = res.IsPure;
                    pureGuard = res.PureGuard;
                    return true;
                }

                if (_unrewrittenCompiled.TryGetValue(text, out existing))
                {
                    compiled = existing.Compiled;
                    isPure = existing.IsPure;
                    pureGuard = existing.PureGuard;
                    return true;
                }
            }

            compiled = null;
            isPure = false;
            pureGuard = null;
            return false;
        }

        private void Initialize(ExpressionScope scope)
        {
            lock (_initLock)
            {
                if (_initialized) return;

                var texts = _candidateTexts;
                var parsed = new Expression?[texts.Length];
                if (texts.Length < MinTextsPerThread * 2)
                {
                    for (var i = 0; i < texts.Length; i++) parsed[i] = TryParse(scope, texts[i]);
                }
                else
                {
                    var threads = Math.Min(MaxThreads, Math.Min(Environment.ProcessorCount, texts.Length / MinTextsPerThread));
                    Parallel.For(0, texts.Length, new ParallelOptions { MaxDegreeOfParallelism = threads },
                        i => parsed[i] = TryParse(scope, texts[i]));
                }

                var scopeParams = CseAnalyzer.CreateScopeParamSet(scope.Slots);
                var wholePure = new bool[parsed.Length];
                var wholeUnsealed = new List<Expression>?[parsed.Length];
                var counts = new Dictionary<StructuralExpressionKey, CandidateInfo>();
                var collector = new SubexpressionCollector(scopeParams, counts);
                for (var i = 0; i < parsed.Length; i++)
                {
                    var body = parsed[i];
                    if (body == null) continue;
                    // Only provably-pure rule expressions participate in subexpression CSE so an impure rule
                    // (e.g. b.Mutate() && b.Items.Sum(...) > 0) never reads a stale value after mutating in-place.
                    if (CseAnalyzer.IsProvablyPure(body, scopeParams, out var unsealed))
                    {
                        wholePure[i] = true;
                        wholeUnsealed[i] = unsealed;
                        collector.Visit(body);
                    }
                }

                // First filter to subexpressions occurring >= 2 times, then recount top-down so inner subexpressions
                // completely shadowed by a promoted outer subexpression do not consume CSE slots.
                HashSet<StructuralExpressionKey>? eligible = null;
                foreach (var pair in counts)
                {
                    if (pair.Value.Count < 2) continue;
                    eligible ??= new HashSet<StructuralExpressionKey>();
                    eligible.Add(pair.Key);
                }

                List<(StructuralExpressionKey Key, Expression Representative, List<Expression>? UnsealedSources)>? promoted = null;
                if (eligible != null)
                {
                    var effectiveCounts = new Dictionary<StructuralExpressionKey, int>();
                    var counter = new MaximalCounter(eligible, effectiveCounts);
                    for (var i = 0; i < parsed.Length; i++)
                    {
                        if (wholePure[i]) counter.Visit(parsed[i]!);
                    }

                    foreach (var pair in effectiveCounts)
                    {
                        if (pair.Value < 2) continue;
                        promoted ??= new List<(StructuralExpressionKey, Expression, List<Expression>?)>();
                        var info = counts[pair.Key];
                        promoted.Add((pair.Key, info.Representative, info.UnsealedSources));
                        if (promoted.Count >= MaxSubexprCse) break;
                    }
                }

                if (promoted != null && promoted.Count > 0)
                {
                    var origSlots = scope.Slots;
                    var cseSlots = new Slot[origSlots.Count + 1];
                    for (var i = 0; i < origSlots.Count; i++) cseSlots[i] = origSlots[i];
                    var selfSlot = new Slot("__cse_frame", typeof(object?[]), _selfSlot);
                    cseSlots[origSlots.Count] = selfSlot;

                    var replacements = new Dictionary<StructuralExpressionKey, Expression>(promoted.Count);
                    var single = promoted.Count == 1;
                    for (var k = 0; k < promoted.Count; k++)
                    {
                        var (key, representative, subUnsealed) = promoted[k];
                        var compiledDelegate = CompileSubexpression(scope, representative);
                        var exprType = representative.Type;
                        Expression call;
                        if (subUnsealed != null)
                        {
                            var guard = CseAnalyzer.CompileExactTypeGuard(scope, subUnsealed);
                            call = single
                                ? Expression.Call(
                                    CseRuntime.GetOrComputeSingleGuardedMethod.MakeGenericMethod(exprType),
                                    selfSlot.Parameter,
                                    Expression.Constant(_dataSlot),
                                    Expression.Constant(_clearStart),
                                    Expression.Constant(_clearCount),
                                    Expression.Constant(guard),
                                    Expression.Constant(compiledDelegate))
                                : Expression.Call(
                                    CseRuntime.GetOrComputeMultiGuardedMethod.MakeGenericMethod(exprType),
                                    selfSlot.Parameter,
                                    Expression.Constant(_dataSlot),
                                    Expression.Constant(k),
                                    Expression.Constant(promoted.Count),
                                    Expression.Constant(_clearStart),
                                    Expression.Constant(_clearCount),
                                    Expression.Constant(guard),
                                    Expression.Constant(compiledDelegate));
                        }
                        else
                        {
                            call = single
                                ? Expression.Call(
                                    CseRuntime.GetOrComputeSingleMethod.MakeGenericMethod(exprType),
                                    selfSlot.Parameter,
                                    Expression.Constant(_dataSlot),
                                    Expression.Constant(compiledDelegate))
                                : Expression.Call(
                                    CseRuntime.GetOrComputeMultiMethod.MakeGenericMethod(exprType),
                                    selfSlot.Parameter,
                                    Expression.Constant(_dataSlot),
                                    Expression.Constant(k),
                                    Expression.Constant(promoted.Count),
                                    Expression.Constant(compiledDelegate));
                        }

                        replacements[key] = call;
                    }

                    var toCompile = new List<(string Text, Expression Body, Func<object?[], bool>? PureGuard)>();
                    ConcurrentDictionary<string, (Expression Body, bool IsPure, List<Expression>? UnsealedSources)>? unrewrittenMap = null;
                    for (var i = 0; i < parsed.Length; i++)
                    {
                        var body = parsed[i];
                        if (body == null) continue;
                        if (wholePure[i])
                        {
                            var rewriter = new SubexpressionRewriter(replacements);
                            var rewrittenBody = rewriter.Visit(body)!;
                            if (rewriter.ReplacedCount > 0)
                            {
                                // Guard any unsealed collection source still enumerated outside promoted subexpressions in this rule.
                                Func<object?[], bool>? extraGuard = null;
                                if (wholeUnsealed[i] != null)
                                {
                                    var remaining = CseAnalyzer.FindUnsealedEnumerableSources(rewrittenBody);
                                    if (remaining != null) extraGuard = CseAnalyzer.CompileExactTypeGuard(scope, remaining);
                                }

                                toCompile.Add((texts[i], rewrittenBody, extraGuard));
                                continue;
                            }
                        }

                        unrewrittenMap ??= new ConcurrentDictionary<string, (Expression Body, bool IsPure, List<Expression>? UnsealedSources)>(StringComparer.Ordinal);
                        unrewrittenMap[texts[i]] = (body, wholePure[i], wholeUnsealed[i]);
                    }

                    var compiledArr = new Func<object?[], bool>[toCompile.Count];
                    if (toCompile.Count < MinTextsPerThread * 2)
                    {
                        for (var i = 0; i < toCompile.Count; i++) compiledArr[i] = CompileRewritten(toCompile[i].Body, cseSlots, scope);
                    }
                    else
                    {
                        var threads = Math.Min(MaxThreads, Math.Min(Environment.ProcessorCount, toCompile.Count / MinTextsPerThread));
                        Parallel.For(0, toCompile.Count, new ParallelOptions { MaxDegreeOfParallelism = threads },
                            i => compiledArr[i] = CompileRewritten(toCompile[i].Body, cseSlots, scope));
                    }

                    var rewrittenMap = new Dictionary<string, (Func<object?[], bool> Compiled, Func<object?[], bool>? PureGuard)>(toCompile.Count, StringComparer.Ordinal);
                    for (var i = 0; i < toCompile.Count; i++) rewrittenMap[toCompile[i].Text] = (compiledArr[i], toCompile[i].PureGuard);

                    _rewritten = rewrittenMap;
                    if (unrewrittenMap != null)
                    {
                        _unrewrittenParsed = unrewrittenMap;
                        _unrewrittenCompiled = new ConcurrentDictionary<string, (Func<object?[], bool> Compiled, bool IsPure, Func<object?[], bool>? PureGuard)>(StringComparer.Ordinal);
                    }
                }
                else
                {
                    var unrewrittenMap = new ConcurrentDictionary<string, (Expression Body, bool IsPure, List<Expression>? UnsealedSources)>(StringComparer.Ordinal);
                    for (var i = 0; i < parsed.Length; i++)
                    {
                        if (parsed[i] != null) unrewrittenMap[texts[i]] = (parsed[i]!, wholePure[i], wholeUnsealed[i]);
                    }

                    if (!unrewrittenMap.IsEmpty)
                    {
                        _unrewrittenParsed = unrewrittenMap;
                        _unrewrittenCompiled = new ConcurrentDictionary<string, (Func<object?[], bool> Compiled, bool IsPure, Func<object?[], bool>? PureGuard)>(StringComparer.Ordinal);
                    }
                }

                _initialized = true;
            }
        }

        private static Expression? TryParse(ExpressionScope scope, string text)
        {
            try
            {
                return scope.Parse(text, typeof(bool));
            }
            catch (RuleExpressionException)
            {
                // Broken rules fail lazily only if/when actually evaluated or validated.
                return null;
            }
        }

        private static Func<object?[], bool> CompileRewritten(Expression rewrittenBody, Slot[] cseSlots, ExpressionScope scope)
        {
#if !NETSTANDARD2_0
            return FrameLambda.Compile<bool>(rewrittenBody, cseSlots, RuleEngineOptions.DefaultCompiler, scope.Conditions.Shapes);
#else
            return FrameLambda.Compile<bool>(rewrittenBody, cseSlots, RuleEngineOptions.DefaultCompiler);
#endif
        }

        private static Delegate CompileSubexpression(ExpressionScope scope, Expression body) =>
            (Delegate)CompileTypedSubexprMethod.MakeGenericMethod(body.Type).Invoke(null, new object[] { scope, body })!;

        private static Func<object?[], T> CompileTypedSubexpr<T>(ExpressionScope scope, Expression body) =>
            scope.CompileExpression<T>(body);

        private sealed class CandidateInfo
        {
            public CandidateInfo(Expression representative, List<Expression>? unsealedSources)
            {
                Representative = representative;
                UnsealedSources = unsealedSources;
            }

            public Expression Representative { get; }
            public List<Expression>? UnsealedSources { get; }
            public int Count;
        }

        private sealed class SubexpressionCollector : ExpressionVisitor
        {
            private readonly HashSet<ParameterExpression> _scopeParams;
            private readonly Dictionary<StructuralExpressionKey, CandidateInfo> _counts;

            public SubexpressionCollector(HashSet<ParameterExpression> scopeParams, Dictionary<StructuralExpressionKey, CandidateInfo> counts)
            {
                _scopeParams = scopeParams;
                _counts = counts;
            }

            protected override Expression VisitUnary(UnaryExpression node) =>
                node.NodeType == ExpressionType.Quote ? node : base.VisitUnary(node);

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (CseAnalyzer.IsTerminalEnumerableCall(node) && CseAnalyzer.IsProvablyPure(node, _scopeParams, out var unsealed))
                {
                    var key = new StructuralExpressionKey(node);
                    if (!_counts.TryGetValue(key, out var info))
                    {
                        info = new CandidateInfo(node, unsealed);
                        _counts[key] = info;
                    }

                    info.Count++;
                }

                return base.VisitMethodCall(node);
            }
        }

        private sealed class MaximalCounter : ExpressionVisitor
        {
            private readonly HashSet<StructuralExpressionKey> _eligible;
            private readonly Dictionary<StructuralExpressionKey, int> _effectiveCounts;

            public MaximalCounter(HashSet<StructuralExpressionKey> eligible, Dictionary<StructuralExpressionKey, int> effectiveCounts)
            {
                _eligible = eligible;
                _effectiveCounts = effectiveCounts;
            }

            protected override Expression VisitUnary(UnaryExpression node) =>
                node.NodeType == ExpressionType.Quote ? node : base.VisitUnary(node);

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (CseAnalyzer.IsTerminalEnumerableCall(node))
                {
                    var key = new StructuralExpressionKey(node);
                    if (_eligible.Contains(key))
                    {
                        _effectiveCounts[key] = _effectiveCounts.TryGetValue(key, out var c) ? c + 1 : 1;
                        return node;
                    }
                }

                return base.VisitMethodCall(node);
            }
        }

        private sealed class SubexpressionRewriter : ExpressionVisitor
        {
            private readonly Dictionary<StructuralExpressionKey, Expression> _replacements;

            public SubexpressionRewriter(Dictionary<StructuralExpressionKey, Expression> replacements) => _replacements = replacements;

            public int ReplacedCount { get; private set; }

            protected override Expression VisitUnary(UnaryExpression node) =>
                node.NodeType == ExpressionType.Quote ? node : base.VisitUnary(node);

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (CseAnalyzer.IsTerminalEnumerableCall(node))
                {
                    var key = new StructuralExpressionKey(node);
                    if (_replacements.TryGetValue(key, out var replacement))
                    {
                        ReplacedCount++;
                        return replacement;
                    }
                }

                return base.VisitMethodCall(node);
            }
        }
    }

    /// <summary>Conservative purity checker and LINQ aggregate detector for workflow-level CSE.</summary>
    internal static class CseAnalyzer
    {
        private static readonly string[] LinqAggregateTokens =
        {
            ".Sum(", ".Count(", ".Any(", ".All(", ".Min(", ".Max(", ".Average(",
            ".First(", ".FirstOrDefault(", ".Last(", ".LastOrDefault(",
            ".Single(", ".SingleOrDefault(", ".LongCount(", ".Contains(",
            ".ElementAt(", ".ElementAtOrDefault(",
        };

        private static readonly HashSet<string> TerminalEnumerableMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "Sum", "Count", "LongCount", "Any", "All", "Min", "Max", "Average",
            "First", "FirstOrDefault", "Last", "LastOrDefault",
            "Single", "SingleOrDefault", "Contains", "ElementAt", "ElementAtOrDefault",
        };

        private static readonly HashSet<string> PureEnumerableMethods = new HashSet<string>(TerminalEnumerableMethods, StringComparer.Ordinal)
        {
            "Where", "Select", "Distinct", "Take", "Skip", "TakeWhile", "SkipWhile", "OfType", "Cast", "Reverse",
        };

        private static readonly HashSet<string> PureStringMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "Equals", "StartsWith", "EndsWith", "Contains", "IndexOf", "LastIndexOf",
            "ToLower", "ToLowerInvariant", "ToUpper", "ToUpperInvariant",
            "Trim", "TrimStart", "TrimEnd", "Substring", "IsNullOrEmpty", "IsNullOrWhiteSpace",
            "Compare", "CompareOrdinal",
        };

        private static readonly HashSet<string> PureMathMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "Abs", "Min", "Max", "Round", "Floor", "Ceiling", "Truncate", "Sign", "Clamp",
        };

        public static bool ContainsLinqAggregateToken(string text)
        {
            if (text.IndexOf('(') < 0 || text.IndexOf('.') < 0) return false;
            var tokens = LinqAggregateTokens;
            for (var i = 0; i < tokens.Length; i++)
            {
                if (text.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }

            return false;
        }

        public static bool IsTerminalEnumerableCall(MethodCallExpression node) =>
            node.Method.DeclaringType == typeof(Enumerable) &&
            TerminalEnumerableMethods.Contains(node.Method.Name) &&
            node.Arguments.Count > 0 &&
            !typeof(IQueryable).IsAssignableFrom(node.Arguments[0].Type);

        public static HashSet<ParameterExpression> CreateScopeParamSet(IReadOnlyList<Slot> slots)
        {
            var set = new HashSet<ParameterExpression>();
            for (var i = 0; i < slots.Count; i++) set.Add(slots[i].Parameter);
            return set;
        }

        public static bool IsProvablyPure(Expression body, IReadOnlyList<Slot> slots) =>
            IsProvablyPure(body, CreateScopeParamSet(slots), out var unsealed) && unsealed == null;

        public static bool IsProvablyPure(Expression body, HashSet<ParameterExpression> scopeParams) =>
            IsProvablyPure(body, scopeParams, out var unsealed) && unsealed == null;

        public static bool IsProvablyPure(Expression body, IReadOnlyList<Slot> slots, out List<Expression>? unsealedSources) =>
            IsProvablyPure(body, CreateScopeParamSet(slots), out unsealedSources);

        public static bool IsProvablyPure(Expression body, HashSet<ParameterExpression> scopeParams, out List<Expression>? unsealedSources)
        {
            unsealedSources = null;
            if (!CheckPure(body, scopeParams, null, ref unsealedSources))
            {
                unsealedSources = null;
                return false;
            }

            return true;
        }

        public static Func<object?[], bool> CompileExactTypeGuard(ExpressionScope scope, List<Expression> unsealedSources)
        {
            var seen = new HashSet<StructuralExpressionKey>();
            Expression? combined = null;
            for (var i = 0; i < unsealedSources.Count; i++)
            {
                var src = unsealedSources[i];
                if (!seen.Add(new StructuralExpressionKey(src))) continue;
                var check = Expression.Call(
                    CseRuntime.IsExactTypeOrNullMethod,
                    Expression.Convert(src, typeof(object)),
                    Expression.Constant(src.Type, typeof(Type)));
                combined = combined == null ? (Expression)check : Expression.AndAlso(combined, check);
            }

            var compiled = scope.CompileExpression<bool>(combined!);
            return frame =>
            {
                try
                {
                    return compiled(frame);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    // E.g. short-circuited null dereference or out-of-range index; bypass CSE cache so the real expression runs normally.
                    return false;
                }
            };
        }

        public static List<Expression>? FindUnsealedEnumerableSources(Expression body)
        {
            var collector = new UnsealedSourceCollector();
            collector.Visit(body);
            return collector.Sources;
        }

        private sealed class UnsealedSourceCollector : ExpressionVisitor
        {
            public List<Expression>? Sources;

            protected override Expression VisitMethodCall(MethodCallExpression node)
            {
                if (node.Method.DeclaringType == typeof(Enumerable) && node.Arguments.Count > 0)
                {
                    var src = node.Arguments[0];
                    if (src.Type.IsGenericType && IsConcreteUnsealedBclCollection(src.Type.GetGenericTypeDefinition()))
                    {
                        Sources ??= new List<Expression>();
                        Sources.Add(src);
                    }
                }

                return base.VisitMethodCall(node);
            }
        }

        private static bool CheckPure(Expression? node, HashSet<ParameterExpression> scopeParams, List<ParameterExpression>? bound,
            ref List<Expression>? unsealedSources)
        {
            if (node == null) return false;
            switch (node)
            {
                case ConstantExpression _:
                case DefaultExpression _:
                    return true;

                case ParameterExpression p:
                    if (FrameLambda.IsMutableValueType(p.Type)) return false;
                    if (bound != null && bound.Contains(p)) return true;
                    return scopeParams.Contains(p);

                case MemberExpression m:
                    if (m.Expression == null)
                    {
                        // Only constant/readonly static fields (e.g. string.Empty, decimal.Zero, DateTime.MinValue); never DateTime.Now etc.
                        return m.Member is FieldInfo fi && (fi.IsInitOnly || fi.IsLiteral);
                    }

                    if (FrameLambda.IsMutableValueType(m.Expression.Type) || IsImpureOwnerType(m.Expression.Type)) return false;
                    if (m.Member is PropertyInfo pi && !IsPureInstanceProperty(pi, m.Expression.Type)) return false;
                    return CheckPure(m.Expression, scopeParams, bound, ref unsealedSources);

                case UnaryExpression u:
                    if (!IsPureUnary(u.NodeType)) return false;
                    if (u.Method != null && !IsPureBclType(u.Method.DeclaringType)) return false;
                    return CheckPure(u.Operand, scopeParams, bound, ref unsealedSources);

                case BinaryExpression b:
                    if (!IsPureBinary(b.NodeType)) return false;
                    if (b.Method != null && !IsPureBclType(b.Method.DeclaringType)) return false;
                    if (b.Conversion != null && !CheckPure(b.Conversion, scopeParams, bound, ref unsealedSources)) return false;
                    return CheckPure(b.Left, scopeParams, bound, ref unsealedSources) &&
                           CheckPure(b.Right, scopeParams, bound, ref unsealedSources);

                case ConditionalExpression c:
                    return CheckPure(c.Test, scopeParams, bound, ref unsealedSources) &&
                           CheckPure(c.IfTrue, scopeParams, bound, ref unsealedSources) &&
                           CheckPure(c.IfFalse, scopeParams, bound, ref unsealedSources);

                case TypeBinaryExpression tb:
                    return CheckPure(tb.Expression, scopeParams, bound, ref unsealedSources);

                case IndexExpression idx:
                    if (idx.Object == null || !IsPureIndexerOwner(idx.Object.Type)) return false;
                    if (!CheckPure(idx.Object, scopeParams, bound, ref unsealedSources)) return false;
                    for (var i = 0; i < idx.Arguments.Count; i++)
                    {
                        if (!CheckPure(idx.Arguments[i], scopeParams, bound, ref unsealedSources)) return false;
                    }

                    return true;

                case LambdaExpression lam:
                    bound ??= new List<ParameterExpression>();
                    var prevCount = bound.Count;
                    for (var i = 0; i < lam.Parameters.Count; i++)
                    {
                        if (FrameLambda.IsMutableValueType(lam.Parameters[i].Type))
                        {
                            bound.RemoveRange(prevCount, bound.Count - prevCount);
                            return false;
                        }

                        bound.Add(lam.Parameters[i]);
                    }

                    var ok = CheckPure(lam.Body, scopeParams, bound, ref unsealedSources);
                    bound.RemoveRange(prevCount, bound.Count - prevCount);
                    return ok;

                case MethodCallExpression mc:
                    if (!IsAllowedPureMethod(mc, bound, ref unsealedSources)) return false;
                    if (mc.Object != null && !CheckPure(mc.Object, scopeParams, bound, ref unsealedSources)) return false;
                    for (var i = 0; i < mc.Arguments.Count; i++)
                    {
                        if (!CheckPure(mc.Arguments[i], scopeParams, bound, ref unsealedSources)) return false;
                    }

                    return true;

                default:
                    return false;
            }
        }

        private static bool IsPureInstanceProperty(PropertyInfo prop, Type receiverType)
        {
            var getMethod = prop.GetMethod;
            if (getMethod == null) return false;

            // Auto-properties, records, and anonymous types have [CompilerGenerated] getters (no user code).
            // Guard against virtual overrides on non-sealed receivers.
            if (getMethod.IsDefined(typeof(CompilerGeneratedAttribute), false))
            {
                return !getMethod.IsVirtual || getMethod.IsFinal || receiverType.IsSealed;
            }

            var decl = prop.DeclaringType;
            if (decl == null) return false;

            // DynamicClass types generated by ExpandoAdapter / RowSchema expose pure backing-field getters.
            if (typeof(System.Linq.Dynamic.Core.DynamicClass).IsAssignableFrom(decl)) return true;

            if (decl == typeof(string)) return prop.Name == nameof(string.Length);
            if (decl == typeof(Array)) return prop.Name == nameof(Array.Length) || prop.Name == nameof(Array.LongLength);
            if (decl == typeof(DateTime) || decl == typeof(DateTimeOffset) || decl == typeof(TimeSpan) || decl == typeof(Guid))
            {
                return true;
            }

            if (decl.IsGenericType)
            {
                var def = decl.GetGenericTypeDefinition();
                if (def == typeof(Nullable<>)) return prop.Name == "HasValue" || prop.Name == "Value";
                if (def == typeof(KeyValuePair<,>)) return prop.Name == "Key" || prop.Name == "Value";
                if (decl.Namespace == "System" && decl.Name.StartsWith("Tuple`", StringComparison.Ordinal)) return true;
                if (prop.Name == "Count" && IsPureCountCollection(def)) return true;
            }

            return false;
        }

        private static bool IsPureCountCollection(Type genericDef) =>
            IsConcreteUnsealedBclCollection(genericDef);

        private static bool IsPureUnary(ExpressionType type)
        {
            switch (type)
            {
                case ExpressionType.Convert:
                case ExpressionType.ConvertChecked:
                case ExpressionType.Negate:
                case ExpressionType.NegateChecked:
                case ExpressionType.UnaryPlus:
                case ExpressionType.Not:
                case ExpressionType.ArrayLength:
                case ExpressionType.TypeAs:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsPureBinary(ExpressionType type)
        {
            switch (type)
            {
                case ExpressionType.Add:
                case ExpressionType.AddChecked:
                case ExpressionType.Subtract:
                case ExpressionType.SubtractChecked:
                case ExpressionType.Multiply:
                case ExpressionType.MultiplyChecked:
                case ExpressionType.Divide:
                case ExpressionType.Modulo:
                case ExpressionType.Equal:
                case ExpressionType.NotEqual:
                case ExpressionType.LessThan:
                case ExpressionType.LessThanOrEqual:
                case ExpressionType.GreaterThan:
                case ExpressionType.GreaterThanOrEqual:
                case ExpressionType.And:
                case ExpressionType.AndAlso:
                case ExpressionType.Or:
                case ExpressionType.OrElse:
                case ExpressionType.ExclusiveOr:
                case ExpressionType.LeftShift:
                case ExpressionType.RightShift:
                case ExpressionType.Coalesce:
                case ExpressionType.ArrayIndex:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsPureBclType(Type? type)
        {
            if (type == null) return false;
            var u = Nullable.GetUnderlyingType(type) ?? type;
            return u.IsPrimitive || u.IsEnum ||
                   u == typeof(decimal) || u == typeof(string) ||
                   u == typeof(DateTime) || u == typeof(DateTimeOffset) ||
                   u == typeof(TimeSpan) || u == typeof(Guid);
        }

        private static bool IsImpureOwnerType(Type type) =>
            typeof(IEnumerator).IsAssignableFrom(type) ||
            typeof(Random).IsAssignableFrom(type) ||
            typeof(System.Diagnostics.Stopwatch).IsAssignableFrom(type) ||
            typeof(ICustomAttributeProvider).IsAssignableFrom(type);

        private static bool IsPureIndexerOwner(Type type)
        {
            if (type == typeof(string) || type.IsArray) return true;
            return type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>);
        }

        private static bool IsAllowedPureMethod(MethodCallExpression mc, List<ParameterExpression>? bound,
            ref List<Expression>? unsealedSources)
        {
            var method = mc.Method;
            var decl = method.DeclaringType;
            if (decl == null) return false;

            if (decl == typeof(Enumerable))
            {
                if (!PureEnumerableMethods.Contains(method.Name) || mc.Arguments.Count == 0) return false;
                var parameters = method.GetParameters();
                for (var i = 1; i < parameters.Length; i++)
                {
                    var pType = parameters[i].ParameterType;
                    if (pType.IsGenericType && pType.GetGenericTypeDefinition() == typeof(IEqualityComparer<>)) return false;
                }

                if ((method.Name == "Distinct" || method.Name == "Contains") &&
                    (!method.IsGenericMethod || !IsPureBclType(method.GetGenericArguments()[0])))
                {
                    return false;
                }

                if ((method.Name == "Min" || method.Name == "Max") && !IsPureBclType(method.ReturnType))
                {
                    return false;
                }

                return CheckPureEnumerableSource(mc.Arguments[0], bound, ref unsealedSources);
            }

            if (decl == typeof(string)) return PureStringMethods.Contains(method.Name);
            if (decl == typeof(Math)) return PureMathMethods.Contains(method.Name);
            if (decl == typeof(ExpressionUtils)) return method.Name == nameof(ExpressionUtils.CheckContains);

            if (method.Name == "get_Item" && mc.Object != null && IsPureIndexerOwner(mc.Object.Type)) return true;
            if (method.Name == "Contains" && mc.Object != null && IsPureListContainsOwner(mc.Object.Type)) return true;

            if (IsPureBclType(decl) && (method.Name == "Equals" || method.Name == "Compare" || method.Name == "CompareTo")) return true;

            return false;
        }

        private static bool CheckPureEnumerableSource(Expression source, List<ParameterExpression>? bound,
            ref List<Expression>? unsealedSources)
        {
            var srcType = source.Type;
            if (typeof(IQueryable).IsAssignableFrom(srcType)) return false;

            // Pure Enumerable transform chain (e.g. list.Where(...).Select(...)): recursive CheckPure validates its inner source.
            if (source is MethodCallExpression inner &&
                inner.Method.DeclaringType == typeof(Enumerable) &&
                PureEnumerableMethods.Contains(inner.Method.Name))
            {
                return true;
            }

            // Sealed pure BCL sources cannot be subclassed with a custom GetEnumerator().
            if (srcType.IsArray || srcType == typeof(string) || IsImmutableArray(srcType)) return true;

            // Concrete unsealed BCL collections (e.g. List<T>): require a runtime exact-type guard to reject subclasses.
            if (srcType.IsGenericType && IsConcreteUnsealedBclCollection(srcType.GetGenericTypeDefinition()))
            {
                if (bound != null && bound.Count > 0 && UsesAnyBoundParam(source, bound)) return false;
                unsealedSources ??= new List<Expression>();
                unsealedSources.Add(source);
                return true;
            }

            return false;
        }

        private static bool IsImmutableArray(Type type) =>
            type.IsValueType && type.IsGenericType &&
            type.Namespace == "System.Collections.Immutable" &&
            type.Name == "ImmutableArray`1";

        private static bool IsConcreteUnsealedBclCollection(Type genericDef) =>
            genericDef == typeof(List<>) ||
            genericDef == typeof(HashSet<>) ||
            genericDef == typeof(Dictionary<,>) ||
            genericDef == typeof(Queue<>) ||
            genericDef == typeof(Stack<>) ||
            genericDef == typeof(LinkedList<>) ||
            genericDef == typeof(SortedSet<>) ||
            genericDef == typeof(SortedDictionary<,>) ||
            genericDef == typeof(SortedList<,>);

        private static bool UsesAnyBoundParam(Expression expr, List<ParameterExpression> bound)
        {
            var free = FrameLambda.FreeVariables.Of(expr).Free;
            for (var i = 0; i < bound.Count; i++)
            {
                if (free.Contains(bound[i])) return true;
            }

            return false;
        }

        private static bool IsPureListContainsOwner(Type type) =>
            type.IsGenericType &&
            type.GetGenericTypeDefinition() == typeof(List<>) &&
            IsPureBclType(type.GetGenericArguments()[0]);
    }

    /// <summary>Value-based structural key over pure expression subtrees, canonicalizing lambda parameter names.</summary>
    internal sealed class StructuralExpressionKey : IEquatable<StructuralExpressionKey>
    {
        private readonly Expression _expr;
        private readonly int _hash;

        public StructuralExpressionKey(Expression expr)
        {
            _expr = expr;
            _hash = ComputeHash(expr, null);
        }

        public override int GetHashCode() => _hash;
        public override bool Equals(object? obj) => obj is StructuralExpressionKey other && Equals(other);

        public bool Equals(StructuralExpressionKey? other) =>
            other != null && _hash == other._hash && StructurallyEqual(_expr, other._expr, null, null);

        private static int ComputeHash(Expression? expr, List<ParameterExpression>? bound)
        {
            if (expr == null) return 0;
            unchecked
            {
                var h = ((int)expr.NodeType * 397) ^ expr.Type.GetHashCode();
                switch (expr)
                {
                    case ConstantExpression c:
                        return (h * 397) ^ (c.Value?.GetHashCode() ?? 0);
                    case ParameterExpression p:
                        if (bound != null)
                        {
                            for (var i = bound.Count - 1; i >= 0; i--)
                            {
                                if (ReferenceEquals(bound[i], p)) return (h * 397) ^ (bound.Count - i);
                            }
                        }

                        return (h * 397) ^ RuntimeHelpers.GetHashCode(p);
                    case MemberExpression m:
                        h = (h * 397) ^ m.Member.GetHashCode();
                        return (h * 397) ^ ComputeHash(m.Expression, bound);
                    case UnaryExpression u:
                        h = (h * 397) ^ (u.Method?.GetHashCode() ?? 0);
                        h = (h * 397) ^ (u.IsLifted ? 1 : 0) ^ (u.IsLiftedToNull ? 2 : 0);
                        return (h * 397) ^ ComputeHash(u.Operand, bound);
                    case BinaryExpression b:
                        h = (h * 397) ^ (b.Method?.GetHashCode() ?? 0);
                        h = (h * 397) ^ (b.IsLifted ? 1 : 0) ^ (b.IsLiftedToNull ? 2 : 0);
                        h = (h * 397) ^ ComputeHash(b.Left, bound);
                        h = (h * 397) ^ ComputeHash(b.Right, bound);
                        return (h * 397) ^ ComputeHash(b.Conversion, bound);
                    case MethodCallExpression mc:
                        h = (h * 397) ^ mc.Method.GetHashCode();
                        h = (h * 397) ^ ComputeHash(mc.Object, bound);
                        for (var i = 0; i < mc.Arguments.Count; i++) h = (h * 397) ^ ComputeHash(mc.Arguments[i], bound);
                        return h;
                    case LambdaExpression lam:
                        bound ??= new List<ParameterExpression>();
                        var prev = bound.Count;
                        for (var i = 0; i < lam.Parameters.Count; i++)
                        {
                            h = (h * 397) ^ lam.Parameters[i].Type.GetHashCode();
                            bound.Add(lam.Parameters[i]);
                        }

                        h = (h * 397) ^ ComputeHash(lam.Body, bound);
                        bound.RemoveRange(prev, bound.Count - prev);
                        return h;
                    case ConditionalExpression cond:
                        h = (h * 397) ^ ComputeHash(cond.Test, bound);
                        h = (h * 397) ^ ComputeHash(cond.IfTrue, bound);
                        return (h * 397) ^ ComputeHash(cond.IfFalse, bound);
                    case TypeBinaryExpression tb:
                        h = (h * 397) ^ tb.TypeOperand.GetHashCode();
                        return (h * 397) ^ ComputeHash(tb.Expression, bound);
                    case IndexExpression idx:
                        h = (h * 397) ^ (idx.Indexer?.GetHashCode() ?? 0);
                        h = (h * 397) ^ ComputeHash(idx.Object, bound);
                        for (var i = 0; i < idx.Arguments.Count; i++) h = (h * 397) ^ ComputeHash(idx.Arguments[i], bound);
                        return h;
                    default:
                        return h;
                }
            }
        }

        private static bool StructurallyEqual(Expression? a, Expression? b, List<ParameterExpression>? boundA, List<ParameterExpression>? boundB)
        {
            if (a == null || b == null) return a == null && b == null;
            if (ReferenceEquals(a, b) && (boundA == null || boundA.Count == 0)) return true;
            if (a.NodeType != b.NodeType || a.Type != b.Type) return false;

            switch (a)
            {
                case ConstantExpression ca:
                    return Equals(ca.Value, ((ConstantExpression)b).Value);
                case DefaultExpression _:
                    return true;
                case ParameterExpression pa:
                    var pb = (ParameterExpression)b;
                    var idxA = FindBound(boundA, pa);
                    var idxB = FindBound(boundB, pb);
                    if (idxA >= 0 || idxB >= 0) return idxA == idxB;
                    return ReferenceEquals(pa, pb);
                case MemberExpression ma:
                    var mb = (MemberExpression)b;
                    return Equals(ma.Member, mb.Member) && StructurallyEqual(ma.Expression, mb.Expression, boundA, boundB);
                case UnaryExpression ua:
                    var ub = (UnaryExpression)b;
                    return Equals(ua.Method, ub.Method) && ua.IsLifted == ub.IsLifted && ua.IsLiftedToNull == ub.IsLiftedToNull &&
                           StructurallyEqual(ua.Operand, ub.Operand, boundA, boundB);
                case BinaryExpression ba:
                    var bb = (BinaryExpression)b;
                    return Equals(ba.Method, bb.Method) && ba.IsLifted == bb.IsLifted && ba.IsLiftedToNull == bb.IsLiftedToNull &&
                           StructurallyEqual(ba.Left, bb.Left, boundA, boundB) &&
                           StructurallyEqual(ba.Right, bb.Right, boundA, boundB) &&
                           StructurallyEqual(ba.Conversion, bb.Conversion, boundA, boundB);
                case MethodCallExpression mca:
                    var mcb = (MethodCallExpression)b;
                    if (!Equals(mca.Method, mcb.Method) || mca.Arguments.Count != mcb.Arguments.Count) return false;
                    if (!StructurallyEqual(mca.Object, mcb.Object, boundA, boundB)) return false;
                    for (var i = 0; i < mca.Arguments.Count; i++)
                    {
                        if (!StructurallyEqual(mca.Arguments[i], mcb.Arguments[i], boundA, boundB)) return false;
                    }

                    return true;
                case LambdaExpression la:
                    var lb = (LambdaExpression)b;
                    if (la.Parameters.Count != lb.Parameters.Count) return false;
                    boundA ??= new List<ParameterExpression>();
                    boundB ??= new List<ParameterExpression>();
                    var prev = boundA.Count;
                    for (var i = 0; i < la.Parameters.Count; i++)
                    {
                        if (la.Parameters[i].Type != lb.Parameters[i].Type)
                        {
                            boundA.RemoveRange(prev, boundA.Count - prev);
                            boundB.RemoveRange(prev, boundB.Count - prev);
                            return false;
                        }

                        boundA.Add(la.Parameters[i]);
                        boundB.Add(lb.Parameters[i]);
                    }

                    var eq = StructurallyEqual(la.Body, lb.Body, boundA, boundB);
                    boundA.RemoveRange(prev, boundA.Count - prev);
                    boundB.RemoveRange(prev, boundB.Count - prev);
                    return eq;
                case ConditionalExpression ca2:
                    var cb2 = (ConditionalExpression)b;
                    return StructurallyEqual(ca2.Test, cb2.Test, boundA, boundB) &&
                           StructurallyEqual(ca2.IfTrue, cb2.IfTrue, boundA, boundB) &&
                           StructurallyEqual(ca2.IfFalse, cb2.IfFalse, boundA, boundB);
                case TypeBinaryExpression tba:
                    var tbb = (TypeBinaryExpression)b;
                    return tba.TypeOperand == tbb.TypeOperand && StructurallyEqual(tba.Expression, tbb.Expression, boundA, boundB);
                case IndexExpression idxa:
                    var idxb = (IndexExpression)b;
                    if (!Equals(idxa.Indexer, idxb.Indexer) || idxa.Arguments.Count != idxb.Arguments.Count) return false;
                    if (!StructurallyEqual(idxa.Object, idxb.Object, boundA, boundB)) return false;
                    for (var i = 0; i < idxa.Arguments.Count; i++)
                    {
                        if (!StructurallyEqual(idxa.Arguments[i], idxb.Arguments[i], boundA, boundB)) return false;
                    }

                    return true;
                default:
                    return false;
            }
        }

        private static int FindBound(List<ParameterExpression>? bound, ParameterExpression p)
        {
            if (bound == null) return -1;
            for (var i = bound.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(bound[i], p)) return bound.Count - i;
            }

            return -1;
        }
    }
}
