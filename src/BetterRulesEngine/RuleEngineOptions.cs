using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

namespace BetterRulesEngine
{
    public enum NestedRuleExecutionMode
    {
        /// <summary>Evaluate every child rule (RulesEngine's default).</summary>
        All,

        /// <summary>Stop at the first child that decides the outcome, so earlier children can guard later ones.</summary>
        Performance,
    }

    /// <summary>What to do with a rule whose definition is invalid, such as one without an expression or with a repeated name.</summary>
    public enum InvalidRuleMode
    {
        /// <summary>Reject everything that is being added, with a <see cref="WorkflowValidationException"/>.</summary>
        Throw,

        /// <summary>
        /// Keep the rule, but as one that is always <see cref="RuleStatus.Faulted"/>, so that the others can be used and
        /// it is not overlooked.
        /// </summary>
        Fault,
    }

    /// <summary>
    /// Configures a <see cref="RuleEngine"/>. The engine copies the options, so later changes do not affect it.
    /// </summary>
    public sealed class RuleEngineOptions
    {
        internal static readonly Func<LambdaExpression, Delegate> DefaultCompiler = lambda => lambda.Compile();
        private static readonly IRuleAction DefaultOutputExpressionAction = new OutputExpressionAction();
        private static readonly IRuleAction DefaultEvaluateRuleAction = new EvaluateRuleAction();
        internal static readonly RuleEngineOptions Default = new RuleEngineOptions();

        public RuleEngineOptions()
        {
            Types = new List<Type>();
            Actions = new Dictionary<string, IRuleAction>(StringComparer.OrdinalIgnoreCase)
            {
                ["OutputExpression"] = DefaultOutputExpressionAction,
                ["EvaluateRule"] = DefaultEvaluateRuleAction,
            };
            Languages = new Dictionary<string, IExpressionLanguage>(StringComparer.OrdinalIgnoreCase)
            {
                [RuleExpressionType.LambdaExpression] = DynamicLinqLanguage.Instance,
            };
            InputAdapters = new List<IInputAdapter>();
            Observers = Array.Empty<IRuleObserver>();
        }

        private RuleEngineOptions(RuleEngineOptions other)
        {
            Types = new List<Type>(other.Types);
            Actions = new Dictionary<string, IRuleAction>(other.Actions, StringComparer.OrdinalIgnoreCase);
            Languages = new Dictionary<string, IExpressionLanguage>(other.Languages, StringComparer.OrdinalIgnoreCase);
            InputAdapters = new List<IInputAdapter>(other.InputAdapters);
            Observers = other.Observers;
            NestedRuleExecutionMode = other.NestedRuleExecutionMode;
            CaseSensitive = other.CaseSensitive;
            AutoRegisterInputTypes = other.AutoRegisterInputTypes;
            AllowReflection = other.AllowReflection;
            ThrowOnError = other.ThrowOnError;
            InvalidRules = other.InvalidRules;
            ExplainErrors = other.ExplainErrors;
            ExpressionCompiler = other.ExpressionCompiler;
            MaxCachedExpressions = other.MaxCachedExpressions;
        }

        internal List<Type> Types { get; }
        internal Dictionary<string, IRuleAction> Actions { get; }
        internal Dictionary<string, IExpressionLanguage> Languages { get; }
        internal List<IInputAdapter> InputAdapters { get; }
        internal IRuleObserver[] Observers { get; private set; }

        public NestedRuleExecutionMode NestedRuleExecutionMode { get; set; }

        /// <summary>Whether member and parameter names in expressions are case-sensitive. Default false.</summary>
        public bool CaseSensitive { get; set; }

        /// <summary>
        /// Lets expressions call methods on the input types and their generic arguments. Default true.
        /// When false, only types added with <see cref="AddTypes"/> are callable.
        /// </summary>
        public bool AutoRegisterInputTypes { get; set; } = true;

        /// <summary>
        /// Lets expressions use reflection, such as <c>order.GetType().Assembly</c>. Default false, as they could reach every
        /// loaded type that way, whatever <see cref="AutoRegisterInputTypes"/> says. Name, FullName and Namespace of a type can
        /// always be read. Methods of your own that use reflection are not affected.
        /// </summary>
        public bool AllowReflection { get; set; }

