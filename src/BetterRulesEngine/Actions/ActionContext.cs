using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Threading;

namespace BetterRulesEngine
{
    /// <summary>The Context configured for an action. Names are case-insensitive.</summary>
    public sealed class ActionArguments
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        private readonly Dictionary<string, object?> _values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        internal ActionArguments(string actionName, Dictionary<string, object>? values)
        {
            ActionName = actionName;
            if (values == null) return;
            foreach (var pair in values)
            {
                _values[pair.Key] = pair.Value is JsonElement json && json.ValueKind == JsonValueKind.String
                    ? json.GetString()
                    : pair.Value;
            }
        }

        public string ActionName { get; }

        /// <summary>Gets an argument, converting JSON values to <typeparamref name="T"/>.</summary>
        /// <exception cref="ArgumentException">The argument is missing or cannot be converted.</exception>
        public T Get<T>(string name)
        {
            if (!TryGet<T>(name, out var value)) throw new ArgumentException($"Action `{ActionName}` needs the argument `{name}`.");
            return value;
        }

        /// <summary>Returns false if the argument is missing or null.</summary>
        /// <exception cref="ArgumentException">The argument cannot be converted.</exception>
        public bool TryGet<T>(string name, [MaybeNullWhen(false)] out T value)
        {
            value = default;
            if (!_values.TryGetValue(name, out var raw) || raw == null) return false;
            if (raw is T typed)
            {
                value = typed;
                return true;
            }

            try
            {
                var json = raw is string text ? text : raw is JsonElement element ? element.GetRawText() : JsonSerializer.Serialize(raw);
                value = typeof(T) == typeof(string) ? (T)(object)json : JsonSerializer.Deserialize<T>(json, JsonOptions)!;
                return value != null;
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Argument `{name}` of action `{ActionName}` is not a valid {typeof(T).Name}.", ex);
            }
        }
    }

    /// <summary>What an action can see and do.</summary>
    public sealed class ActionContext
    {
        internal ActionContext(RuleEngine engine, Dictionary<string, WorkflowEntry> workflows, RuleResult result, ActionArguments arguments,
            int depth, CancellationToken cancellationToken)
        {
            Engine = engine;
            Workflows = workflows;
            Result = result;
            Arguments = arguments;
            Depth = depth;
            CancellationToken = cancellationToken;
        }

        /// <summary>
        /// The engine that runs the action. What is called on it uses its current workflows, which may have been updated since
        /// the rule was evaluated. EvaluateRule uses those the execution started with.
        /// </summary>
        public RuleEngine Engine { get; }

        /// <summary>The workflows as they were when the execution started.</summary>
        internal Dictionary<string, WorkflowEntry> Workflows { get; }

        /// <summary>The result of the rule that triggered the action, including its inputs and params.</summary>
        public RuleResult Result { get; }

        public ActionArguments Arguments { get; }
        public CancellationToken CancellationToken { get; }
        internal int Depth { get; }

        /// <summary>Evaluates an expression over the rule's inputs and params. It is compiled only once.</summary>
        /// <exception cref="RuleExpressionException">The expression is invalid.</exception>
        /// <exception cref="RuleException">The expression failed. The inner exception is the original one.</exception>
        public T Evaluate<T>(string expression) => Result.Scope.Evaluate<T>(expression, Result.Frame);

        /// <summary>Fills in a template with {expression} and {expression:format} placeholders.</summary>
        /// <inheritdoc cref="Evaluate{T}" path="/exception"/>
        public string Format(string template) => Result.Scope.Format(template, Result.Frame);
    }

    /// <summary>
    /// Lets an action declare its configured expressions ahead of execution, to have them checked and to list what they read.
    /// </summary>
    public sealed class ActionValidationContext
    {
        private readonly ExpressionScope _scope;
        private readonly Action<RuleExpressionException> _addError;
        private readonly ReferenceCollector? _references;

        internal ActionValidationContext(ActionArguments arguments, ExpressionScope scope,
            Action<RuleExpressionException> addError, ReferenceCollector? references = null)
        {
            _references = references;
            Arguments = arguments;
            _scope = scope;
            _addError = addError;
        }

        public ActionArguments Arguments { get; }

        public void CheckExpression<T>(string expression)
        {
            var error = _references == null ? _scope.Check<T>(expression) : _scope.CollectLate<T>(expression, _references);
            if (error != null) _addError(error);
        }

        public void CheckTemplate(string template)
        {
            foreach (var expression in _scope.GetTemplate(template).Expressions) CheckExpression<object?>(expression);
        }
    }
}
