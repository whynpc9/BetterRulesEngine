using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>
    /// The names visible at one point (in a rule, or for ad-hoc expressions), plus a cache of everything compiled there.
    /// </summary>
    internal sealed class ExpressionScope
    {
        private readonly RuleEngineOptions _options;
        private readonly IExpressionLanguage _language;
        private readonly TypeSet _types;
        private readonly Slot[] _slots;
        private readonly ParameterExpression[] _parameters;
        private readonly ConcurrentDictionary<(string Text, Type Result), Compiled> _compiled =
            new ConcurrentDictionary<(string, Type), Compiled>();
        private readonly ConcurrentDictionary<string, Template> _templates = new ConcurrentDictionary<string, Template>();
        private readonly ConcurrentDictionary<Type[], RuntimeScopeEntry> _runtimeScopes =
            new ConcurrentDictionary<Type[], RuntimeScopeEntry>(TypeArrayComparer.Instance);
        private volatile RuntimeScopeEntry? _lastRuntimeScope;
        private ConcurrentDictionary<(string Text, Type Result), TracedExpression?>? _traced; // created by the first failure

        public ExpressionScope(RuleEngineOptions options, IExpressionLanguage language, TypeSet types, IReadOnlyList<Slot> slots,
            ConditionCache? conditions = null)
        {
            Conditions = conditions ?? new ConditionCache();
            _options = options;
            _language = language;
            _types = types;
            _slots = slots as Slot[] ?? slots.ToArray();
            _parameters = new ParameterExpression[_slots.Length];
            var hasUntyped = false;
            for (var i = 0; i < _slots.Length; i++)
            {
                _parameters[i] = _slots[i].Parameter;
                if (_slots[i].Type == typeof(object)) hasUntyped = true;
            }

            Slots = _slots;
            HasUntypedSlots = hasUntyped;
        }

        public IReadOnlyList<Slot> Slots { get; }
        public bool AllowReflection => _options.AllowReflection;
        public bool ExplainErrors => _options.ExplainErrors;
        public bool UsesDefaultCompiler => ReferenceEquals(_options.ExpressionCompiler, RuleEngineOptions.DefaultCompiler);
        public IExpressionLanguage Language => _language;
        public TypeSet Types => _types;

        /// <summary>Shared by all scopes that see the same names.</summary>
        public ConditionCache Conditions { get; }

        /// <summary>True if a value's static type is just object, so only an execution can tell what it offers.</summary>
        public bool HasUntypedSlots { get; }

        public Expression Parse(string? text, Type? resultType)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("The expression is empty.");
                var body = _language.Parse(new ExpressionSource(text!, _parameters, resultType, _types));
                return _options.AllowReflection ? body : ReflectionGuard.Apply(body, text!);
            }
            catch (Exception ex)
            {
                throw new RuleExpressionException(text ?? "", ex);
            }
        }

        /// <summary>Compiles without caching, for callers that keep the delegate themselves.</summary>
        public Func<object?[], T> Compile<T>(string? text)
        {
            var body = Parse(text, typeof(T) == typeof(object) ? null : typeof(T));
            return CompileExpression<T>(body);
        }

        /// <summary>Compiles an already-parsed expression tree against this scope's slots and shape cache.</summary>
        internal Func<object?[], T> CompileExpression<T>(Expression body)
        {
#if !NETSTANDARD2_0
            return FrameLambda.Compile<T>(body, _slots, _options.ExpressionCompiler, Conditions.Shapes);
#else
            return FrameLambda.Compile<T>(body, _slots, _options.ExpressionCompiler);
#endif
        }

        // Ad-hoc scopes have one fixed signature. Keep the typed delegate and adapt it for
        // EvaluateExpression, which already has a frame, instead of building a frame on each typed call.
        public TDelegate CompileTyped<TDelegate, TResult>(string text, Func<TDelegate, Func<object?[], TResult>> asFrame)
            where TDelegate : Delegate
        {
            var key = (text, typeof(TResult));
            if (_compiled.TryGetValue(key, out var cached))
            {
                if (cached.Typed is TDelegate typed) return typed;
                if (cached.Error != null) throw new RuleExpressionException(text, cached.Error.InnerException!);
            }

            try
            {
                var body = Parse(text, typeof(TResult) == typeof(object) ? null : typeof(TResult));
                var compiled = FrameLambda.CompileTyped<TDelegate, TResult>(body, Slots, _parameters, _options.ExpressionCompiler);
                if (cached == null) Trim(_compiled);
                _compiled[key] = new Compiled(cached?.Delegate ?? asFrame(compiled), null, compiled);
                return compiled;
            }
            catch (RuleExpressionException ex)
            {
                if (cached == null)
                {
                    Trim(_compiled);
                    _compiled.TryAdd(key, new Compiled(null, ex));
                }
                throw;
            }
        }

        /// <exception cref="RuleExpressionException">The expression is invalid.</exception>
        /// <exception cref="RuleException">The expression failed.</exception>
        public T Evaluate<T>(string text, object?[] frame)
        {
            var compiled = Resolve<T>(text, frame, out _);
            try
            {
                return compiled(frame);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw RuleException.ForExpression(text, ex, ExplainLate<T>(text, frame, ex));
            }
        }

        /// <summary>Finds out why an expression compiled in this scope has failed. Returns null if that is not possible.</summary>
        public ExpressionFailure? Explain<T>(string text, object?[] frame, Exception error)
        {
            if (!_options.ExplainErrors || !TracedExpression.IsWorthRepeating(error)) return null;
            var run = Trace<T>(text, frame);
            return run?.Repeats(error) == true ? run.Failure : null;
        }

        /// <summary>As <see cref="Explain{T}"/>, for an expression obtained from <see cref="Resolve{T}(string, object[], out bool)"/>.</summary>
        public ExpressionFailure? ExplainLate<T>(string text, object?[] frame, Exception error) =>
            _options.ExplainErrors ? GetLateScope<T>(text, frame).Explain<T>(text, frame, error) : null;

        /// <summary>Evaluates an expression step by step. Returns null if it is invalid or cannot be traced.</summary>
        public TraceRun? Trace<T>(string text, object?[] frame)
        {
            var cache = _traced ?? Interlocked.CompareExchange(ref _traced,
                new ConcurrentDictionary<(string, Type), TracedExpression?>(), null) ?? _traced;
            var key = (text, typeof(T));
            if (!cache.TryGetValue(key, out var traced))
            {
                try
                {
                    traced = TracedExpression.Create(text, Parse(text, typeof(T) == typeof(object) ? null : typeof(T)), typeof(T), Slots);
                }
                catch (RuleExpressionException)
                {
                    traced = null;
                }

                Trim(cache);
                cache[key] = traced;
            }

            return traced?.Run(frame);
        }

        /// <summary>The scope whose types <see cref="Resolve{T}(string, object[], out bool)"/> uses for these values.</summary>
        public ExpressionScope GetLateScope<T>(string text, object?[] frame)
        {
            if (!HasUntypedSlots && Lookup<T>(text).Delegate != null) return this;
            var runtime = GetRuntimeScope(frame);
            return runtime?.Lookup<T>(text).Delegate != null ? runtime : this;
        }

        public string Format(string template, object?[] frame) => GetTemplate(template).Format(this, frame);

        /// <summary>Returns the reason the expression is invalid, or null.</summary>
        public RuleExpressionException? Check<T>(string text) => Lookup<T>(text).Error;

        /// <summary>
        /// Parse-only validation for boolean conditions backed by <see cref="ConditionCache"/>, avoiding delegate
        /// compilation until the condition is actually evaluated.
        /// </summary>
        public RuleExpressionException? CheckCondition(string text, out bool isPure) => Conditions.Check(this, text, out isPure);

        /// <summary>Records what the expression reads. Returns the reason it is invalid, or null.</summary>
        public RuleExpressionException? Collect<T>(string? text, ReferenceCollector references)
        {
            try
            {
                references.Visit(Parse(text, typeof(T) == typeof(object) ? null : typeof(T)));
                return null;
            }
            catch (RuleExpressionException ex)
            {
                return ex;
            }
        }

        /// <summary>
        /// As <see cref="Collect{T}"/>, for expressions that may be bound to the types of the values at execution. If that
        /// is needed, only the names in the text are known now.
        /// </summary>
        public RuleExpressionException? CollectLate<T>(string text, ReferenceCollector references)
        {
            var error = Collect<T>(text, references);
            if (error == null || !HasUntypedSlots) return error;
            for (var i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (ContainsIdentifier(text, slot.Name)) references.Visit(slot.Parameter);
            }

            return null;
        }

        private static bool ContainsIdentifier(string text, string name)
        {
            if (name.Length == 0 || text.Length < name.Length) return false;
            var index = 0;
            while ((index = text.IndexOf(name, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                var beforeOk = index == 0 || (text[index - 1] != '.' && !IsWordChar(text[index - 1]));
                var end = index + name.Length;
                var afterOk = end == text.Length || !IsWordChar(text[end]);
                if (beforeOk && afterOk) return true;
                index++;
            }

            return false;
        }

        private static bool IsWordChar(char c) =>
            (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' ||
            (c > 127 && (char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.ConnectorPunctuation));

        public Template GetTemplate(string text)
        {
            if (_templates.TryGetValue(text, out var template)) return template;
            Trim(_templates);
            return _templates[text] = Template.Parse(text);
        }

        /// <summary>
        /// RulesEngine typed action expressions by the runtime type of each value. Static types are preferred here, as
        /// they are known up front and survive nulls, but where they are too weak the values decide, as they used to.
        /// </summary>
        /// <param name="text">The expression.</param>
        /// <param name="frame">The current values.</param>
        /// <param name="isFixed">True if the result does not depend on the types of the values.</param>
        public Func<object?[], T> Resolve<T>(string text, object?[] frame, out bool isFixed)
        {
            var compiled = HasUntypedSlots ? null : Lookup<T>(text);
            isFixed = compiled?.Delegate != null;
            if (isFixed) return (Func<object?[], T>)compiled!.Delegate!;

            var runtime = GetRuntimeScope(frame)?.Lookup<T>(text);
            if (runtime?.Delegate != null) return (Func<object?[], T>)runtime.Delegate;

            compiled ??= Lookup<T>(text);
            if (compiled.Delegate != null) return (Func<object?[], T>)compiled.Delegate;
            throw new RuleExpressionException(text, (runtime ?? compiled).Error!.InnerException!);
        }

        /// <summary>Compiles once. A failure is remembered too, so a broken expression is not parsed over and over.</summary>
        private Compiled Lookup<T>(string text)
        {
            var key = (text, typeof(T));
            if (_compiled.TryGetValue(key, out var compiled)) return compiled;
            try
            {
                compiled = new Compiled(Compile<T>(text), null);
            }
            catch (RuleExpressionException ex)
            {
                compiled = new Compiled(null, ex);
            }

            Trim(_compiled);
            return _compiled[key] = compiled;
        }

        /// <summary>This scope with every slot retyped to its current value, or null if nothing would change.</summary>
        private ExpressionScope? GetRuntimeScope(object?[] frame)
        {
            var slots = _slots;
            var count = slots.Length;
            var last = _lastRuntimeScope;
            var changed = false;
            var matchesLast = last != null && last.Types.Length == count;
            for (var i = 0; i < count; i++)
            {
                var slot = slots[i];
                var actual = frame[slot.Index]?.GetType() ?? slot.Type;
                if (actual != slot.Type) changed = true;
                if (matchesLast && actual != last!.Types[i]) matchesLast = false;
            }

            if (!changed) return null;
            if (matchesLast) return last!.Scope;

            var types = new Type[count];
            for (var i = 0; i < count; i++)
            {
                var slot = slots[i];
                types[i] = frame[slot.Index]?.GetType() ?? slot.Type;
            }

            if (_runtimeScopes.TryGetValue(types, out var existing))
            {
                _lastRuntimeScope = existing;
                return existing.Scope;
            }

            var runtimeSlots = new Slot[count];
            for (var i = 0; i < count; i++)
            {
                var s = slots[i];
                runtimeSlots[i] = new Slot(s.Name, types[i], s.Index);
            }

            var scope = new ExpressionScope(_options, _language, TypeSet.Create(_options, types.Concat(_types.Types)), runtimeSlots);
            var entry = new RuntimeScopeEntry(types, scope);
            Trim(_runtimeScopes);
            _runtimeScopes[types] = entry;
            _lastRuntimeScope = entry;
            return scope;
        }

        private sealed class RuntimeScopeEntry
        {
            public RuntimeScopeEntry(Type[] types, ExpressionScope scope)
            {
                Types = types;
                Scope = scope;
            }

            public Type[] Types { get; }
            public ExpressionScope Scope { get; }
        }

        private sealed class TypeArrayComparer : IEqualityComparer<Type[]>
        {
            public static readonly TypeArrayComparer Instance = new TypeArrayComparer();

            public bool Equals(Type[]? x, Type[]? y)
            {
                if (ReferenceEquals(x, y)) return true;
                if (x == null || y == null || x.Length != y.Length) return false;
                for (var i = 0; i < x.Length; i++)
                {
                    if (x[i] != y[i]) return false;
                }

                return true;
            }

            public int GetHashCode(Type[] obj)
            {
                unchecked
                {
                    var hash = 17;
                    for (var i = 0; i < obj.Length; i++) hash = hash * 31 + obj[i].GetHashCode();
                    return hash;
                }
            }
        }

        private void Trim<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache) where TKey : notnull
        {
            if (cache.Count >= _options.MaxCachedExpressions) cache.Clear();
        }

        private sealed class Compiled
        {
            public Compiled(Delegate? compiled, RuleExpressionException? error, Delegate? typed = null)
            {
                Delegate = compiled;
                Typed = typed;
                Error = error;
            }

            public Delegate? Delegate { get; }
            public Delegate? Typed { get; }
            public RuleExpressionException? Error { get; }
        }
    }

    /// <summary>An expression of one scope that is compiled when first evaluated, and then remembers the delegate if it can.</summary>
    internal sealed class LateExpression
    {
        private Func<object?[], object?>? _compiled;

        public LateExpression(string text) => Text = text;

        public string Text { get; }

        /// <param name="scope">Must be the same each time.</param>
        /// <param name="frame">The current values.</param>
        /// <param name="explain">False if the caller looks for the cause of a failure itself.</param>
        /// <exception cref="RuleExpressionException">The expression is invalid.</exception>
        /// <exception cref="RuleException">The expression failed.</exception>
        public object? Evaluate(ExpressionScope scope, object?[] frame, bool explain = true)
        {
            var compiled = _compiled;
            if (compiled == null)
            {
                compiled = scope.Resolve<object?>(Text, frame, out var isFixed);
                if (isFixed) _compiled = compiled;
            }

            try
            {
                return compiled(frame);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                throw RuleException.ForExpression(Text, ex, explain ? scope.ExplainLate<object?>(Text, frame, ex) : null);
            }
        }
    }

    /// <summary>Names and types of a set of inputs: what compiled code depends on.</summary>
    internal sealed class InputShape : IEquatable<InputShape>
    {
        private readonly string[] _names;
        private readonly Type[] _types;
        private readonly int _hashCode;

        public InputShape(string[] names, Type[] types)
        {
            _names = names;
            _types = types;
            unchecked
            {
                var hash = 17;
                foreach (var name in names) hash = hash * 31 + name.GetHashCode();
                foreach (var type in types) hash = hash * 31 + type.GetHashCode();
                _hashCode = hash;
            }
        }

        /// <summary>Compares without the need to create a shape first.</summary>
        public int Length => _names.Length;
        public string[] Names => _names;
        public Type[] Types => _types;

        public bool Matches(RuleInput[] inputs, Type[] types)
        {
            if (inputs.Length != _names.Length) return false;
            for (var i = 0; i < inputs.Length; i++)
            {
                if (types[i] != _types[i] ||
                    (!ReferenceEquals(inputs[i].Name, _names[i]) && !string.Equals(inputs[i].Name, _names[i], StringComparison.Ordinal))) return false;
            }

            return true;
        }

        public bool Equals(InputShape? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other == null || _hashCode != other._hashCode || _names.Length != other._names.Length || _types.Length != other._types.Length)
            {
                return false;
            }

            for (var i = 0; i < _names.Length; i++)
            {
                if (_types[i] != other._types[i] ||
                    (!ReferenceEquals(_names[i], other._names[i]) && !string.Equals(_names[i], other._names[i], StringComparison.Ordinal)))
                {
                    return false;
                }
            }

            return true;
        }

        public override bool Equals(object? obj) => Equals(obj as InputShape);
        public override int GetHashCode() => _hashCode;
    }
}