        /// <summary>
        /// Throw when a rule cannot be compiled or evaluated, instead of returning a
        /// <see cref="RuleStatus.Faulted"/> result. Default false. Action errors are always reported on the result.
        /// </summary>
        public bool ThrowOnError { get; set; }

        /// <summary>
        /// Whether one invalid rule prevents the others from being loaded. Default <see cref="InvalidRuleMode.Throw"/>.
        /// With <see cref="InvalidRuleMode.Fault"/>, see <see cref="RuleEngine.GetLoadErrors"/> for what is wrong. Of rules
        /// that share a name, the first is kept and the others are invalid. Problems of a workflow itself, or of a decision
        /// table, always throw.
        /// </summary>
        public InvalidRuleMode InvalidRules { get; set; }

        /// <summary>
        /// Find out which part of an expression failed, for <see cref="RuleException.Failure"/> and the message. Default true.
        /// It costs nothing until an expression fails. That one is then evaluated once more, so methods it calls run again.
        /// </summary>
        public bool ExplainErrors { get; set; } = true;

        /// <summary>Turns expression trees into delegates. Replace it to use e.g. FastExpressionCompiler. Threads that run
        /// different rules for the first time call it at the same time, but <see cref="RuleEngine.Validate"/> then uses one thread.</summary>
        public Func<LambdaExpression, Delegate> ExpressionCompiler { get; set; } = DefaultCompiler;

        /// <summary>
        /// Bound applied to each cache fed by callers (ad-hoc expressions, input shapes), so that generated
        /// expressions cannot exhaust memory. A full cache is cleared.
        /// </summary>
        public int MaxCachedExpressions { get; set; } = 4096;

        /// <summary>Makes types usable by name in expressions: static methods, constructors, enum members.</summary>
        public RuleEngineOptions AddTypes(params Type[] types)
        {
            Types.AddRange(types);
            return this;
        }

        /// <summary>Adds or replaces an action. One instance serves all executions, so it must be thread-safe.</summary>
        public RuleEngineOptions AddAction(string name, IRuleAction action)
        {
            Actions[name] = action ?? throw new ArgumentNullException(nameof(action));
            return this;
        }

        public RuleEngineOptions AddAction(string name, Func<ActionContext, object?> action)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));
            return AddAction(name, new DelegateAction(c => new ValueTask<object?>(action(c))));
        }

        public RuleEngineOptions AddAsyncAction(string name, Func<ActionContext, ValueTask<object?>> action) =>
            AddAction(name, new DelegateAction(action ?? throw new ArgumentNullException(nameof(action))));

        /// <summary>Adds or replaces an expression language, selected by a rule's RuleExpressionType.</summary>
        public RuleEngineOptions AddLanguage(string ruleExpressionType, IExpressionLanguage language)
        {
            Languages[ruleExpressionType] = language ?? throw new ArgumentNullException(nameof(language));
            return this;
        }

        /// <summary>
        /// Lets a DataRow be passed as an input, <c>("order", dataRow)</c>, whose columns are then typed members:
        /// <c>order.Total > 100</c>. Every column may be null, whatever its AllowDBNull says, and <c>order["Total"]</c> no
        /// longer works. For <see cref="RuleEngine.Validate"/>, pass
        /// <c>RowSchema.FromTable(table, true).InputType("order")</c>. Rows in a list, and tables, are not converted.
        /// If the columns are known in advance, a <see cref="RowSchema"/> also checks that the required ones are there.
        /// </summary>
        public RuleEngineOptions AddDataRowAdapter() => AddInputAdapter(DataRowAdapter.Instance);

        /// <summary>Adds a conversion applied to inputs before evaluation. Custom adapters run before the built-in one.</summary>
        public RuleEngineOptions AddInputAdapter(IInputAdapter adapter)
        {
            InputAdapters.Add(adapter ?? throw new ArgumentNullException(nameof(adapter)));
            return this;
        }

        /// <summary>Adds an observer that is told about evaluated rules and executed actions.</summary>
        public RuleEngineOptions AddObserver(IRuleObserver observer)
        {
            Observers = Observers.Append(observer ?? throw new ArgumentNullException(nameof(observer))).ToArray();
            return this;
        }

        internal RuleEngineOptions Clone() => new RuleEngineOptions(this);
    }
}
